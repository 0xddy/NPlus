namespace NetPress.Plugins.CloudMedia.Data;

/// <summary>表 1（objects）：对象映射与同步状态台账。</summary>
internal sealed class CloudObjectRow
{
    public long Id { get; set; }
    public string LocalPath { get; set; } = "";
    public long? MediaId { get; set; }
    public string Role { get; set; } = CloudMediaIds.Roles.Unknown;
    public string Provider { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string RemoteKey { get; set; } = "";
    public string RemoteKeyHash { get; set; } = "";
    public string ETag { get; set; } = "";
    public long SizeBytes { get; set; }
    public string MimeType { get; set; } = "application/octet-stream";
    public string SyncState { get; set; } = CloudMediaIds.SyncStates.Synced;
    public bool LocalExists { get; set; }
    public bool IsExternalImport { get; set; }
    public DateTime SyncedAt { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>表 2（sync_runs）：批处理同步与导入运行记录。</summary>
internal sealed class SyncRunRow
{
    public long Id { get; set; }
    public string RunType { get; set; } = CloudMediaIds.RunTypes.Offload;
    public string Status { get; set; } = CloudMediaIds.RunStatuses.Running;
    public DateTime? CursorTime { get; set; }
    public long CursorId { get; set; }
    public string PayloadJson { get; set; } = "{}";
    public int TotalItems { get; set; }
    public int ProcessedItems { get; set; }
    public int SucceededItems { get; set; }
    public int SkippedItems { get; set; }
    public int FailedItems { get; set; }
    public long BytesTransferred { get; set; }
    public string SummaryMessage { get; set; } = "";
    public long? OperatorId { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>表 3（sync_errors）：同步、删除与桶导入失败明细。</summary>
internal sealed class SyncErrorRow
{
    public long Id { get; set; }
    public long RunId { get; set; }
    public long? MediaId { get; set; }
    public string TargetPath { get; set; } = "";
    public string ErrorCode { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
    public int RetryCount { get; set; }
    public bool Resolved { get; set; }
    public DateTime CreatedAt { get; set; }
}
