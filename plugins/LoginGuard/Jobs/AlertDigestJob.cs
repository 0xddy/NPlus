using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using NetPress.Jobs;
using NetPress.Mail;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Sites;
using NetPress.Users;

namespace NetPress.Plugins.LoginGuard.Jobs;

/// <summary>定时汇总高风险待审用户并发送管理员摘要邮件（每 6 小时执行一次，带冷却防刷屏）。</summary>
internal sealed class AlertDigestJob(
    LoginGuardDbContext db,
    LoginGuardSettingsStore settingsStore,
    IUserDirectory users,
    IMailer mailer,
    ISiteInfo siteInfo,
    TimeProvider clock,
    ILogger<AlertDigestJob> logger) : IJob
{
    public async Task RunAsync(JobContext context)
    {
        var ct = context.CancellationToken;
        var settings = await settingsStore.ReadAsync(ct);
        if (!settings.Enabled || !settings.AlertEmailEnabled || string.IsNullOrWhiteSpace(settings.AlertEmailRecipients))
        {
            return;
        }

        var recipients = ParseRecipients(settings.AlertEmailRecipients);
        if (recipients.Count == 0)
        {
            return;
        }

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var cooldownCutoff = nowUtc.AddHours(-Math.Clamp(settings.AlertCooldownHours, 1, 72));

        // 分批过滤掉已锁定或已删除账号，凑满 20 名真正待审的高风险用户，避免前排已锁账号遮挡后续告警。
        var activeCandidates = new List<RiskProfileRow>(20);
        var userMap = new Dictionary<long, User>(20);
        var skip = 0;
        const int pageSize = 40;

        while (activeCandidates.Count < 20 && !ct.IsCancellationRequested)
        {
            var batch = await db.Profiles.AsNoTracking()
                .Where(p => p.RiskLevel == LoginGuardIds.RiskLevels.High
                    && !p.IsWhitelisted
                    && (p.AlertedAt == null || p.AlertedAt < cooldownCutoff))
                .OrderByDescending(static p => p.RiskScore)
                .ThenBy(static p => p.UserId)
                .Skip(skip)
                .Take(pageSize)
                .ToListAsync(ct);

            if (batch.Count == 0) break;
            skip += batch.Count;

            var batchUsers = await users.ForIdsAsync([.. batch.Select(static c => c.UserId)], ct);
            foreach (var profile in batch)
            {
                if (batchUsers.TryGetValue(profile.UserId, out var u) && !u.IsLockedOut)
                {
                    activeCandidates.Add(profile);
                    userMap[profile.UserId] = u;
                    if (activeCandidates.Count >= 20) break;
                }
            }

            if (batch.Count < pageSize) break;
        }

        if (activeCandidates.Count == 0)
        {
            return;
        }

        var site = siteInfo.Current;
        var reviewUrl = site.Absolute(LoginGuardIds.AdminPath);
        var body = new StringBuilder();
        body.AppendLine($"站点「{site.Name}」检测到 {activeCandidates.Count} 个高风险异常登录/疑似共享账号待人工核查：");
        body.AppendLine();

        foreach (var profile in activeCandidates)
        {
            var user = userMap[profile.UserId];
            var detailUrl = site.Absolute($"{LoginGuardIds.AdminUsersPath}?userId={profile.UserId}");
            body.AppendLine($"- {user.DisplayName} (@{user.UserName} / ID:{user.Id}) | 风险分 {profile.RiskScore}");
            if (!string.IsNullOrEmpty(profile.SummaryReason))
            {
                body.AppendLine($"  命中摘要：{profile.SummaryReason}");
            }

            body.AppendLine($"  近 7 天活跃：{profile.RecentProvinces} 省/地区，{profile.RecentDevices} 台设备 | 查看证据：{detailUrl}");
        }

        body.AppendLine();
        body.AppendLine($"前往研判队列：{reviewUrl}");
        body.AppendLine("（本插件仅提供风险告警与证据汇总，不会自动禁用任何账号。）");

        var sendResult = await mailer.SendAsync(
            new MailMessage
            {
                To = recipients,
                Subject = $"[{site.Name}] 检测到 {activeCandidates.Count} 个高风险异常登录账号待核查",
                TextBody = body.ToString(),
                Kind = "login-guard-digest",
            },
            ct);

        if (!sendResult.Queued)
        {
            logger.LogWarning("Login Guard 管理员告警邮件未入队：{Reason}", sendResult.Reason);
            return;
        }

        var alertedIds = activeCandidates.Select(static c => c.UserId).ToList();
        await db.Profiles
            .Where(p => alertedIds.Contains(p.UserId))
            .ExecuteUpdateAsync(s => s.SetProperty(static p => p.AlertedAt, nowUtc), ct);
    }

    internal static List<MailAddress> ParseRecipients(string raw)
    {
        var list = new List<MailAddress>();
        foreach (var token in raw.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.Contains('@', StringComparison.Ordinal) && token.Length <= 254)
            {
                list.Add(new MailAddress(token));
            }
        }

        return list;
    }
}
