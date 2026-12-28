using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Admin;
using NetPress.Data;
using NetPress.Plugins;
using NetPress.Plugins.Dbo.Admin;
using NetPress.Plugins.Dbo.Browser;
using NetPress.Plugins.Dbo.Cleanup;
using NetPress.Plugins.Dbo.Data;
using NetPress.Plugins.Dbo.Engine;
using NetPress.Plugins.Dbo.Settings;
using NetPress.Plugins.Dbo.Sql;
using NetPress.Plugins.Dbo.Transfer;
using NetPress.Settings;
using NetPress.Users;

[assembly: PluginEntry(typeof(NetPress.Plugins.Dbo.DboPlugin))]

namespace NetPress.Plugins.Dbo;

/// <summary>
/// NP-DBO（netpress.dbo）插件入口：
/// 零宿主基座改动、零后台定时任务、原生支持 SQLite / PostgreSQL / MySQL 8.4+，
/// 兼顾 NetPress 智能清理优化（对标 WP-Optimize）与完整数据库管理工作台（对标 phpMyAdmin）。
/// </summary>
public sealed class DboPlugin : Plugin
{
    private static readonly (string Url, bool AllowCleanup, bool IsSettings)[] EmbeddedPages =
    [
        (DboIds.AdminPath, true, true),
        (DboIds.AdminSettingsPath, false, false),
    ];

    private static readonly string[] WorkbenchPages =
    [
        DboIds.AdminWorkbenchPath,
        DboIds.AdminTablesPath,
        DboIds.AdminSqlPath,
        DboIds.AdminSearchPath,
        DboIds.AdminTransferPath,
    ];

    /// <inheritdoc />
    public override void ConfigureServices(IServiceCollection services, PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(context);

        services.AddPluginDbContext<DboDbContext>(context);

        services.AddScoped<DboSettingsStore>();
        services.AddScoped<DboConnectionAccessor>();
        services.AddScoped<TableOwnershipClassifier>();
        services.AddScoped<DboCacheSynchronizer>();

        services.AddScoped<CleanupService>();
        services.AddScoped<TableSchemaService>();
        services.AddScoped<TableDataService>();
        services.AddScoped<DatabaseSearchService>();
        services.AddScoped<SqlExecutionService>();
        services.AddScoped<SavedQueryService>();
        services.AddScoped<ExportService>();
        services.AddScoped<ImportService>();
    }

    /// <inheritdoc />
    public override void Configure(IShellBuilder shell)
    {
        ArgumentNullException.ThrowIfNull(shell);

        shell.Capabilities.Add(
            DboIds.Manage,
            "完整管理站点数据库（含全部 SQL、表结构、数据编辑、全库搜索与导入导出）",
            CoreRoles.Administrator);
        shell.Capabilities.Add(
            DboIds.Cleanup,
            "仅查看数据库健康概况并按已保存策略执行安全预设清理与常规维护");

        foreach (var (url, allowCleanup, isSettings) in EmbeddedPages)
        {
            shell.Admin.Pages.Module(new AdminModulePage
            {
                Url = url,
                Title = "DBO",
                Module = "admin/dbo.js",
                Style = "admin/dbo.css",
                Capabilities = allowCleanup ? [DboIds.Manage, DboIds.Cleanup] : [DboIds.Manage],
                IsPluginSettings = isSettings,
            });
        }

        // 独立全屏数据库工作台（新标签页打开，仅 dbo:manage）及旧管理直链兼容
        foreach (var url in WorkbenchPages)
        {
            shell.Admin.Pages.Module(new AdminModulePage
            {
                Url = url,
                Title = "DBO 数据库工作台",
                Module = "admin/workbench.js",
                Style = "admin/workbench.css",
                Capabilities = [DboIds.Manage],
            });
        }

        // 在「管理」分组下独立注册醒目一级菜单「DBO」
        shell.Admin.Menu.Add(
            id: "dbo",
            label: "DBO",
            url: DboIds.AdminPath,
            icon: "database",
            group: AdminMenuGroups.Manage,
            order: 25,
            capability: [DboIds.Manage, DboIds.Cleanup]);

        shell.Admin.Commands.Add(
            DboIds.Plugin + ":dashboard",
            "DBO 数据库管理",
            DboIds.AdminPath,
            icon: "database",
            group: "Tools",
            DboIds.Manage,
            DboIds.Cleanup);

        shell.Admin.Commands.Add(
            DboIds.Plugin + ":workbench",
            "打开 DBO 数据库工作台",
            DboIds.AdminWorkbenchPath,
            icon: "database",
            group: "Tools",
            DboIds.Manage);

        shell.Api.Map("v1", DboApi.Map);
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
        await using var lease = await locks.AcquireAsync(DboIds.MaintenanceLock, ct).ConfigureAwait(false);

        var settingsStore = context.Services.GetService<ISettingStore>();
        if (settingsStore is not null)
        {
            await settingsStore.DeleteAsync(DboIds.SettingsKey, ct).ConfigureAwait(false);
        }

        await using var db = new DboDbContext(
            context.Services.CreatePluginDbContextOptions<DboDbContext>(context.Plugin));

        foreach (var table in new[] { "saved_queries", "cleanup_runs" })
        {
#pragma warning disable EF1003
            await db.Database.ExecuteSqlRawAsync("DROP TABLE IF EXISTS " + db.TablePrefix + table, ct).ConfigureAwait(false);
#pragma warning restore EF1003
        }

#pragma warning disable EF1003
        await db.Database.ExecuteSqlRawAsync(
            "DROP TABLE IF EXISTS " + PluginDbContext.MigrationsHistoryTableOf(DboIds.Plugin),
            ct).ConfigureAwait(false);
#pragma warning restore EF1003
    }
}
