using System.Globalization;
using NetPress.Plugins.Dbo.Engine;

namespace NetPress.Plugins.Dbo.Browser;

/// <summary>跨全库或指定多表关键词检索（单表聚合同时产出命中总数与命中列清单）。</summary>
internal sealed class DatabaseSearchService(
    DboConnectionAccessor accessor,
    TableOwnershipClassifier ownershipClassifier,
    TimeProvider timeProvider)
{
    public async Task<DatabaseSearchResponse> SearchAsync(DatabaseSearchRequest req, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var query = req.Query?.Trim() ?? "";
        if (query.Length == 0)
        {
            throw new ArgumentException("请输入搜索关键词。");
        }

        var start = timeProvider.GetUtcNow();
        var matchMode = req.MatchMode is "exact" or "prefix" ? req.MatchMode : "contains";
        var pattern = LikePatternHelper.BuildPattern(query, matchMode);

        await using var borrowed = await accessor.BorrowAsync(ct).ConfigureAwait(false);
        var conn = borrowed.Connection;
        var d = accessor.Dialect;

        var rawTables = await d.ListRawTablesAsync(conn, ct).ConfigureAwait(false);
        var ownerCtx = await ownershipClassifier.LoadContextAsync(conn, d, rawTables, ct).ConfigureAwait(false);
        var selectedSet = req.Tables is { Count: > 0 }
            ? new HashSet<string>(req.Tables, StringComparer.OrdinalIgnoreCase)
            : null;

        var hits = new List<DatabaseSearchHit>();
        var scanned = 0;
        var failedTables = 0;
        var failedTableErrors = new List<string>();
        long totalMatches = 0;

        foreach (var raw in rawTables)
        {
            if (string.Equals(raw.Kind, "shadow", StringComparison.OrdinalIgnoreCase)
                || string.Equals(raw.Kind, "virtual", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var (own, label, _) = ownershipClassifier.Classify(raw.Name, raw.Kind, ownerCtx);
            if (own == "system" && selectedSet is null)
            {
                continue;
            }

            if (selectedSet is not null)
            {
                if (!selectedSet.Contains(raw.Name))
                {
                    continue;
                }
            }
            else if (req.Scope == "core" && own != "core")
            {
                continue;
            }
            else if (req.Scope == "plugins" && own is not ("plugin_active" or "plugin_disabled" or "plugin_suspected_orphan"))
            {
                continue;
            }

            var schema = await d.GetTableSchemaAsync(conn, raw.Name, ct).ConfigureAwait(false);
            if (schema is null)
            {
                continue;
            }

            var cols = schema.Columns.Where(static c => !c.IsBinary && !c.IsSensitive).ToList();
            if (cols.Count == 0)
            {
                continue;
            }

            scanned++;
            var predicates = cols.Select(c => d.FormatLikePredicate(d.QuoteIdentifier(c.Name), "@kw", caseInsensitive: true)).ToList();
            var colSums = predicates.Select((p, idx) => $"COALESCE(SUM(CASE WHEN {p} THEN 1 ELSE 0 END), 0) AS c{idx}");
            var anyWhere = string.Join(" OR ", predicates);
            var sql = $"SELECT COUNT(*), {string.Join(", ", colSums)} FROM {d.QuoteTable(schema.Name, schema.Schema)} WHERE {anyWhere}";

            try
            {
                await using var cmd = borrowed.CreateCommand(sql, timeoutSeconds: 5);
                d.AddParameter(cmd, "@kw", pattern);
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var count = reader.IsDBNull(0) ? 0L : Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                    if (count > 0)
                    {
                        var matchedCols = new List<string>();
                        for (var i = 0; i < cols.Count; i++)
                        {
                            var colHits = reader.IsDBNull(i + 1) ? 0L : Convert.ToInt64(reader.GetValue(i + 1), CultureInfo.InvariantCulture);
                            if (colHits > 0)
                            {
                                matchedCols.Add(cols[i].Name);
                            }
                        }

                        hits.Add(new DatabaseSearchHit(schema.Name, own, label, count, matchedCols));
                        totalMatches += count;
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 单表超时或不可查时计入失败表数并保留原生诊断信息，继续扫描其余表
                failedTables++;
                scanned--;
                if (failedTableErrors.Count < 10)
                {
                    failedTableErrors.Add($"{schema.Name}: {DboErrorFormatter.FormatSingleLine(ex)}");
                }
            }
        }

        hits.Sort(static (a, b) => b.MatchCount.CompareTo(a.MatchCount));
        var elapsed = Math.Max(0, (int)(timeProvider.GetUtcNow() - start).TotalMilliseconds);
        return new DatabaseSearchResponse(query, matchMode, scanned, totalMatches, elapsed, hits, failedTables, failedTableErrors);
    }
}
