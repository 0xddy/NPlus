using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NetPress.Admin;
using NetPress.Data;
using NetPress.Hooks;
using NetPress.Jobs;
using NetPress.Plugins;
using NetPress.Plugins.LoginGuard.Admin;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Jobs;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Plugins.LoginGuard.Tracking;
using NetPress.Routing;
using NetPress.Settings;
using NetPress.Users;

[assembly: PluginEntry(typeof(NetPress.Plugins.LoginGuard.LoginGuardPlugin))]

namespace NetPress.Plugins.LoginGuard;

/// <summary>
/// NetPress 通用账号登录异常监测与疑似共享账号研判插件：
/// 主题无关、纯离线统一 MMDB 三槽位解析、全非阻塞内存通道采样、五维风险证据链与管理员手动处置。
/// </summary>
public sealed class LoginGuardPlugin : Plugin
{
    private static readonly (string Url, string Title, bool IsSettings)[] Pages =
    [
        (LoginGuardIds.AdminPath, "登录监测", true),
        (LoginGuardIds.AdminRisksPath, "登录监测", false),
        (LoginGuardIds.AdminUsersPath, "登录监测", false),
        (LoginGuardIds.AdminMmdbPath, "登录监测", false),
        (LoginGuardIds.AdminSettingsPath, "登录监测", false),
        (LoginGuardIds.AdminReviewsPath, "登录监测", false),
    ];

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services, PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.AddPluginDbContext<LoginGuardDbContext>(context);

        // Shell 级单例：配置快照、三槽位 MMDB、远程下载器、非阻塞内存通道、进程内去重、反代自检与后台攒批消费线程。
        services.AddSingleton<LoginGuardSettingsCache>();
        services.AddSingleton<IpGeoResolver>();
        services.AddSingleton<MmdbRemoteDownloader>();
        services.AddSingleton<MmdbFileManager>();
        services.AddSingleton<ActivityDeduplicator>();
        services.AddSingleton<ActivityIngestionQueue>();
        services.AddSingleton<ProxyHealthDetector>();
        services.AddSingleton<ActivityCollector>();
        services.AddSingleton<IHostedService, ActivityIngestionWorker>();

        // 请求/任务作用域服务。
        services.AddScoped<LoginGuardSettingsStore>();
        services.AddScoped<RiskEvaluationService>();
        services.AddScoped<RiskEvaluationJob>();
        services.AddScoped<PruneActivityJob>();
        services.AddScoped<AlertDigestJob>();
        services.AddScoped<MmdbSyncJob>();
    }

    /// <inheritdoc />
    public override void Configure(IShellBuilder shell)
    {
        ArgumentNullException.ThrowIfNull(shell);

        shell.Capabilities.Add(LoginGuardIds.View, "查看账号登录风险队列与轨迹证据", CoreRoles.Administrator);
        shell.Capabilities.Add(LoginGuardIds.Manage, "管理登录风险策略、IP 数据库与核查处置", CoreRoles.Administrator);

        foreach (var (url, title, isSettings) in Pages)
        {
            shell.Admin.Pages.Module(new AdminModulePage
            {
                Url = url,
                Title = title,
                Module = "admin/login-guard.js",
                Style = "admin/login-guard.css",
                Capabilities = [LoginGuardIds.View, LoginGuardIds.Manage],
                IsPluginSettings = isSettings,
            });
        }

        shell.Admin.Menu.AddChild(
            AdminMenuIds.Users,
            "login-guard",
            "登录监测",
            LoginGuardIds.AdminPath,
            order: 45,
            capability: [LoginGuardIds.View, LoginGuardIds.Manage]);

        shell.Admin.Commands.Add(
            LoginGuardIds.Plugin + ":dashboard",
            "登录监测",
            LoginGuardIds.AdminPath,
            icon: "shield",
            group: "Users",
            LoginGuardIds.View,
            LoginGuardIds.Manage);

        shell.Api.Map("v1", LoginGuardApi.Map);

        // 全非阻塞分析钩子：只做纯内存快照提取与 TryWrite 入队，零 DB / 零外部 I/O。
        shell.Hooks.On(
            UserHooks.SignedIn,
            static (args, context) =>
            {
                context.Services.GetRequiredService<ActivityCollector>().CaptureSignIn(args);
                return ValueTask.CompletedTask;
            },
            priority: HookPriority.Late,
            id: "capture-signin");

        shell.Hooks.On(
            RequestHooks.Authenticated,
            static (http, context) =>
            {
                context.Services.GetRequiredService<ActivityCollector>().CaptureAuthenticatedRequest(http);
                return ValueTask.CompletedTask;
            },
            priority: HookPriority.Late,
            id: "capture-sample");

        // 原生 /admin/users 用户列表集成。
        shell.Hooks.FilterAsync(
            UserHooks.AdminColumns,
            static (sets, ctx, _) => UserListIntegration.AddColumnsAsync(sets, ctx),
            id: "user-columns");

        shell.Hooks.FilterAsync(
            UserHooks.AdminFilters,
            static (groups, ctx, _) => UserListIntegration.AddFiltersAsync(groups, ctx),
            id: "user-filters");

        shell.Hooks.FilterAsync(
            UserHooks.AdminRowActions,
            static (actions, args, _) => UserListIntegration.AddRowActionsAsync(actions, args),
            id: "user-row-actions");

        // 后台任务（UTC Cron：19:30 UTC = 北京时间 03:30；20:15 UTC = 北京时间 04:15）。
        shell.Jobs.Add<RiskEvaluationJob, EvaluateUserJobPayload>(LoginGuardIds.EvaluateJob);
        shell.Jobs.AddRecurring<PruneActivityJob>(LoginGuardIds.PruneJob, "30 19 * * *");
        shell.Jobs.AddRecurring<AlertDigestJob>(LoginGuardIds.AlertDigestJob, "0 */6 * * *");
        shell.Jobs.AddRecurring<MmdbSyncJob>(LoginGuardIds.MmdbSyncJob, "15 20 * * *");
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
        await using var pruneLease = await locks.AcquireAsync(LoginGuardIds.PruneLock, ct);

        // 1. 仅删除本插件登记的托管 MMDB 文件（绝不枚举整个目录，绝不触碰外部绝对路径文件）。
        var settingsStore = context.Services.GetService<ISettingStore>();
        var saved = settingsStore is null
            ? null
            : await settingsStore.GetAsync(LoginGuardIds.SettingsKey, LoginGuardJsonContext.Default.LoginGuardSettings, ct);
        if (saved is not null && !string.IsNullOrWhiteSpace(saved.ManagedStorageDirectory))
        {
            var externalPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var slot in new[] { saved.GlobalCity, saved.CnPrecision, saved.Asn })
            {
                if (slot.Mode == LoginGuardIds.MmdbModes.Path && !string.IsNullOrWhiteSpace(slot.ExternalPath))
                {
                    externalPaths.Add(Path.GetFullPath(slot.ExternalPath.Trim()));
                }
            }

            foreach (var slot in new[] { saved.GlobalCity, saved.CnPrecision, saved.Asn })
            {
                if (string.IsNullOrWhiteSpace(slot.ManagedFileName)) continue;
                var candidatePath = Path.GetFullPath(Path.Combine(saved.ManagedStorageDirectory, Path.GetFileName(slot.ManagedFileName)));
                if (!externalPaths.Contains(candidatePath) && File.Exists(candidatePath))
                {
                    File.Delete(candidatePath);
                }
            }
        }

        if (settingsStore is not null)
        {
            await settingsStore.DeleteAsync(LoginGuardIds.SettingsKey, ct);
        }

        // 2. 删除插件任务队列记录。
        var jobs = context.Services.GetRequiredService<IJobQueue>();
        while (true)
        {
            var page = await jobs.QueryAsync(
                new JobQuery
                {
                    PluginId = LoginGuardIds.Plugin,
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
        await using var db = new LoginGuardDbContext(
            context.Services.CreatePluginDbContextOptions<LoginGuardDbContext>(context.Plugin));

        foreach (var table in new[] { "reviews", "profiles", "events" })
        {
#pragma warning disable EF1003
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS " + db.TablePrefix + table, ct);
#pragma warning restore EF1003
        }

#pragma warning disable EF1003
        await db.Database.ExecuteSqlRawAsync(
            "DROP TABLE IF EXISTS " + PluginDbContext.MigrationsHistoryTableOf(LoginGuardIds.Plugin),
            ct);
#pragma warning restore EF1003
    }
}
