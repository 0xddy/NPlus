using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetPress.Admin;
using NetPress.Assets;
using NetPress.Audit;
using NetPress.Contents;
using NetPress.Data;
using NetPress.Hooks;
using NetPress.Jobs;
using NetPress.Media;
using NetPress.Plugins;
using NetPress.Plugins.CloudMedia.Admin;
using NetPress.Plugins.CloudMedia.Contracts;
using NetPress.Plugins.CloudMedia.Data;
using NetPress.Plugins.CloudMedia.Delivery;
using NetPress.Plugins.CloudMedia.S3;
using NetPress.Plugins.CloudMedia.Settings;
using NetPress.Plugins.CloudMedia.Storage;
using NetPress.Plugins.CloudMedia.Sync;
using NetPress.Routing;
using NetPress.Settings;
using NetPress.Shells;
using NetPress.Sites;
using NetPress.Users;

[assembly: PluginEntry(typeof(NetPress.Plugins.CloudMedia.CloudMediaPlugin))]

namespace NetPress.Plugins.CloudMedia;

/// <summary>
/// NetPress Cloud Media 插件：
/// 对标 WP Offload Media 应用架构，零改宿主基座与核心表，实现标准 S3 协议接管、多云预设、
/// 存量双向同步与本地空间释放、写库规范化 + 输出期重写及云端桶零拷贝导入。
/// </summary>
public sealed class CloudMediaPlugin : Plugin
{
    private static readonly (string Url, string Title, bool IsSettings)[] Pages =
    [
        (CloudMediaIds.AdminPath, "云存储", true),
        (CloudMediaIds.AdminObjectsPath, "云存储", false),
        (CloudMediaIds.AdminSettingsPath, "云存储", false),
        (CloudMediaIds.AdminBucketPath, "云存储", false),
    ];

    private CloudMediaRuntimeState? _runtime;
    private readonly CloudObjectIndex _index = new();
    private volatile ISiteInfo? _siteInfo;

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services, PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.AddPluginDbContext<CloudMediaDbContext>(context);
        services.AddAuditSensitiveSettingFields(
            CloudMediaIds.SettingsKey,
            "secretAccessKey",
            "protectedSecretAccessKey");

        services.AddSingleton<CloudMediaRuntimeState>(sp =>
        {
            var state = new CloudMediaRuntimeState(sp.GetService<IConfiguration>());
            _runtime = state;
            return state;
        });
        services.AddSingleton(_index);
        services.AddSingleton<IS3ClientFactory, S3ClientFactory>();
        services.AddSingleton<ICloudMediaStorage, CloudMediaStorage>();
        services.AddSingleton<S3ConnectionTester>();

        // 替换宿主 IFileStoreResolver，包装宿主原始 keyed "local" 存储，保持 media_files.Storage="local" 不变。
        services.AddSingleton<CloudHybridFileStore>(static sp => new CloudHybridFileStore(
            sp.GetRequiredKeyedService<IFileStore>("local"),
            sp.GetRequiredService<CloudMediaRuntimeState>(),
            sp.GetRequiredService<CloudObjectIndex>(),
            sp.GetRequiredService<IS3ClientFactory>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ILogger<CloudHybridFileStore>>()));

        services.AddSingleton<IFileStoreResolver>(static sp => new CloudFileStoreResolver(
            sp,
            sp.GetRequiredService<CloudHybridFileStore>(),
            sp.GetRequiredService<CloudMediaRuntimeState>(),
            sp.GetService<IConfiguration>()));

        // 输出期整页 HTML 兜底重写（在写入 OutputCache 之前执行）。
        services.AddSingleton<IPublicDocumentTransform, PublicDocumentUrlTransform>();
        services.AddSingleton<MissingLocalFallbackHandler>();
        services.AddSingleton<ContentDeliveryFilters>();
        services.AddSingleton<ContentNormalizeFilter>();

        // 请求 / 任务作用域服务。
        services.AddScoped<CloudMediaSettingsStore>();
        services.AddScoped<CloudBucketBrowser>();
        services.AddSingleton<CloudObjectPreviewer>();
        services.AddScoped<CloudSyncService>();
        services.AddScoped<CloudSyncBatchJob>();
        services.AddScoped<CloudMaintenanceJob>();
    }

    /// <inheritdoc />
    public override void Configure(IShellBuilder shell)
    {
        ArgumentNullException.ThrowIfNull(shell);

        shell.Capabilities.Add(CloudMediaIds.View, "查看云存储媒体状态、同步进度与云端桶列表", CoreRoles.Administrator);
        shell.Capabilities.Add(CloudMediaIds.Manage, "管理云存储连接、交付策略、批量同步与桶导入", CoreRoles.Administrator);

        foreach (var (url, title, isSettings) in Pages)
        {
            shell.Admin.Pages.Module(new AdminModulePage
            {
                Url = url,
                Title = title,
                Module = "admin/cloud-media.js",
                Style = "admin/cloud-media.css",
                Capabilities = [CloudMediaIds.View, CloudMediaIds.Manage],
                IsPluginSettings = isSettings,
            });
        }

        shell.Admin.Menu.AddChild(
            AdminMenuIds.Media,
            "cloud-media",
            "云存储",
            CloudMediaIds.AdminPath,
            order: 30,
            capability: [CloudMediaIds.View, CloudMediaIds.Manage]);

        shell.Admin.Commands.Add(
            CloudMediaIds.Plugin + ":dashboard",
            "云存储媒体",
            CloudMediaIds.AdminPath,
            icon: "media",
            group: "Media",
            CloudMediaIds.View,
            CloudMediaIds.Manage);

        shell.Api.Map("v1", CloudMediaApi.Map);

        // Shell 就绪后预热配置快照、加载内存对象索引并恢复意外中断任务。
        shell.Hooks.On(
            ShellHooks.Ready,
            async (_, context) =>
            {
                _siteInfo = context.Services.GetService<ISiteInfo>();
                _runtime = context.Services.GetRequiredService<CloudMediaRuntimeState>();
                var settingsStore = context.Services.GetRequiredService<CloudMediaSettingsStore>();
                await settingsStore.ReadAsync(context.CancellationToken);
                var sync = context.Services.GetRequiredService<CloudSyncService>();
                await sync.WarmupAsync(context.CancellationToken);
            },
            priority: HookPriority.Early,
            id: "warmup");

        shell.Hooks.On(
            SettingsHooks.Changed.For(CloudMediaIds.SettingsKey),
            static async (_, context) =>
            {
                var settingsStore = context.Services.GetRequiredService<CloudMediaSettingsStore>();
                await settingsStore.ReadAsync(context.CancellationToken);
                context.Services.GetRequiredService<IS3ClientFactory>().Invalidate();
            },
            id: "reload-settings");

        // 媒体入库与更新时回填 objects.media_id 与文件角色（Updated 已覆盖编辑与还原，无需订阅 Edited）。
        shell.Hooks.On(
            MediaHooks.Uploaded,
            static (args, context) => new ValueTask(
                context.Services.GetRequiredService<CloudSyncService>().BackfillMediaAssociationAsync(args.Item, context.CancellationToken)),
            priority: HookPriority.Late,
            id: "backfill-uploaded");

        shell.Hooks.On(
            MediaHooks.Updated,
            static (args, context) => new ValueTask(
                context.Services.GetRequiredService<CloudSyncService>().BackfillMediaAssociationAsync(args.After, context.CancellationToken)),
            priority: HookPriority.Late,
            id: "backfill-updated");

        // 写库前反向规范化云端 URL -> 站内标准路径（Url 字段与 FeaturedImageUrl 保持本站绝对地址）。
        shell.Hooks.FilterAsync(
            ContentHooks.Normalize,
            static (draft, _, context) =>
            {
                var filter = context.Services.GetRequiredService<ContentNormalizeFilter>();
                return ValueTask.FromResult(filter.Apply(draft));
            },
            priority: HookPriority.Early,
            id: "normalize-media-urls");

        // 输出期正向重写：正文同步过滤器（覆盖匿名访客与已登录预览）。
        shell.Hooks.Filter(
            ContentHooks.Body,
            (html, _) =>
            {
                var runtime = _runtime;
                if (runtime is null || html.IsEmpty || _index.Count == 0)
                {
                    return html;
                }

                var settings = runtime.Current;
                if (!settings.IsActiveDelivery || !settings.RewriteDeliveryUrls)
                {
                    return html;
                }

                var rewritten = MediaUrlRewriter.RewriteHtmlToCloud(
                    html.Value,
                    runtime.MediaPublicPath,
                    _siteInfo?.Current.PublicUrl,
                    settings,
                    _index);
                return string.Equals(rewritten, html.Value, StringComparison.Ordinal) ? html : new Html(rewritten);
            },
            priority: HookPriority.Late,
            id: "rewrite-body-urls");

        // 输出期正向重写：特色图异步过滤器。
        shell.Hooks.FilterAsync(
            ContentHooks.FeaturedImage,
            static (image, _, context) =>
            {
                var filters = context.Services.GetRequiredService<ContentDeliveryFilters>();
                return ValueTask.FromResult(filters.RewriteFeaturedImage(image));
            },
            priority: HookPriority.Late,
            id: "rewrite-featured-image");

        // 删除本地副本后，对直连 /media/... 的缺失请求固定返回 302 跳转至云端/CDN 地址。
        shell.Hooks.Takeover(
            RequestHooks.Starting,
            static (http, context) =>
                context.Services.GetRequiredService<MissingLocalFallbackHandler>().HandleAsync(http),
            priority: 10,
            id: "missing-local-redirect");

        // 2 个精简后台任务：统一分片同步（含桶导入）+ 每日维护对账（UTC 20:10 = 北京时间 04:10）。
        shell.Jobs.Add<CloudSyncBatchJob, SyncBatchJobPayload>(CloudMediaIds.SyncBatchJob, maxAttempts: 3);
        shell.Jobs.AddRecurring<CloudMaintenanceJob>(CloudMediaIds.MaintenanceJob, "10 20 * * *");
    }

    /// <inheritdoc />
    public override async Task OnUninstallingAsync(PluginLifecycleContext context, bool deleteData)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!deleteData)
        {
            return;
        }

        var ct = context.CancellationToken;
        var locks = context.Services.GetRequiredService<IDistributedLock>();
        await using var lease = await locks.AcquireAsync(CloudMediaIds.MaintenanceLock, ct);

        // 1. 删除插件设置项（绝不触碰 S3 桶内对象或本地已有媒体文件）。
        var settingsStore = context.Services.GetService<ISettingStore>();
        if (settingsStore is not null)
        {
            await settingsStore.DeleteAsync(CloudMediaIds.SettingsKey, ct);
        }

        // 2. 删除插件任务队列记录。
        var jobs = context.Services.GetRequiredService<IJobQueue>();
        while (true)
        {
            var page = await jobs.QueryAsync(
                new JobQuery
                {
                    PluginId = CloudMediaIds.Plugin,
                    Statuses = [JobStatus.Pending, JobStatus.Failed, JobStatus.Dead, JobStatus.Succeeded],
                    PageSize = 500,
                },
                ct);
            if (page.Items.Count == 0)
            {
                break;
            }

            var removed = 0;
            foreach (var job in page.Items)
            {
                removed += await jobs.DeleteAsync(job.Id, ct) ? 1 : 0;
            }

            if (removed == 0)
            {
                break;
            }
        }

        // 3. 临时构造 DbContext 删除 3 张表与迁移历史表。
        await using var db = new CloudMediaDbContext(
            context.Services.CreatePluginDbContextOptions<CloudMediaDbContext>(context.Plugin));

        foreach (var table in new[] { "sync_errors", "sync_runs", "objects" })
        {
#pragma warning disable EF1003
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS " + db.TablePrefix + table, ct);
#pragma warning restore EF1003
        }

#pragma warning disable EF1003
        await db.Database.ExecuteSqlRawAsync(
            "DROP TABLE IF EXISTS " + PluginDbContext.MigrationsHistoryTableOf(CloudMediaIds.Plugin),
            ct);
#pragma warning restore EF1003
    }
}
