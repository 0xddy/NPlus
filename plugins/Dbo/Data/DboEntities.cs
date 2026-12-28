namespace NetPress.Plugins.Dbo.Data;

/// <summary>清理与引擎维护执行历史摘要（滚动保留最近 100 条）。</summary>
internal sealed class CleanupRunRow
{
    public long Id { get; set; }
    public string Trigger { get; set; } = "manual";
    public string Actor { get; set; } = "";
    public string Kind { get; set; } = "cleanup";
    public string SummaryJson { get; set; } = "{}";
    public long TotalAffected { get; set; }
    public long? ReclaimedBytes { get; set; }
    public int DurationMs { get; set; }
    public string Status { get; set; } = "succeeded";
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>管理员收藏的常用 SQL 片段。</summary>
internal sealed class SavedQueryRow
{
    public long Id { get; set; }
    public string Name { get; set; } = "";
    public string Sql { get; set; } = "";
    public string? Description { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
