using Microsoft.EntityFrameworkCore;
using NetPress.Plugins.Dbo.Data;
using NetPress.Plugins.Dbo.Engine;

namespace NetPress.Plugins.Dbo.Sql;

/// <summary>管理员常用 SQL 片段收藏及内置方言模板服务。</summary>
internal sealed class SavedQueryService(DboConnectionAccessor accessor, TimeProvider timeProvider)
{
    public IReadOnlyList<SqlTemplateItem> GetBuiltInTemplates() => accessor.Dialect.GetBuiltInTemplates();

    public async Task<IReadOnlyList<SavedQueryDto>> ListAsync(CancellationToken ct)
    {
        var rows = await accessor.DbContext.SavedQueries
            .AsNoTracking()
            .OrderByDescending(static q => q.UpdatedAt)
            .Take(200)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(Map)];
    }

    public async Task<SavedQueryDto> SaveAsync(SaveQueryRequest req, string actorName, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(req);
        var name = req.Name?.Trim() ?? "";
        var sql = req.Sql?.Trim() ?? "";
        if (name.Length == 0 || name.Length > 120)
        {
            throw new ArgumentException("片段名称必填且不能超过 120 个字符。");
        }

        if (sql.Length == 0)
        {
            throw new ArgumentException("SQL 内容不能为空。");
        }

        var db = accessor.DbContext;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        SavedQueryRow entity;
        if (req.Id is > 0)
        {
            entity = await db.SavedQueries.FirstOrDefaultAsync(q => q.Id == req.Id.Value, ct).ConfigureAwait(false)
                ?? throw new KeyNotFoundException("找不到指定的 SQL 片段。");
            entity.Name = name;
            entity.Sql = sql;
            entity.Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim();
            entity.UpdatedAt = now;
        }
        else
        {
            entity = new SavedQueryRow
            {
                Name = name,
                Sql = sql,
                Description = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim(),
                CreatedBy = actorName,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.SavedQueries.Add(entity);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return Map(entity);
    }

    public async Task<bool> DeleteAsync(long id, CancellationToken ct)
    {
        var affected = await accessor.DbContext.SavedQueries.Where(q => q.Id == id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
        return affected > 0;
    }

    private static SavedQueryDto Map(SavedQueryRow q) => new(
        q.Id,
        q.Name,
        q.Sql,
        q.Description,
        q.CreatedBy,
        new DateTimeOffset(DateTime.SpecifyKind(q.UpdatedAt, DateTimeKind.Utc)));
}
