using System.Collections.Concurrent;

namespace NetPress.Plugins.LoginGuard.Tracking;

/// <summary>
/// 进程内有界固定窗口去重器（热路径零全局锁、零遍历、零外部 I/O）：
/// 同一 (UserId, DeviceId, Ip) 在固定间隔内仅放行首次采样，淘汰清理由后台线程定期执行。
/// </summary>
internal sealed class ActivityDeduplicator(int maxEntries = 20_000)
{
    private readonly ConcurrentDictionary<DedupKey, long> _nextAllowedTicks = new();
    private readonly int _maxEntries = Math.Max(512, maxEntries);
    private int _approxCount;

    internal int ApproxCount => Volatile.Read(ref _approxCount);

    public bool TryAcquire(long userId, string deviceId, string ip, DateTime utcNow, TimeSpan fixedWindow)
    {
        var nowTicks = utcNow.Ticks;
        var nextTicks = nowTicks + fixedWindow.Ticks;
        var key = new DedupKey(userId, deviceId, ip);

        while (true)
        {
            if (_nextAllowedTicks.TryGetValue(key, out var existingNext))
            {
                if (nowTicks < existingNext)
                {
                    return false;
                }

                if (_nextAllowedTicks.TryUpdate(key, nextTicks, existingNext))
                {
                    return true;
                }
            }
            else
            {
                if (Volatile.Read(ref _approxCount) >= _maxEntries)
                {
                    return true;
                }

                if (_nextAllowedTicks.TryAdd(key, nextTicks))
                {
                    Interlocked.Increment(ref _approxCount);
                    return true;
                }
            }
        }
    }

    /// <summary>由后台消费线程定期调用，安全按精确键值对清理过期项与超容项，不阻塞请求热路径。</summary>
    public void Compact(DateTime utcNow)
    {
        if (Volatile.Read(ref _approxCount) <= _maxEntries / 2)
        {
            return;
        }

        var nowTicks = utcNow.Ticks;
        foreach (var pair in _nextAllowedTicks)
        {
            if (pair.Value <= nowTicks && _nextAllowedTicks.TryRemove(pair))
            {
                Interlocked.Decrement(ref _approxCount);
            }
        }

        var current = Volatile.Read(ref _approxCount);
        if (current > _maxEntries)
        {
            var toDrop = current - (_maxEntries * 3 / 4);
            foreach (var pair in _nextAllowedTicks)
            {
                if (toDrop <= 0) break;
                if (_nextAllowedTicks.TryRemove(pair))
                {
                    Interlocked.Decrement(ref _approxCount);
                    toDrop--;
                }
            }
        }
    }

    private readonly record struct DedupKey(long UserId, string DeviceId, string Ip);
}
