using System.Data.Common;
using NetPress.Data;
using NetPress.Shells;

namespace NetPress.Plugins.Dbo.Engine;

/// <summary>
/// 精准识别表归属（核心表 / 系统内部表 / 活跃插件 / 已停用插件 / 疑似残留 / 自定义表），
/// 结合注入的 ShellDescriptor、plugin_states 与 plugin_packages，前缀冲突时保守处理。
/// </summary>
internal sealed class TableOwnershipClassifier(ShellDescriptor? shellDescriptor = null)
{
    public sealed record OwnershipContext(
        HashSet<string> ActivePlugins,
        HashSet<string> KnownStatePlugins,
        HashSet<string> InstalledPackages,
        Dictionary<string, List<string>> PrefixToPluginIds,
        HashSet<string> MigrationPrefixes)
    {
        public bool IsKnownPlugin(string pluginId) =>
            ActivePlugins.Contains(pluginId)
            || KnownStatePlugins.Contains(pluginId)
            || InstalledPackages.Contains(pluginId);
    }

    public Task<OwnershipContext> LoadContextAsync(
        DbConnection connection,
        IDboDialect dialect,
        IReadOnlyList<DbTableSummary> rawTables,
        CancellationToken ct) =>
        LoadContextAsync(connection, dialect, rawTables.Select(static t => t.Name).ToList(), ct);

    public async Task<OwnershipContext> LoadContextAsync(
        DbConnection connection,
        IDboDialect dialect,
        IReadOnlyList<string> rawTableNames,
        CancellationToken ct)
    {
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (shellDescriptor is not null)
        {
            foreach (var plugin in shellDescriptor.Plugins)
            {
                if (!string.IsNullOrWhiteSpace(plugin.Id))
                {
                    active.Add(plugin.Id);
                }
            }
        }

        var knownStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var installedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tableNames = new HashSet<string>(rawTableNames, StringComparer.OrdinalIgnoreCase);

        if (tableNames.Contains("plugin_states"))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT {dialect.QuoteIdentifier("id")}, {dialect.QuoteIdentifier("is_active")} FROM {dialect.QuoteTable("plugin_states")}";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (string.IsNullOrWhiteSpace(id))
                {
                    continue;
                }

                knownStates.Add(id);
                var isActive = !reader.IsDBNull(1) && Convert.ToInt64(reader.GetValue(1)) != 0;
                if (isActive && shellDescriptor is null)
                {
                    active.Add(id);
                }
            }
        }

        if (tableNames.Contains("plugin_packages"))
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT DISTINCT {dialect.QuoteIdentifier("plugin_id")} FROM {dialect.QuoteTable("plugin_packages")}";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var id = reader.IsDBNull(0) ? "" : reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(id))
                {
                    installedPackages.Add(id);
                }
            }
        }

        var allKnown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        allKnown.UnionWith(active);
        allKnown.UnionWith(knownStates);
        allKnown.UnionWith(installedPackages);

        var prefixMap = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pluginId in allKnown)
        {
            var prefix = PluginDbContext.TablePrefixOf(pluginId);
            if (!prefixMap.TryGetValue(prefix, out var list))
            {
                list = [];
                prefixMap[prefix] = list;
            }

            list.Add(pluginId);
        }

        var migrationPrefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tName in rawTableNames)
        {
            if (tName.StartsWith("__efmigrations_", StringComparison.OrdinalIgnoreCase) && tName.Length > "__efmigrations_".Length)
            {
                var suffix = tName["__efmigrations_".Length..].TrimEnd('_');
                if (suffix.Length > 0)
                {
                    migrationPrefixes.Add(suffix + "_");
                }
            }
        }

        return new OwnershipContext(active, knownStates, installedPackages, prefixMap, migrationPrefixes);
    }

    public (string Ownership, string? OwnerLabel, bool IsHighImpact) Classify(
        string tableName,
        string tableKind,
        OwnershipContext ctx)
    {
        if (string.Equals(tableKind, "shadow", StringComparison.OrdinalIgnoreCase)
            || DboIds.IsSystemInternalTable(tableName))
        {
            return ("system", "系统内部", true);
        }

        if (DboIds.CoreTables.Contains(tableName))
        {
            return ("core", "NetPress 核心", DboIds.HighImpactCoreTables.Contains(tableName));
        }

        // 最长前缀匹配已知插件
        string? bestPrefix = null;
        List<string>? bestPlugins = null;
        foreach (var (prefix, plugins) in ctx.PrefixToPluginIds)
        {
            if (tableName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (bestPrefix is null || prefix.Length > bestPrefix.Length))
            {
                bestPrefix = prefix;
                bestPlugins = plugins;
            }
        }

        if (bestPlugins is { Count: > 0 })
        {
            if (bestPlugins.Count > 1)
            {
                // 前缀冲突：保守标注多候选，避免误归属
                var anyActive = bestPlugins.Any(ctx.ActivePlugins.Contains);
                return (anyActive ? "plugin_active" : "plugin_disabled", string.Join(" / ", bestPlugins), false);
            }

            var pluginId = bestPlugins[0];
            return ctx.ActivePlugins.Contains(pluginId)
                ? ("plugin_active", pluginId, false)
                : ("plugin_disabled", pluginId, false);
        }

        // 未命中任何已知插件，但命中遗留的 __efmigrations_<prefix>：标注为疑似残留
        string? orphanPrefix = null;
        foreach (var prefix in ctx.MigrationPrefixes)
        {
            if (tableName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && (orphanPrefix is null || prefix.Length > orphanPrefix.Length))
            {
                orphanPrefix = prefix;
            }
        }

        if (orphanPrefix is not null)
        {
            return ("plugin_suspected_orphan", orphanPrefix.TrimEnd('_'), false);
        }

        return ("custom", "自定义表", false);
    }
}
