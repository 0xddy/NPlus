using System.Threading.Channels;

namespace NetPress.Plugins.LoginGuard.Tracking;

/// <summary>热路径同步提取的轻量不可变采集快照。</summary>
internal readonly record struct CapturedActivity(
    long UserId,
    string EventType,
    string AuthMethod,
    string Ip,
    string DeviceId,
    string UserAgent,
    DateTime OccurredAtUtc);

/// <summary>
/// 有界内存通道：仅承载 login / sample 观测快照，永不阻塞热路径；
/// 通过 .NET 10 Channel.CreateBounded 的 itemDropped 回调准确统计满载淘汰量。
/// </summary>
internal sealed class ActivityIngestionQueue
{
    private readonly Channel<CapturedActivity> _channel;
    private long _droppedCount;
    private long _enqueuedCount;

    public ActivityIngestionQueue(int capacity = 4096)
    {
        var options = new BoundedChannelOptions(Math.Max(64, capacity))
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        };
        _channel = Channel.CreateBounded<CapturedActivity>(options, OnDropped);
    }

    public ChannelReader<CapturedActivity> Reader => _channel.Reader;

    public long DroppedCount => Volatile.Read(ref _droppedCount);
    public long EnqueuedCount => Volatile.Read(ref _enqueuedCount);
    public int PendingCount => _channel.Reader.CanCount ? _channel.Reader.Count : 0;

    public bool TryEnqueue(in CapturedActivity item)
    {
        if (_channel.Writer.TryWrite(item))
        {
            Interlocked.Increment(ref _enqueuedCount);
            return true;
        }

        return false;
    }

    public void Complete() => _channel.Writer.TryComplete();

    private void OnDropped(CapturedActivity _) => Interlocked.Increment(ref _droppedCount);
}
