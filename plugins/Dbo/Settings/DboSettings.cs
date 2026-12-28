namespace NetPress.Plugins.Dbo.Settings;

/// <summary>NP-DBO 配置模型（全字段明文回显，纯手动清理模式）。</summary>
internal sealed record DboSettings
{
    public static DboSettings Default { get; } = new();

    // 清理保留策略
    public int KeepRevisionsPerContent { get; init; } = 5;
    public int RevisionRetentionDays { get; init; } = 14;
    public int AutosaveRetentionDays { get; init; } = 7;
    public int SpamCommentRetentionDays { get; init; } = 0;
    public int TrashedCommentRetentionDays { get; init; } = 0;
    public int PendingCommentRetentionDays { get; init; } = 30;
    public int SucceededJobRetentionDays { get; init; } = 7;
    public int DeadJobRetentionDays { get; init; } = 30;
    public int ExpiredTokenGraceDays { get; init; } = 1;
    public int StaleDraftRetentionDays { get; init; } = 90;
    public int SlugHistoryRetentionDays { get; init; } = 180;
    public int AuditLogRetentionDays { get; init; } = 180;

    // 执行与显示偏好
    public int DefaultPageSize { get; init; } = 50;
    public int SqlTimeoutSeconds { get; init; } = 30;
    public int SqlMaxRows { get; init; } = 500;
    public int ImportMaxFileMb { get; init; } = 20;
    public bool MaskSensitiveColumnsByDefault { get; init; } = true;
    public bool SqlDefaultReadOnlyGuard { get; init; } = false;
    public bool AutoInvalidateCacheOnWrite { get; init; } = true;

    public DboSettings Normalize() => this with
    {
        KeepRevisionsPerContent = Math.Clamp(KeepRevisionsPerContent, 0, 200),
        RevisionRetentionDays = Math.Clamp(RevisionRetentionDays, 0, 3650),
        AutosaveRetentionDays = Math.Clamp(AutosaveRetentionDays, 0, 365),
        SpamCommentRetentionDays = Math.Clamp(SpamCommentRetentionDays, 0, 3650),
        TrashedCommentRetentionDays = Math.Clamp(TrashedCommentRetentionDays, 0, 3650),
        PendingCommentRetentionDays = Math.Clamp(PendingCommentRetentionDays, 0, 3650),
        SucceededJobRetentionDays = Math.Clamp(SucceededJobRetentionDays, 0, 3650),
        DeadJobRetentionDays = Math.Clamp(DeadJobRetentionDays, 0, 3650),
        ExpiredTokenGraceDays = Math.Clamp(ExpiredTokenGraceDays, 0, 365),
        StaleDraftRetentionDays = Math.Clamp(StaleDraftRetentionDays, 1, 3650),
        SlugHistoryRetentionDays = Math.Clamp(SlugHistoryRetentionDays, 1, 3650),
        AuditLogRetentionDays = Math.Clamp(AuditLogRetentionDays, 7, 3650),
        DefaultPageSize = DefaultPageSize is 20 or 50 or 100 or 200 ? DefaultPageSize : 50,
        SqlTimeoutSeconds = Math.Clamp(SqlTimeoutSeconds, 5, 120),
        SqlMaxRows = Math.Clamp(SqlMaxRows, 50, 5000),
        ImportMaxFileMb = Math.Clamp(ImportMaxFileMb, 1, 100),
    };
}
