using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NetPress.Caching;
using NetPress.Contents;
using NetPress.Contents.Fields;
using NetPress.Data;
using NetPress.Jobs;
using NetPress.Media;
using NetPress.Settings;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Sites;

namespace NetPress.Plugins.CloudMedia.Tests;

internal sealed class FakeLocalFileStore : IAtomicFileStore
{
    private readonly ConcurrentDictionary<string, byte[]> _files = new(StringComparer.Ordinal);

    public string Name => "local";
    public IReadOnlyDictionary<string, byte[]> Files => _files;

    public void Seed(string path, byte[] bytes) => _files[CloudKeyBuilder.NormalizeLocalPath(path)] = bytes;

    public Task<bool> TryCreateAsync(string path, Stream content, CancellationToken cancellationToken = default)
    {
        var key = CloudKeyBuilder.NormalizeLocalPath(path);
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        return Task.FromResult(_files.TryAdd(key, ms.ToArray()));
    }

    public Task SaveAsync(string path, Stream content, CancellationToken cancellationToken = default)
    {
        var key = CloudKeyBuilder.NormalizeLocalPath(path);
        using var ms = new MemoryStream();
        content.CopyTo(ms);
        _files[key] = ms.ToArray();
        return Task.CompletedTask;
    }

    public Task<Stream?> OpenReadAsync(string path, CancellationToken cancellationToken = default)
    {
        var key = CloudKeyBuilder.NormalizeLocalPath(path);
        return Task.FromResult<Stream?>(_files.TryGetValue(key, out var data) ? new MemoryStream(data, writable: false) : null);
    }

    public Task<bool> ExistsAsync(string path, CancellationToken cancellationToken = default) =>
        Task.FromResult(_files.ContainsKey(CloudKeyBuilder.NormalizeLocalPath(path)));

    public Task DeleteAsync(string path, CancellationToken cancellationToken = default)
    {
        _files.TryRemove(CloudKeyBuilder.NormalizeLocalPath(path), out _);
        return Task.CompletedTask;
    }

    public string PublicUrl(string path) => "/media/" + CloudKeyBuilder.EncodePathSegments(CloudKeyBuilder.NormalizeLocalPath(path));
}

internal sealed class FakeS3ObjectClient : IS3ObjectClient
{
    public ConcurrentDictionary<string, (byte[] Data, string ContentType, string ETag)> Objects { get; } = new(StringComparer.Ordinal);
    public int PutCalls { get; private set; }
    public int DeleteCalls { get; private set; }
    public int HeadCalls { get; private set; }
    public int ReadCalls { get; private set; }
    public Exception? PutException { get; set; }
    public Exception? DeleteException { get; set; }
    public Func<string, S3HeadResult?>? HeadOverride { get; set; }

    public void Seed(string remoteKey, byte[] data, string contentType = "image/jpeg")
    {
        var etag = Convert.ToHexStringLower(MD5.HashData(data));
        Objects[remoteKey] = (data, contentType, etag);
    }

    public Task<S3PutResult> PutAsync(string remoteKey, Stream content, S3PutOptions options, CancellationToken cancellationToken = default)
    {
        PutCalls++;
        if (PutException is not null)
        {
            throw PutException;
        }

        if (options.ConditionalCreate && Objects.ContainsKey(remoteKey))
        {
            return Task.FromResult(new S3PutResult(false, "", 0));
        }

        using var ms = new MemoryStream();
        content.CopyTo(ms);
        var bytes = ms.ToArray();
        var etag = Convert.ToHexStringLower(MD5.HashData(bytes));
        Objects[remoteKey] = (bytes, options.ContentType, etag);
        return Task.FromResult(new S3PutResult(true, etag, bytes.Length));
    }

    public Task<S3HeadResult> HeadAsync(string remoteKey, CancellationToken cancellationToken = default)
    {
        HeadCalls++;
        if (HeadOverride is not null && HeadOverride(remoteKey) is { } custom)
        {
            return Task.FromResult(custom);
        }

        if (Objects.TryGetValue(remoteKey, out var obj))
        {
            return Task.FromResult(new S3HeadResult(true, obj.Data.Length, obj.ETag, obj.ContentType, DateTimeOffset.UtcNow));
        }

        return Task.FromResult(new S3HeadResult(false, 0, "", "", null));
    }

    public Task<Stream?> OpenReadAsync(string remoteKey, CancellationToken cancellationToken = default)
    {
        ReadCalls++;
        return Task.FromResult<Stream?>(Objects.TryGetValue(remoteKey, out var obj) ? new MemoryStream(obj.Data, writable: false) : null);
    }

    public Task<S3ReadResult?> OpenReadWithMetaAsync(
        string remoteKey,
        long? maxByteEndInclusive = null,
        CancellationToken cancellationToken = default)
    {
        ReadCalls++;
        if (HeadOverride is not null && HeadOverride(remoteKey) is { } custom)
        {
            if (!custom.Exists)
            {
                return Task.FromResult<S3ReadResult?>(null);
            }

            return Task.FromResult<S3ReadResult?>(new S3ReadResult(
                Stream.Null,
                custom.SizeBytes,
                custom.ContentType,
                custom.ETag,
                custom.LastModified));
        }

        if (!Objects.TryGetValue(remoteKey, out var obj))
        {
            return Task.FromResult<S3ReadResult?>(null);
        }

        var len = maxByteEndInclusive.HasValue
            ? (int)Math.Min(obj.Data.Length, maxByteEndInclusive.Value + 1)
            : obj.Data.Length;
        return Task.FromResult<S3ReadResult?>(new S3ReadResult(
            new MemoryStream(obj.Data, 0, len, writable: false),
            obj.Data.Length,
            obj.ContentType,
            obj.ETag,
            DateTimeOffset.UtcNow));
    }

    public Task DeleteAsync(string remoteKey, CancellationToken cancellationToken = default)
    {
        DeleteCalls++;
        if (DeleteException is not null)
        {
            throw DeleteException;
        }

        Objects.TryRemove(remoteKey, out _);
        return Task.CompletedTask;
    }

    public Task<S3ListPage> ListAsync(string? prefix, string? continuationToken, int maxKeys, CancellationToken cancellationToken = default)
    {
        var p = prefix ?? "";
        var folders = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<S3ListedObject>();

        foreach (var (key, val) in Objects.OrderBy(static kv => kv.Key, StringComparer.Ordinal))
        {
            if (!key.StartsWith(p, StringComparison.Ordinal))
            {
                continue;
            }

            var rest = key[p.Length..];
            var slash = rest.IndexOf('/');
            if (slash >= 0)
            {
                folders.Add(p + rest[..(slash + 1)]);
            }
            else
            {
                items.Add(new S3ListedObject(key, val.Data.Length, val.ETag, DateTimeOffset.UtcNow));
            }
        }

        return Task.FromResult(new S3ListPage(folders.Order(StringComparer.Ordinal).ToList(), items.Take(maxKeys).ToList(), null, false));
    }

    public void Dispose()
    {
    }
}

internal sealed class FakeS3ClientFactory(FakeS3ObjectClient client) : IS3ClientFactory
{
    public int InvalidatedCount { get; private set; }
    public IS3ObjectClient GetActiveClient(CloudMediaSettings settings) => client;
    public IS3ObjectClient CreateTransientClient(CloudMediaSettings settings) => client;
    public void Invalidate() => InvalidatedCount++;
    public void Dispose() { }
}

internal sealed class FakeSettingStore : ISettingStore
{
    private readonly ConcurrentDictionary<string, JsonElement> _map = new(StringComparer.Ordinal);

    public Task<JsonElement?> GetAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult<JsonElement?>(_map.TryGetValue(key, out var el) ? el : null);

    public Task<T?> GetAsync<T>(string key, JsonTypeInfo<T> typeInfo, CancellationToken cancellationToken = default)
        where T : class
    {
        if (!_map.TryGetValue(key, out var el))
        {
            return Task.FromResult<T?>(null);
        }

        return Task.FromResult(JsonSerializer.Deserialize(el.GetRawText(), typeInfo));
    }

    public Task SaveAsync(string key, JsonElement value, string? owner = null, CancellationToken cancellationToken = default)
    {
        _map[key] = value.Clone();
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) =>
        Task.FromResult(_map.TryRemove(key, out _));

    public Task<IReadOnlyDictionary<string, JsonElement>> AllAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<string, JsonElement>>(new Dictionary<string, JsonElement>(_map, StringComparer.Ordinal));
}

internal sealed class FakeDistributedLock : IDistributedLock
{
    public Task<IAsyncDisposable> AcquireAsync(string name, CancellationToken cancellationToken = default) =>
        Task.FromResult<IAsyncDisposable>(new NoopLease());

    public Task<IAsyncDisposable?> TryAcquireAsync(string name, TimeSpan wait, CancellationToken cancellationToken = default) =>
        Task.FromResult<IAsyncDisposable?>(new NoopLease());

    private sealed class NoopLease : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

internal sealed class FakeDataProtectionProvider : IDataProtectionProvider, IDataProtector
{
    public IDataProtector CreateProtector(string purpose) => this;
    public byte[] Protect(byte[] plaintext) => Encoding.UTF8.GetBytes("enc:" + Convert.ToBase64String(plaintext));
    public byte[] Unprotect(byte[] protectedData)
    {
        var text = Encoding.UTF8.GetString(protectedData);
        if (!text.StartsWith("enc:", StringComparison.Ordinal))
        {
            throw new CryptographicException("Invalid test payload.");
        }

        return Convert.FromBase64String(text[4..]);
    }
}

internal sealed class FakeSiteInfo(string url = "https://site.example.com") : ISiteInfo
{
    public SiteInfo Current { get; set; } = new("Test Site", null, url, "zh-CN", "Asia/Shanghai");
}

internal sealed class FakePageCacheInvalidator : IPublicPageCacheInvalidator
{
    public List<string> InvalidatedTags { get; } = [];

    public ValueTask InvalidateByTagAsync(string tag, CancellationToken cancellationToken = default)
    {
        InvalidatedTags.Add(tag);
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeJobQueue : IJobQueue
{
    private readonly HashSet<string> _activeUniqueKeys = new(StringComparer.Ordinal);
    public List<(string Type, object? Payload, JobEnqueueOptions? Options)> Enqueued { get; } = [];
    public Exception? EnqueueException { get; set; }
    private long _nextId = 1;

    public void CompleteUniqueKey(string key) => _activeUniqueKeys.Remove(key);

    public Task<Job> EnqueueAsync<TPayload>(string type, TPayload payload, JobEnqueueOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (EnqueueException is not null)
        {
            throw EnqueueException;
        }

        if (!string.IsNullOrEmpty(options?.UniqueKey) && !_activeUniqueKeys.Add(options.UniqueKey))
        {
            return Task.FromResult(new Job
            {
                Id = 0,
                PluginId = CloudMediaIds.Plugin,
                Type = type,
                UniqueKey = options.UniqueKey,
                RunAt = DateTimeOffset.UtcNow,
                Status = JobStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        Enqueued.Add((type, payload, options));
        var job = new Job
        {
            Id = _nextId++,
            PluginId = CloudMediaIds.Plugin,
            Type = type,
            UniqueKey = options?.UniqueKey,
            RunAt = DateTimeOffset.UtcNow,
            Status = JobStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        return Task.FromResult(job);
    }

    public Task<Job> EnqueueAsync(string type, JobEnqueueOptions? options = null, CancellationToken cancellationToken = default) =>
        EnqueueAsync<object?>(type, null, options, cancellationToken);

    public Task<Job> EnqueueJsonAsync(string type, JsonElement payload, JobEnqueueOptions? options = null, CancellationToken cancellationToken = default) =>
        EnqueueAsync<object?>(type, payload, options, cancellationToken);

    public Task<Job?> GetAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult<Job?>(null);
    public Task<JobPage> QueryAsync(JobQuery query, CancellationToken cancellationToken = default) => Task.FromResult(new JobPage([], 1, 50, 0));
    public Task<IReadOnlyDictionary<string, int>> CountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyDictionary<string, int>>(new Dictionary<string, int>());
    public Task<Job?> RetryAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult<Job?>(null);
    public Task<bool> DeleteAsync(long id, CancellationToken cancellationToken = default) => Task.FromResult(false);
}

internal sealed class SqliteTestFixture : IAsyncDisposable
{
    private readonly SqliteConnection _connection;
    public ServiceProvider Services { get; }
    public DbContextOptions<CloudMediaDbContext> DbOptions { get; }

    public SqliteTestFixture(Action<IServiceCollection>? configure = null)
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var builder = new DbContextOptionsBuilder<CloudMediaDbContext>()
            .UseSqlite(_connection);
        ((Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsBuilderInfrastructure)builder)
            .AddOrUpdateExtension(new PluginDbContextOptionsExtension(CloudMediaIds.Plugin));
        DbOptions = builder.Options;

        using (var db = new CloudMediaDbContext(DbOptions))
        {
            db.Database.Migrate();
        }

        var sc = new ServiceCollection();
        sc.AddSingleton(DbOptions);
        sc.AddScoped(sp => new CloudMediaDbContext(sp.GetRequiredService<DbContextOptions<CloudMediaDbContext>>()));
        sc.AddSingleton<IPluginDatabase>(new SqliteTestPluginDatabase());
        configure?.Invoke(sc);
        Services = sc.BuildServiceProvider();
    }

    public CloudMediaDbContext CreateDb() => new(DbOptions);

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private sealed class SqliteTestPluginDatabase : IPluginDatabase
    {
        public void Configure(DbContextOptionsBuilder options, string pluginId, System.Reflection.Assembly migrationsAssembly) { }

        public bool IsUniqueViolation(System.Data.Common.DbException exception) =>
            exception is SqliteException se && se.SqliteErrorCode == 19;
    }
}

internal static class TestSettingsFactory
{
    public static CloudMediaSettings CreateActive(
        bool keepLocal = true,
        bool versioning = true,
        bool fallbackToLocal = false,
        bool autoOffload = true,
        bool deleteRemote = true,
        bool protectExternal = true) => new()
    {
        Version = 1,
        Enabled = true,
        Provider = S3ProviderPresets.CloudflareR2,
        Endpoint = "https://acct.r2.cloudflarestorage.com",
        Region = "auto",
        Bucket = "test-bucket",
        AccessKeyId = "ak_test",
        ResolvedSecretAccessKey = "sk_test_123456",
        ProtectedSecretAccessKey = "enc:c2tfdGVzdF8xMjM0NTY=",
        KeyPrefix = "uploads",
        PublicBaseUrl = "https://cdn.example.com",
        KnownBaseUrls = ["https://old-cdn.example.com"],
        ForcePathStyle = true,
        UseChunkEncoding = false,
        DisablePayloadSigning = true,
        DisableDefaultChecksumValidation = true,
        SupportsConditionalPut = true,
        ObjectAcl = CloudMediaIds.Acls.None,
        AutoOffloadNewUploads = autoOffload,
        KeepLocalCopy = keepLocal,
        FallbackToLocalOnError = fallbackToLocal,
        EnableObjectVersioning = versioning,
        CacheControl = CloudMediaSettings.DefaultVersionedCacheControl,
        NormalizeUrlsOnSave = true,
        RewriteDeliveryUrls = true,
        RedirectMissingLocal = true,
        DeleteRemoteOnMediaDelete = deleteRemote,
        ProtectExternalObjectsOnDelete = protectExternal,
    };
}
