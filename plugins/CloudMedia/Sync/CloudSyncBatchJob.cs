using Microsoft.Extensions.DependencyInjection;
using NetPress.Jobs;

namespace NetPress.Plugins.CloudMedia.Sync;

/// <summary>统一链式分片后台任务：按 sync_runs.run_type 分派同步与批量桶导入。</summary>
internal sealed class CloudSyncBatchJob : IJobHandler<SyncBatchJobPayload>
{
    public async Task HandleAsync(SyncBatchJobPayload payload, JobContext context)
    {
        ArgumentNullException.ThrowIfNull(payload);
        ArgumentNullException.ThrowIfNull(context);
        var sync = context.Services.GetRequiredService<CloudSyncService>();
        var browser = context.Services.GetRequiredService<CloudBucketBrowser>();
        await sync.ExecuteSliceAsync(payload.RunId, browser, context.CancellationToken).ConfigureAwait(false);
    }
}
