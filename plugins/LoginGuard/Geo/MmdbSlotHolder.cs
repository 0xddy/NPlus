using System.Net;
using MaxMind.Db;

namespace NetPress.Plugins.LoginGuard.Geo;

/// <summary>已通过结构与样本校验的候选 MMDB 实例（在写锁外构建，供原子切换）。</summary>
internal sealed class ValidatedMmdbCandidate : IDisposable
{
    public required Reader Reader { get; init; }
    public required string FullPath { get; init; }
    public required string Format { get; init; }
    public required string DatabaseType { get; init; }
    public required int IpVersion { get; init; }
    public required DateTimeOffset? BuildDate { get; init; }
    public required long FileSizeBytes { get; init; }
    public required string SampleCheckSummary { get; init; }

    private int _consumed;

    internal bool TryTakeOwnership() => Interlocked.Exchange(ref _consumed, 1) == 0;

    public void Dispose()
    {
        if (TryTakeOwnership())
        {
            Reader.Dispose();
        }
    }
}

/// <summary>
/// 单个 MMDB 槽位的线程安全持有器：
/// 查询持读锁（允许无限并发），热重载与释放持写锁，且候选 Reader 始终在写锁外构建校验。
/// 严禁持锁跨 await。
/// </summary>
internal sealed class MmdbSlotHolder(MmdbSlotKind kind, string slotKey) : IDisposable
{
    private readonly ReaderWriterLockSlim _rwLock = new(LockRecursionPolicy.NoRecursion);
    private Reader? _reader;
    private string _format = "";
    private string _effectivePath = "";
    private string _databaseType = "";
    private int _ipVersion;
    private DateTimeOffset? _buildDate;
    private long? _fileSizeBytes;
    private DateTimeOffset? _loadedAt;
    private string _sampleCheckSummary = "";
    private string? _lastError;
    private int _disposed;

    public MmdbSlotKind Kind { get; } = kind;
    public string SlotKey { get; } = slotKey;

    public SlotLookupRecord Lookup(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new SlotLookupRecord { Hit = false };
        }

        _rwLock.EnterReadLock();
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || _reader is null)
            {
                return new SlotLookupRecord { Hit = false };
            }

            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && _ipVersion < 6)
            {
                return new SlotLookupRecord { Hit = false };
            }

            var raw = _reader.Find<Dictionary<string, object>>(address);
            return MmdbSchemaAdapter.Parse(_format, raw);
        }
        catch
        {
            return new SlotLookupRecord { Hit = false };
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    /// <summary>在写锁外独立打开并校验 MMDB 文件，明确将 MaxMind 格式异常映射为 InvalidDataException。</summary>
    public static ValidatedMmdbCandidate OpenAndValidate(string path, string format, FileAccessMode accessMode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException($"找不到 IP 数据库文件：{fullPath}", fullPath);
        }

        var fileSize = new FileInfo(fullPath).Length;
        if (fileSize < 32)
        {
            throw new InvalidDataException("文件过小，不是合法的 MMDB 数据库文件。");
        }

        Reader? reader = null;
        try
        {
            reader = new Reader(fullPath, accessMode);
            var metadata = reader.Metadata;
            var (summary, formatMismatch) = MmdbSchemaAdapter.ProbeSampleCompatibility(reader, format);
            if (formatMismatch)
            {
                throw new InvalidDataException(summary);
            }

            var buildDate = metadata.BuildDate == default
                ? (DateTimeOffset?)null
                : new DateTimeOffset(DateTime.SpecifyKind(metadata.BuildDate, DateTimeKind.Utc));

            var candidate = new ValidatedMmdbCandidate
            {
                Reader = reader,
                FullPath = fullPath,
                Format = format,
                DatabaseType = metadata.DatabaseType ?? "",
                IpVersion = metadata.IPVersion,
                BuildDate = buildDate,
                FileSizeBytes = fileSize,
                SampleCheckSummary = summary,
            };
            reader = null;
            return candidate;
        }
        catch (Exception ex) when (ex is InvalidDatabaseException or DeserializationException)
        {
            reader?.Dispose();
            throw new InvalidDataException($"MMDB 文件格式无效或已损坏：{ex.Message}", ex);
        }
        catch
        {
            reader?.Dispose();
            throw;
        }
    }

    /// <summary>将已校验的候选 Reader 原子切入生效态并释放旧实例。</summary>
    public void CommitCandidate(ValidatedMmdbCandidate candidate, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!candidate.TryTakeOwnership())
        {
            throw new InvalidOperationException("候选 MMDB 实例已被消费。");
        }

        var loadedAt = clock.GetUtcNow();
        Reader? previous = null;

        if (Volatile.Read(ref _disposed) != 0)
        {
            candidate.Reader.Dispose();
            return;
        }

        _rwLock.EnterWriteLock();
        try
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                candidate.Reader.Dispose();
                return;
            }

            previous = _reader;
            _reader = candidate.Reader;
            _format = candidate.Format;
            _effectivePath = candidate.FullPath;
            _databaseType = candidate.DatabaseType;
            _ipVersion = candidate.IpVersion;
            _buildDate = candidate.BuildDate;
            _fileSizeBytes = candidate.FileSizeBytes;
            _loadedAt = loadedAt;
            _sampleCheckSummary = candidate.SampleCheckSummary;
            _lastError = null;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }

        previous?.Dispose();
    }

    /// <summary>一步验证并热加载指定路径。</summary>
    public void LoadFromFile(string path, string format, FileAccessMode accessMode, TimeProvider clock)
    {
        try
        {
            using var candidate = OpenAndValidate(path, format, accessMode);
            CommitCandidate(candidate, clock);
        }
        catch (Exception ex)
        {
            RecordError(path, format, $"加载失败：{ex.Message}");
            throw;
        }
    }

    public void Unload(string? reason = null)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        Reader? previous;
        _rwLock.EnterWriteLock();
        try
        {
            previous = _reader;
            _reader = null;
            _effectivePath = "";
            _databaseType = "";
            _ipVersion = 0;
            _buildDate = null;
            _fileSizeBytes = null;
            _loadedAt = null;
            _sampleCheckSummary = "";
            _lastError = reason;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }

        previous?.Dispose();
    }

    public void RecordError(string path, string format, string error)
    {
        if (Volatile.Read(ref _disposed) != 0) return;

        _rwLock.EnterWriteLock();
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (_reader is null)
            {
                _effectivePath = path;
                _format = format;
            }

            _lastError = error;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }
    }

    public bool IsLoaded
    {
        get
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            _rwLock.EnterReadLock();
            try
            {
                return Volatile.Read(ref _disposed) == 0 && _reader is not null;
            }
            finally
            {
                _rwLock.ExitReadLock();
            }
        }
    }

    public bool IsLoadedFor(string fullPath, string format)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(fullPath)) return false;
        _rwLock.EnterReadLock();
        try
        {
            return Volatile.Read(ref _disposed) == 0
                && _reader is not null
                && string.Equals(_effectivePath, fullPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(_format, format, StringComparison.Ordinal);
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public MmdbSlotStatus GetStatus(Settings.MmdbSlotConfig config)
    {
        var defaultUrl = LoginGuardIds.DefaultMmdbUrls.ForSlot(SlotKey);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new MmdbSlotStatus(
                SlotKey,
                config.Enabled,
                config.Mode,
                config.Format,
                false,
                "",
                config.ExternalPath,
                config.ManagedFileName,
                config.RemoteUrl,
                defaultUrl,
                config.AutoUpdate,
                config.UpdateIntervalDays,
                config.LastSyncAt,
                config.LastSyncStatus,
                config.LastSyncMessage,
                "",
                0,
                null,
                null,
                null,
                "",
                "已释放");
        }

        _rwLock.EnterReadLock();
        try
        {
            return new MmdbSlotStatus(
                SlotKey,
                config.Enabled,
                config.Mode,
                config.Format,
                _reader is not null,
                _effectivePath,
                config.ExternalPath,
                config.ManagedFileName,
                config.RemoteUrl,
                defaultUrl,
                config.AutoUpdate,
                config.UpdateIntervalDays,
                config.LastSyncAt,
                config.LastSyncStatus,
                config.LastSyncMessage,
                _databaseType,
                _ipVersion,
                _buildDate,
                _fileSizeBytes,
                _loadedAt,
                _sampleCheckSummary,
                _lastError);
        }
        finally
        {
            _rwLock.ExitReadLock();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Reader? previous;
        _rwLock.EnterWriteLock();
        try
        {
            previous = _reader;
            _reader = null;
        }
        finally
        {
            _rwLock.ExitWriteLock();
        }

        previous?.Dispose();
        _rwLock.Dispose();
    }
}
