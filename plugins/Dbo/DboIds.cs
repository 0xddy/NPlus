using System.Collections.Frozen;

namespace NetPress.Plugins.Dbo;

/// <summary>NP-DBO 插件常量、权限、路由、核心表与敏感列定义。</summary>
internal static class DboIds
{
    public const string Plugin = "netpress.dbo";
    public const string TablePrefix = "netpress_dbo_";
    public const string SettingsKey = "netpress.dbo";
    public const string MaintenanceLock = "netpress.dbo:maintenance";
    public const string OAuthPruneJob = "oauth.prune";

    // 能力常量（管理员默认持 Manage；非管理员默认无权，可按需授予 Cleanup）
    public const string Manage = "dbo:manage";
    public const string Cleanup = "dbo:cleanup";

    // 后台内嵌页与独立工作台路由
    public const string AdminPath = "/admin/dbo";
    public const string AdminWorkbenchPath = "/admin/dbo/workbench";
    public const string AdminTablesPath = "/admin/dbo/tables";
    public const string AdminSqlPath = "/admin/dbo/sql";
    public const string AdminSearchPath = "/admin/dbo/search";
    public const string AdminTransferPath = "/admin/dbo/transfer";
    public const string AdminSettingsPath = "/admin/dbo/settings";

    // A 组低风险安全清理项 ID 白名单
    public static readonly FrozenSet<string> SafeCleanupItems = new HashSet<string>(StringComparer.Ordinal)
    {
        "revisions",
        "autosaves",
        "spam_comments",
        "trashed_comments",
        "jobs",
        "expired_tokens",
        "oauth_prune",
    }.ToFrozenSet(StringComparer.Ordinal);

    // B 组谨慎清理项 ID 白名单（仅 dbo:manage）
    public static readonly FrozenSet<string> CautionCleanupItems = new HashSet<string>(StringComparer.Ordinal)
    {
        "trashed_contents",
        "stale_drafts",
        "pending_comments",
        "slug_history",
        "audit_log",
    }.ToFrozenSet(StringComparer.Ordinal);

    // NetPress 核心业务表白名单
    public static readonly FrozenSet<string> CoreTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sites",
        "settings",
        "shell_descriptors",
        "contents",
        "content_field_index",
        "content_terms",
        "content_revisions",
        "content_slug_history",
        "terms",
        "term_field_index",
        "comments",
        "menus",
        "menu_items",
        "media_files",
        "users",
        "roles",
        "user_claims",
        "user_roles",
        "user_logins",
        "role_claims",
        "user_tokens",
        "user_profiles",
        "access_tokens",
        "oauth_applications",
        "oauth_authorizations",
        "oauth_scopes",
        "oauth_tokens",
        "theme_templates",
        "theme_regions",
        "theme_package_generations",
        "plugin_states",
        "plugin_documents",
        "plugin_packages",
        "plugin_package_generations",
        "jobs",
        "audit_log",
        "search_documents",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // 高风险核心业务表（行编辑/删表时显示明确风险提示）
    public static readonly FrozenSet<string> HighImpactCoreTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "sites",
        "settings",
        "shell_descriptors",
        "plugin_states",
        "users",
        "roles",
        "contents",
        "comments",
        "terms",
        "media_files",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // 宿主内置非插件设置 owner 前缀/名（避免误判为疑似插件残留）
    public static readonly FrozenSet<string> CoreSettingOwners = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "netpress",
        "netpress.core",
        "netpress.identity",
        "netpress.audit",
        "netpress.content",
        "netpress.media",
        "netpress.search",
        "netpress.mail",
        "netpress.jobs",
        "netpress.theming",
        "netpress.admin",
        "netpress.classic-editor",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // 高敏凭据列（列表默认掩码，审计日志脱敏）
    private static readonly FrozenDictionary<string, FrozenSet<string>> SensitiveColumns =
        new Dictionary<string, FrozenSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["users"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "password_hash", "security_stamp", "concurrency_stamp" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["access_tokens"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "hash" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["oauth_tokens"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "payload", "reference_id" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["oauth_applications"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "client_secret" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
            ["user_tokens"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "value" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase),
        }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool IsSensitiveColumn(string tableName, string columnName) =>
        SensitiveColumns.TryGetValue(tableName, out var cols) && cols.Contains(columnName);

    public static bool IsSystemInternalTable(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            return false;
        }

        return tableName.StartsWith("__EFMigrationsHistory", StringComparison.OrdinalIgnoreCase)
            || tableName.StartsWith("__efmigrations", StringComparison.OrdinalIgnoreCase)
            || tableName.StartsWith("__netpress_", StringComparison.OrdinalIgnoreCase)
            || tableName.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase)
            || string.Equals(tableName, "search_fts", StringComparison.OrdinalIgnoreCase)
            || tableName.StartsWith("search_fts_", StringComparison.OrdinalIgnoreCase);
    }
}
