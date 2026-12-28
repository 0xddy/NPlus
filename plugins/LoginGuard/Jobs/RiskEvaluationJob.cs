using NetPress.Jobs;
using NetPress.Plugins.LoginGuard.Risk;

namespace NetPress.Plugins.LoginGuard.Jobs;

/// <summary>按需重算单用户风险画像的后台任务（仅调用统一的 RiskEvaluationService）。</summary>
internal sealed class RiskEvaluationJob(RiskEvaluationService evaluationService) : IJobHandler<EvaluateUserJobPayload>
{
    public async Task HandleAsync(EvaluateUserJobPayload payload, JobContext context)
    {
        if (payload.UserId <= 0)
        {
            return;
        }

        await evaluationService.EvaluateUserAsync(payload.UserId, context.CancellationToken);
    }
}
