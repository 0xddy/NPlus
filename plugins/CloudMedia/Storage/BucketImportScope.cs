namespace NetPress.Plugins.CloudMedia.Storage;

/// <summary>云端桶零拷贝导入请求上下文（一次性消费，仅绑定原件、不误绑缩略图与音频封面）。</summary>
internal sealed class BucketImportContext(string sourceRemoteKey, long sizeBytes, string etag, string contentType)
{
    private int _consumed;

    public string SourceRemoteKey { get; } = sourceRemoteKey;
    public long SizeBytes { get; } = sizeBytes;
    public string ETag { get; } = etag;
    public string ContentType { get; } = contentType;

    public bool TryConsumeForOriginal() =>
        Interlocked.CompareExchange(ref _consumed, 1, 0) == 0;

    /// <summary>若持久化阶段失败，撤销消费状态以便安全清理。</summary>
    public void ReleaseConsumption() => Volatile.Write(ref _consumed, 0);
}

/// <summary>基于 AsyncLocal 的零拷贝导入作用域。</summary>
internal static class BucketImportScope
{
    private static readonly AsyncLocal<BucketImportContext?> CurrentSlot = new();

    public static BucketImportContext? Current => CurrentSlot.Value;

    public static IDisposable Begin(BucketImportContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var previous = CurrentSlot.Value;
        CurrentSlot.Value = context;
        return new ScopeGuard(previous);
    }

    private sealed class ScopeGuard(BucketImportContext? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CurrentSlot.Value = previous;
        }
    }
}
