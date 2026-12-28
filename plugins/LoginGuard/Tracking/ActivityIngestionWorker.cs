using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Settings;

namespace NetPress.Plugins.LoginGuard.Tracking;

/// <summary>
/// Shell 级常驻后台消费者：
/// 1. 启动时预热设置快照与三槽位 MMDB；
/// 2. 按「满 50 条或 1.5 秒到期」真实攒批读取内存通道，单事务批量落库；
/// 3. 事件落库成功后登记待重算用户（上限保护），防抖 2 分钟后评估并在成功后移除；
/// 4. 定期在后台线程清理去重器过期项，保持请求热路径零遍历。
/// </summary>
internal sealed class ActivityIngestionWorker(
    ActivityIngestionQueue queue,
    ActivityDeduplicator deduplicator,
    LoginGuardSettingsCache settingsCache,
    IServiceScopeFactory scopeFactory,
    IpGeoResolver geoResolver,
    MmdbFileManager mmdbManager,
    ProxyHealthDetector proxyHealth,
    TimeProvider clock,
    ILogger<ActivityIngestionWorker> logger) : BackgroundService
{
    private const int BatchSize = 50;
    private const int MaxPendingEvalUsers = 5_000;
    private const int MaxBatchRetryAttempts = 2;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan EvalDebounce = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan DedupCompactInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan WarmupRetryInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ShutdownDrainBudget = TimeSpan.FromSeconds(3);

    private readonly Dictionary<long, DateTime> _pendingEvalUsers = [];
    private readonly Dictionary<long, DateTime> _lastEvaluatedAt = [];
    private DateTime _lastDedupCompactAt;
    private DateTime _lastWarmupAttemptAt;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await WarmupAsync(stoppingToken);
        _lastDedupCompactAt = clock.GetUtcNow().UtcDateTime;

        var batch = new List<CapturedActivity>(BatchSize);
        var batchFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var channelClosed = false;
            try
            {
                var nowUtc = clock.GetUtcNow().UtcDateTime;
                if (!settingsCache.IsInitialized && nowUtc - _lastWarmupAttemptAt >= WarmupRetryInterval)
                {
                    await WarmupAsync(stoppingToken);
                }

                if (batch.Count == 0)
                {
                    channelClosed = await ReadBatchAsync(batch, stoppingToken);
                }

                if (batch.Count > 0)
                {
                    await PersistBatchAsync(batch, stoppingToken);
                    batch.Clear();
                    batchFailures = 0;
                }

                await ProcessDueEvaluationsAsync(stoppingToken);

                if (channelClosed)
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (batch.Count > 0)
                {
                    batchFailures++;
                    if (batchFailures >= MaxBatchRetryAttempts)
                    {
                        logger.LogWarning(ex, "Login Guard 后台批处理连续失败 {Attempts} 次，已放弃当前 {Count} 条记录以免阻塞后续消费。", batchFailures, batch.Count);
                        batch.Clear();
                        batchFailures = 0;
                    }
                    else
                    {
                        logger.LogWarning(ex, "Login Guard 后台批处理落库失败，将在短暂等待后重试当前 {Count} 条记录。", batch.Count);
                    }
                }
                else
                {
                    logger.LogWarning(ex, "Login Guard 后台采集批处理发生异常，将在短暂等待后继续消费。");
                }

                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            finally
            {
                var compactNow = clock.GetUtcNow().UtcDateTime;
                if (compactNow - _lastDedupCompactAt >= DedupCompactInterval)
                {
                    deduplicator.Compact(compactNow);
                    _lastDedupCompactAt = compactNow;
                }
            }
        }

        await DrainRemainingAsync(batch);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        queue.Complete();
        return base.StopAsync(cancellationToken);
    }

    /// <summary>停机阶段以独立时间预算先刷出未提交的当前批，再持续循环排空通道内全部剩余批次。</summary>
    private async Task DrainRemainingAsync(List<CapturedActivity> pendingBatch)
    {
        using var drainCts = new CancellationTokenSource(ShutdownDrainBudget);
        var ct = drainCts.Token;
        var drainedCount = 0;

        try
        {
            if (pendingBatch.Count > 0)
            {
                await PersistBatchAsync(pendingBatch, ct);
                drainedCount += pendingBatch.Count;
                pendingBatch.Clear();
            }

            while (!ct.IsCancellationRequested)
            {
                while (pendingBatch.Count < BatchSize && queue.Reader.TryRead(out var item))
                {
                    pendingBatch.Add(item);
                }

                if (pendingBatch.Count == 0)
                {
                    break;
                }

                await PersistBatchAsync(pendingBatch, ct);
                drainedCount += pendingBatch.Count;
                pendingBatch.Clear();
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Login Guard 停机排空未能完全结束（已刷出 {Drained} 条，当前批剩余 {Remaining} 条）。",
                drainedCount,
                pendingBatch.Count);
        }
    }

    /// <summary>在单一 1.5 秒刷新窗口内持续攒批，直到满 50 条、窗口到期或通道关闭。</summary>
    private async Task<bool> ReadBatchAsync(List<CapturedActivity> batch, CancellationToken stoppingToken)
    {
        using var flushCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        flushCts.CancelAfter(FlushInterval);

        while (batch.Count < BatchSize)
        {
            while (batch.Count < BatchSize && queue.Reader.TryRead(out var item))
            {
                batch.Add(item);
            }

            if (batch.Count >= BatchSize)
            {
                return false;
            }

            try
            {
                var hasMore = await queue.Reader.WaitToReadAsync(flushCts.Token);
                if (!hasMore)
                {
                    return true;
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                return false;
            }
        }

        return false;
    }

    private async Task WarmupAsync(CancellationToken ct)
    {
        _lastWarmupAttemptAt = clock.GetUtcNow().UtcDateTime;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var settingsStore = scope.ServiceProvider.GetRequiredService<LoginGuardSettingsStore>();
            var settings = await settingsStore.ReadAsync(ct);
            mmdbManager.ReloadAll(settings);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Login Guard 启动预热设置与 MMDB 失败，将自动重试加载。");
        }
    }

    private async Task PersistBatchAsync(List<CapturedActivity> batch, CancellationToken ct)
    {
        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var rows = new List<LoginEventRow>(batch.Count);

        foreach (var item in batch)
        {
            var geo = geoResolver.Resolve(item.Ip);
            var uaFamily = UserAgentParser.ParseFamily(item.UserAgent);
            proxyHealth.Observe(item.UserId, item.Ip);

            rows.Add(new LoginEventRow
            {
                UserId = item.UserId,
                EventType = Truncate(item.EventType, 16),
                AuthMethod = Truncate(item.AuthMethod, 16),
                Ip = Truncate(item.Ip, 45),
                DeviceId = Truncate(item.DeviceId, 64),
                UaFamily = Truncate(uaFamily, 64),
                CountryCode = geo.CountryCode,
                CountryName = geo.CountryName,
                Province = geo.Province,
                City = geo.City,
                District = geo.District,
                Isp = geo.Isp,
                Asn = geo.Asn,
                AsnOrg = geo.AsnOrg,
                NetworkType = geo.NetworkType,
                RegionKey = geo.RegionKey,
                ProvinceKey = geo.ProvinceKey,
                Latitude = geo.Latitude,
                Longitude = geo.Longitude,
                OccurredAt = item.OccurredAtUtc,
            });
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<LoginGuardDbContext>();
        db.Events.AddRange(rows);
        await db.SaveChangesAsync(ct);

        // 事件成功落库后再登记待评估用户，且限制待评估字典上限。
        foreach (var item in batch)
        {
            if (_pendingEvalUsers.ContainsKey(item.UserId) || _pendingEvalUsers.Count < MaxPendingEvalUsers)
            {
                _pendingEvalUsers[item.UserId] = nowUtc;
            }
        }
    }

    private async Task ProcessDueEvaluationsAsync(CancellationToken ct)
    {
        if (_pendingEvalUsers.Count == 0)
        {
            return;
        }

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var dueUsers = new List<long>();

        foreach (var (userId, _) in _pendingEvalUsers)
        {
            if (!_lastEvaluatedAt.TryGetValue(userId, out var lastEval) || nowUtc - lastEval >= EvalDebounce)
            {
                dueUsers.Add(userId);
                if (dueUsers.Count >= 20)
                {
                    break;
                }
            }
        }

        if (dueUsers.Count == 0)
        {
            return;
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        var evaluator = scope.ServiceProvider.GetRequiredService<RiskEvaluationService>();

        foreach (var userId in dueUsers)
        {
            try
            {
                await evaluator.EvaluateUserAsync(userId, ct);
                _pendingEvalUsers.Remove(userId);
                _lastEvaluatedAt[userId] = nowUtc;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 评估失败时延后重试，保留在待评估集合中不丢尾触发。
                _lastEvaluatedAt[userId] = nowUtc;
                logger.LogWarning(ex, "Login Guard 异步评估用户 {UserId} 风险画像失败，将在防抖窗口后重试。", userId);
            }
        }

        if (_lastEvaluatedAt.Count > 10_000)
        {
            var staleCutoff = nowUtc - EvalDebounce - TimeSpan.FromMinutes(10);
            var staleKeys = _lastEvaluatedAt.Where(p => p.Value < staleCutoff).Select(static p => p.Key).ToList();
            foreach (var k in staleKeys)
            {
                _lastEvaluatedAt.Remove(k);
            }
        }
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];
}
