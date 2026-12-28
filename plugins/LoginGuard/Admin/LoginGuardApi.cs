using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetPress.Api;
using NetPress.Audit;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Plugins.LoginGuard.Geo;
using NetPress.Plugins.LoginGuard.Risk;
using NetPress.Plugins.LoginGuard.Settings;
using NetPress.Plugins.LoginGuard.Tracking;
using NetPress.Users;

namespace NetPress.Plugins.LoginGuard.Admin;

/// <summary>
/// Login Guard 后台 REST API：
/// 全部使用原生 RequestDelegate（Task(HttpContext)）与 System.Text.Json 源生成，绕过反射参数绑定以确保动态插件 ALC 可安全卸载。
/// </summary>
internal static class LoginGuardApi
{
    public static void Map(IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/overview", GetOverviewAsync).RequireCapability();
        endpoints.MapGet("/risks", GetRisksAsync).RequireCapability();
        endpoints.MapGet("/users/{userId:long}", GetUserDetailAsync).RequireCapability();
        endpoints.MapGet("/users/{userId:long}/events", GetUserEventsAsync).RequireCapability();
        endpoints.MapPost("/users/{userId:long}/recalculate", RecalculateUserAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapPost("/users/{userId:long}/lock", LockUserAsync).RequireCapability(LoginGuardIds.Manage, LoginGuardIds.UsersEdit);
        endpoints.MapPost("/users/{userId:long}/unlock", UnlockUserAsync).RequireCapability(LoginGuardIds.Manage, LoginGuardIds.UsersEdit);
        endpoints.MapPost("/users/{userId:long}/dismiss", DismissUserAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapPut("/users/{userId:long}/whitelist", SetWhitelistAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapGet("/reviews", GetReviewsAsync).RequireCapability();
        endpoints.MapGet("/mmdb", GetMmdbAsync).RequireCapability();
        endpoints.MapPut("/mmdb/{slot}", UpdateMmdbSlotAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapPost("/mmdb/{slot}/upload", UploadMmdbSlotAsync)
            .RequireCapability(LoginGuardIds.Manage)
            .Add(static ep => ep.Metadata.Add(MmdbUploadLimitMetadata.Instance));
        endpoints.MapPost("/mmdb/{slot}/sync", SyncMmdbSlotAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapPost("/mmdb/sync-all", SyncAllMmdbAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapPost("/mmdb/{slot}/reload", ReloadMmdbSlotAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapPost("/mmdb/lookup", LookupMmdbAsync).RequireCapability();
        endpoints.MapGet("/settings", GetSettingsAsync).RequireCapability(LoginGuardIds.Manage);
        endpoints.MapPut("/settings", SaveSettingsAsync).RequireCapability(LoginGuardIds.Manage);
    }

    private static async Task GetOverviewAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteForbiddenAsync(http);
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var queue = http.RequestServices.GetRequiredService<ActivityIngestionQueue>();
        var proxyHealth = http.RequestServices.GetRequiredService<ProxyHealthDetector>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        var canManage = await HasManageAsync(http);
        var settings = await settingsStore.ReadAsync(ct);
        var since24h = clock.GetUtcNow().UtcDateTime.AddHours(-24);

        var highCount = await db.Profiles.AsNoTracking()
            .CountAsync(p => !p.IsWhitelisted && p.RiskLevel == LoginGuardIds.RiskLevels.High, ct);
        var mediumCount = await db.Profiles.AsNoTracking()
            .CountAsync(p => !p.IsWhitelisted && p.RiskLevel == LoginGuardIds.RiskLevels.Medium, ct);
        var watchCount = await db.Profiles.AsNoTracking()
            .CountAsync(p => !p.IsWhitelisted && p.RiskLevel == LoginGuardIds.RiskLevels.Watch, ct);
        var whitelistedCount = await db.Profiles.AsNoTracking()
            .CountAsync(p => p.IsWhitelisted, ct);
        var events24h = await db.Events.AsNoTracking()
            .CountAsync(e => e.OccurredAt >= since24h, ct);

        var response = new OverviewResponse(
            settings.Enabled,
            settings.Preset,
            highCount,
            mediumCount,
            watchCount,
            whitelistedCount,
            events24h,
            queue.EnqueuedCount,
            queue.DroppedCount,
            queue.PendingCount,
            proxyHealth.GetStatus(),
            mmdb.GetAllStatuses(settings, redactSensitive: !canManage));

        await WriteJsonAsync(http, response, LoginGuardJsonContext.Default.OverviewResponse);
    }

    private static async Task GetRisksAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteForbiddenAsync(http);
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();

        var level = http.Request.Query["level"].ToString().Trim();
        var search = http.Request.Query["search"].ToString().Trim();
        var whitelistedParam = http.Request.Query["whitelisted"].ToString().Trim();
        var sort = http.Request.Query["sort"].ToString().Trim();
        var page = ParseInt(http.Request.Query["page"], 1, 1, 10_000);
        var pageSize = ParseInt(http.Request.Query["pageSize"], 20, 1, 100);

        IQueryable<RiskProfileRow> query = db.Profiles.AsNoTracking();

        if (string.Equals(whitelistedParam, "true", StringComparison.OrdinalIgnoreCase))
        {
            query = query.Where(static p => p.IsWhitelisted);
        }
        else if (string.Equals(whitelistedParam, "all", StringComparison.OrdinalIgnoreCase))
        {
            // 不限白名单。
        }
        else
        {
            query = query.Where(static p => !p.IsWhitelisted);
        }

        query = level switch
        {
            LoginGuardIds.RiskLevels.High => query.Where(static p => p.RiskLevel == LoginGuardIds.RiskLevels.High),
            LoginGuardIds.RiskLevels.Medium => query.Where(static p => p.RiskLevel == LoginGuardIds.RiskLevels.Medium),
            LoginGuardIds.RiskLevels.Watch => query.Where(static p => p.RiskLevel == LoginGuardIds.RiskLevels.Watch),
            "medium-plus" => query.Where(static p => p.RiskScore >= 65),
            "all" => query,
            _ => string.Equals(whitelistedParam, "true", StringComparison.OrdinalIgnoreCase)
                ? query
                : query.Where(static p => p.RiskScore >= 40),
        };

        if (!string.IsNullOrEmpty(search))
        {
            var matchedUsers = await users.QueryAsync(new UserQuery { Search = search, Page = 1, PageSize = 200 }, ct);
            var matchedIds = matchedUsers.Items.Select(static u => u.Id).ToList();
            if (long.TryParse(search, NumberStyles.Integer, CultureInfo.InvariantCulture, out var directId) && directId > 0)
            {
                matchedIds.Add(directId);
            }

            if (matchedIds.Count == 0)
            {
                query = query.Where(p => p.LastIp.Contains(search) || p.LastRegion.Contains(search));
            }
            else
            {
                query = query.Where(p => matchedIds.Contains(p.UserId) || p.LastIp.Contains(search) || p.LastRegion.Contains(search));
            }
        }

        var total = await query.CountAsync(ct);

        query = sort switch
        {
            "active" => query.OrderByDescending(static p => p.LastActiveAt).ThenByDescending(static p => p.RiskScore).ThenBy(static p => p.UserId),
            "devices" => query.OrderByDescending(static p => p.RecentDevices).ThenByDescending(static p => p.RiskScore).ThenBy(static p => p.UserId),
            _ => query.OrderByDescending(static p => p.RiskScore).ThenByDescending(static p => p.LastActiveAt).ThenBy(static p => p.UserId),
        };

        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var userIds = rows.Select(static r => r.UserId).ToList();
        var userMap = userIds.Count == 0
            ? (IReadOnlyDictionary<long, User>)new Dictionary<long, User>()
            : await users.ForIdsAsync(userIds, ct);

        var items = new List<RiskQueueItemDto>(rows.Count);
        foreach (var row in rows)
        {
            userMap.TryGetValue(row.UserId, out var u);
            items.Add(new RiskQueueItemDto(
                row.UserId,
                u?.UserName ?? $"#{row.UserId}",
                u?.DisplayName ?? $"已删除用户 #{row.UserId}",
                u?.Email ?? "",
                u?.Roles ?? [],
                u?.IsLockedOut ?? false,
                u?.LockoutEnd,
                row.RiskScore,
                row.RiskLevel,
                row.SummaryReason,
                row.HomeRegion,
                row.RecentRegions,
                row.RecentProvinces,
                row.RecentDevices,
                row.RecentConcurrentHits,
                row.LastIp,
                row.LastRegion,
                row.LastActiveAt,
                row.IsWhitelisted,
                row.ReviewNote,
                row.ReviewedAt));
        }

        var totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)pageSize);
        await WriteJsonAsync(http, new PagedResponse<RiskQueueItemDto>(items, page, pageSize, total, totalPages), LoginGuardJsonContext.Default.PagedResponseRiskQueueItemDto);
    }

    private static async Task GetUserDetailAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteForbiddenAsync(http);
            return;
        }

        if (!TryGetRouteLong(http, "userId", out var userId))
        {
            await WriteErrorAsync(http, 400, "invalid_user_id", "无效的用户 ID。");
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();
        var capabilities = http.RequestServices.GetRequiredService<ICapabilityChecker>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        var user = await users.GetAsync(userId, ct);
        if (user is null)
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        var profile = await db.Profiles.AsNoTracking()
            .SingleOrDefaultAsync(p => p.UserId == userId, ct);

        var cutoff30 = clock.GetUtcNow().UtcDateTime.AddDays(-30);
        var recentEvents = await db.Events.AsNoTracking()
            .Where(e => e.UserId == userId && e.OccurredAt >= cutoff30)
            .OrderBy(static e => e.OccurredAt)
            .ThenBy(static e => e.Id)
            .ToListAsync(ct);

        var evidence = ParseEvidence(profile?.EvidenceJson);
        var devices = RiskEvaluationService.BuildDeviceMatrix(recentEvents);
        var regions = RiskEvaluationService.BuildRegionBreakdown(recentEvents);

        var (canLock, canUnlock, lockReason) = await CheckLockEligibilityAsync(http, user, capabilities, ct);

        var response = new UserEvidenceDetailResponse(
            user.Id,
            user.UserName,
            user.DisplayName,
            user.Email,
            user.Roles,
            user.IsLockedOut,
            user.LockoutEnd,
            canLock,
            canUnlock,
            lockReason,
            profile?.RiskScore ?? 0,
            profile?.RiskLevel ?? LoginGuardIds.RiskLevels.Normal,
            profile?.SummaryReason ?? "",
            profile?.HomeRegion ?? "",
            profile?.RecentRegions ?? 0,
            profile?.RecentProvinces ?? 0,
            profile?.RecentDevices ?? 0,
            profile?.RecentConcurrentHits ?? 0,
            profile?.LastIp ?? user.LastLoginIp ?? "",
            profile?.LastRegion ?? "",
            profile?.LastActiveAt ?? user.LastLoginAt?.UtcDateTime,
            profile?.RiskResetAt,
            profile?.IsWhitelisted ?? false,
            profile?.ReviewNote ?? "",
            profile?.ReviewedAt,
            evidence,
            devices,
            regions);

        await WriteJsonAsync(http, response, LoginGuardJsonContext.Default.UserEvidenceDetailResponse);
    }

    private static async Task GetUserEventsAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteForbiddenAsync(http);
            return;
        }

        if (!TryGetRouteLong(http, "userId", out var userId))
        {
            await WriteErrorAsync(http, 400, "invalid_user_id", "无效的用户 ID。");
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var type = http.Request.Query["type"].ToString().Trim();
        var hideHosting = string.Equals(http.Request.Query["hideHosting"], "true", StringComparison.OrdinalIgnoreCase);
        var jumpOnly = string.Equals(http.Request.Query["jumpOnly"], "true", StringComparison.OrdinalIgnoreCase);
        var page = ParseInt(http.Request.Query["page"], 1, 1, 10_000);
        var pageSize = ParseInt(http.Request.Query["pageSize"], 30, 1, 100);

        IQueryable<LoginEventRow> query = db.Events.AsNoTracking().Where(e => e.UserId == userId);
        if (type is LoginGuardIds.EventTypes.Login or LoginGuardIds.EventTypes.Sample)
        {
            query = query.Where(e => e.EventType == type);
        }

        if (hideHosting)
        {
            query = query.Where(static e => e.NetworkType != LoginGuardIds.NetworkTypes.Hosting);
        }

        // 若启用 jumpOnly，在最近 500 条内计算相邻跨省跳变；常规分页直接数据库分页并多取 1 条计算页尾跳变差。
        if (jumpOnly)
        {
            var recent = await query
                .OrderByDescending(static e => e.OccurredAt)
                .ThenByDescending(static e => e.Id)
                .Take(500)
                .ToListAsync(ct);

            var enriched = EnrichTimeline(recent).Where(static x => x.IsCrossProvinceJump).ToList();
            var total = enriched.Count;
            var paged = enriched.Skip((page - 1) * pageSize).Take(pageSize).ToList();
            var totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)pageSize);
            await WriteJsonAsync(http, new PagedResponse<EventTimelineItemDto>(paged, page, pageSize, total, totalPages), LoginGuardJsonContext.Default.PagedResponseEventTimelineItemDto);
            return;
        }

        var totalRows = await query.CountAsync(ct);
        var slice = await query
            .OrderByDescending(static e => e.OccurredAt)
            .ThenByDescending(static e => e.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize + 1)
            .ToListAsync(ct);

        var items = EnrichTimeline(slice).Take(pageSize).ToList();
        var pages = totalRows == 0 ? 0 : (int)Math.Ceiling(totalRows / (double)pageSize);
        await WriteJsonAsync(http, new PagedResponse<EventTimelineItemDto>(items, page, pageSize, totalRows, pages), LoginGuardJsonContext.Default.PagedResponseEventTimelineItemDto);
    }

    private static async Task RecalculateUserAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "userId", out var userId))
        {
            await WriteErrorAsync(http, 400, "invalid_user_id", "无效的用户 ID。");
            return;
        }

        var ct = http.RequestAborted;
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();
        var evaluator = http.RequestServices.GetRequiredService<RiskEvaluationService>();

        if (await users.GetAsync(userId, ct) is null)
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        var profile = await evaluator.EvaluateUserAsync(userId, ct);
        await WriteJsonAsync(
            http,
            new ActionResultResponse(
                Ok: true,
                Message: "已按最新策略重新计算风险画像。",
                RiskScore: profile?.RiskScore ?? 0,
                RiskLevel: profile?.RiskLevel ?? LoginGuardIds.RiskLevels.Normal),
            LoginGuardJsonContext.Default.ActionResultResponse);
    }

    private static async Task LockUserAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "userId", out var userId))
        {
            await WriteErrorAsync(http, 400, "invalid_user_id", "无效的用户 ID。");
            return;
        }

        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.LockUserRequest, allowEmpty: false);
        if (!okJson || body is null)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "请求体不是合法的 JSON。");
            return;
        }

        var ct = http.RequestAborted;
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();
        var capabilities = http.RequestServices.GetRequiredService<ICapabilityChecker>();
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        var target = await users.GetAsync(userId, ct);
        if (target is null)
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        var (canLock, _, reason) = await CheckLockEligibilityAsync(http, target, capabilities, ct);
        if (!canLock)
        {
            await WriteErrorAsync(http, 403, "lock_forbidden", reason ?? "无权锁定该用户。");
            return;
        }

        var isPermanent = body.Permanent == true;
        DateTimeOffset? until;
        if (isPermanent)
        {
            until = null;
        }
        else
        {
            if (body.DurationHours is null)
            {
                await WriteErrorAsync(http, 400, "missing_duration", "请明确指定锁定时长（小时）或选择永久锁定。");
                return;
            }

            var hours = body.DurationHours.Value;
            if (hours is < 1 or > 24 * 3650)
            {
                await WriteErrorAsync(http, 400, "invalid_duration", "锁定时长必须在 1 小时到 10 年之间。");
                return;
            }

            until = clock.GetUtcNow().AddHours(hours);
        }

        var note = Truncate((body.Note ?? "").Trim(), 500);
        if (!await users.LockAsync(userId, until, ct))
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        // 账号锁定已提交，使用独立短时限令牌完成处置记录与站点审计，避免客户端中途断连导致审计缺失。
        using var postCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var postCt = postCts.Token;

        var refreshed = await users.GetAsync(userId, postCt);
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        var profile = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, postCt);
        AddReviewRow(
            http,
            db,
            userId,
            LoginGuardIds.ReviewActions.Lock,
            profile?.RiskScore ?? 0,
            profile?.SummaryReason ?? "",
            refreshed?.LockoutEnd?.UtcDateTime,
            isPermanent,
            note,
            nowUtc);
        await db.SaveChangesAsync(postCt);

        await AppendAuditLogAsync(
            http,
            userId,
            target.UserName,
            LoginGuardIds.ReviewActions.Lock,
            refreshed?.LockoutEnd?.UtcDateTime,
            isPermanent,
            note,
            postCt);

        await WriteJsonAsync(
            http,
            new ActionResultResponse(
                Ok: true,
                Message: isPermanent ? "已永久锁定该用户（锁定期间后续认证将被拒绝）。" : "已锁定该用户（锁定期间后续认证将被拒绝）。",
                IsLockedOut: refreshed?.IsLockedOut ?? true,
                LockoutEnd: refreshed?.LockoutEnd),
            LoginGuardJsonContext.Default.ActionResultResponse);
    }

    private static async Task UnlockUserAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "userId", out var userId))
        {
            await WriteErrorAsync(http, 400, "invalid_user_id", "无效的用户 ID。");
            return;
        }

        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.UnlockUserRequest, allowEmpty: true);
        if (!okJson)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "请求体不是合法的 JSON。");
            return;
        }

        body ??= new UnlockUserRequest();
        var ct = http.RequestAborted;
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        var target = await users.GetAsync(userId, ct);
        if (target is null)
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        var note = Truncate((body.Note ?? "").Trim(), 500);
        if (!await users.UnlockAsync(userId, ct))
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        using var postCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var postCt = postCts.Token;
        var nowUtc = clock.GetUtcNow().UtcDateTime;

        var profile = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, postCt);
        await using (var tx = await db.Database.BeginTransactionAsync(postCt))
        {
            if (body.ResetRisk)
            {
                await ApplyDismissAsync(db, userId, http.User.GetUserId(), note, nowUtc, postCt);
            }

            AddReviewRow(
                http,
                db,
                userId,
                LoginGuardIds.ReviewActions.Unlock,
                profile?.RiskScore ?? 0,
                profile?.SummaryReason ?? "",
                null,
                false,
                note,
                nowUtc);
            await db.SaveChangesAsync(postCt);
            await tx.CommitAsync(postCt);
        }

        await AppendAuditLogAsync(
            http,
            userId,
            target.UserName,
            LoginGuardIds.ReviewActions.Unlock,
            null,
            false,
            note,
            postCt);

        await WriteJsonAsync(
            http,
            new ActionResultResponse(
                Ok: true,
                Message: body.ResetRisk ? "已解锁该用户并重置风险核查水位线。" : "已解锁该用户。",
                IsLockedOut: false,
                LockoutEnd: null,
                RiskScore: body.ResetRisk ? 0 : profile?.RiskScore,
                RiskLevel: body.ResetRisk ? LoginGuardIds.RiskLevels.Normal : profile?.RiskLevel),
            LoginGuardJsonContext.Default.ActionResultResponse);
    }

    private static async Task DismissUserAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "userId", out var userId))
        {
            await WriteErrorAsync(http, 400, "invalid_user_id", "无效的用户 ID。");
            return;
        }

        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.DismissUserRequest, allowEmpty: true);
        if (!okJson)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "请求体不是合法的 JSON。");
            return;
        }

        body ??= new DismissUserRequest();
        var ct = http.RequestAborted;
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        var target = await users.GetAsync(userId, ct);
        if (target is null)
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var note = Truncate((body.Note ?? "").Trim(), 500);
        var profile = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, ct);

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await ApplyDismissAsync(db, userId, http.User.GetUserId(), note, nowUtc, ct);
            AddReviewRow(
                http,
                db,
                userId,
                LoginGuardIds.ReviewActions.Dismiss,
                profile?.RiskScore ?? 0,
                profile?.SummaryReason ?? "",
                null,
                false,
                note,
                nowUtc);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        using var auditCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await AppendAuditLogAsync(
            http,
            userId,
            target.UserName,
            LoginGuardIds.ReviewActions.Dismiss,
            null,
            false,
            note,
            auditCts.Token);

        await WriteJsonAsync(
            http,
            new ActionResultResponse(
                Ok: true,
                Message: "已标记为已核查正常，后续仅统计此刻之后的新活动。",
                RiskScore: 0,
                RiskLevel: LoginGuardIds.RiskLevels.Normal),
            LoginGuardJsonContext.Default.ActionResultResponse);
    }

    private static async Task SetWhitelistAsync(HttpContext http)
    {
        NoStore(http);
        if (!TryGetRouteLong(http, "userId", out var userId))
        {
            await WriteErrorAsync(http, 400, "invalid_user_id", "无效的用户 ID。");
            return;
        }

        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.WhitelistUserRequest, allowEmpty: false);
        if (!okJson || body?.Whitelisted is null)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "请提供有效的 whitelisted 布尔字段。");
            return;
        }

        var whitelisted = body.Whitelisted.Value;
        var ct = http.RequestAborted;
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var clock = http.RequestServices.GetRequiredService<TimeProvider>();

        var target = await users.GetAsync(userId, ct);
        if (target is null)
        {
            await WriteErrorAsync(http, 404, "user_not_found", $"未找到用户 {userId}。");
            return;
        }

        var nowUtc = clock.GetUtcNow().UtcDateTime;
        var note = Truncate((body.Note ?? "").Trim(), 500);
        var operatorId = http.User.GetUserId();

        var action = whitelisted ? LoginGuardIds.ReviewActions.WhitelistAdd : LoginGuardIds.ReviewActions.WhitelistRemove;
        var existing = await db.Profiles.AsNoTracking().SingleOrDefaultAsync(p => p.UserId == userId, ct);

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (existing is null)
            {
                db.Profiles.Add(new RiskProfileRow
                {
                    UserId = userId,
                    Version = 1,
                    IsWhitelisted = whitelisted,
                    ReviewNote = note,
                    ReviewedBy = operatorId,
                    ReviewedAt = nowUtc,
                    UpdatedAt = nowUtc,
                });
            }
            else
            {
                await db.Profiles
                    .Where(p => p.UserId == userId)
                    .ExecuteUpdateAsync(
                        s => s
                            .SetProperty(static p => p.Version, static p => p.Version + 1)
                            .SetProperty(static p => p.IsWhitelisted, whitelisted)
                            .SetProperty(static p => p.ReviewNote, note)
                            .SetProperty(static p => p.ReviewedBy, operatorId)
                            .SetProperty(static p => p.ReviewedAt, nowUtc)
                            .SetProperty(static p => p.UpdatedAt, nowUtc),
                        ct);
            }

            AddReviewRow(
                http,
                db,
                userId,
                action,
                existing?.RiskScore ?? 0,
                existing?.SummaryReason ?? "",
                null,
                false,
                note,
                nowUtc);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        using var auditCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await AppendAuditLogAsync(
            http,
            userId,
            target.UserName,
            action,
            null,
            false,
            note,
            auditCts.Token);

        await WriteJsonAsync(
            http,
            new ActionResultResponse(
                Ok: true,
                Message: whitelisted ? "已加入白名单（仍保留轨迹，不进入告警队列）。" : "已移出白名单。",
                IsWhitelisted: whitelisted),
            LoginGuardJsonContext.Default.ActionResultResponse);
    }

    private static async Task GetReviewsAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteForbiddenAsync(http);
            return;
        }

        var ct = http.RequestAborted;
        var db = http.RequestServices.GetRequiredService<LoginGuardDbContext>();
        var users = http.RequestServices.GetRequiredService<IUserDirectory>();

        var page = ParseInt(http.Request.Query["page"], 1, 1, 10_000);
        var pageSize = ParseInt(http.Request.Query["pageSize"], 20, 1, 100);
        var userIdFilter = ParseOptionalLong(http.Request.Query["userId"]);

        IQueryable<ReviewLogRow> query = db.Reviews.AsNoTracking();
        if (userIdFilter is > 0)
        {
            query = query.Where(r => r.UserId == userIdFilter.Value);
        }

        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(static r => r.CreatedAt)
            .ThenByDescending(static r => r.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        var ids = rows.Select(static r => r.UserId).Distinct().ToList();
        var userMap = ids.Count == 0
            ? (IReadOnlyDictionary<long, User>)new Dictionary<long, User>()
            : await users.ForIdsAsync(ids, ct);

        var items = rows.Select(r =>
        {
            userMap.TryGetValue(r.UserId, out var u);
            return new ReviewLogDto(
                r.Id,
                r.UserId,
                u?.UserName ?? $"#{r.UserId}",
                u?.DisplayName ?? $"已删除用户 #{r.UserId}",
                r.Action,
                r.ScoreSnapshot,
                r.ReasonSnapshot,
                r.LockUntil,
                r.IsPermanent,
                r.Note,
                r.OperatorId,
                r.OperatorName,
                r.CreatedAt);
        }).ToList();

        var totalPages = total == 0 ? 0 : (int)Math.Ceiling(total / (double)pageSize);
        await WriteJsonAsync(http, new PagedResponse<ReviewLogDto>(items, page, pageSize, total, totalPages), LoginGuardJsonContext.Default.PagedResponseReviewLogDto);
    }

    private static async Task GetMmdbAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteForbiddenAsync(http);
            return;
        }

        var ct = http.RequestAborted;
        var canManage = await HasManageAsync(http);
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();
        var settings = await settingsStore.ReadAsync(ct);

        await WriteJsonAsync(
            http,
            new MmdbOverviewResponse(
                canManage ? settings.ManagedStorageDirectory : "",
                settings.MmdbAccessMode,
                mmdb.GetAllStatuses(settings, redactSensitive: !canManage)),
            LoginGuardJsonContext.Default.MmdbOverviewResponse);
    }

    private static async Task UpdateMmdbSlotAsync(HttpContext http)
    {
        NoStore(http);
        var slot = http.Request.RouteValues["slot"]?.ToString() ?? "";
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            await WriteErrorAsync(http, 400, "invalid_slot", $"未知的 IP 数据库槽位：{slot}");
            return;
        }

        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.UpdateMmdbSlotRequest, allowEmpty: false);
        if (!okJson || body is null)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "请求体格式无效。");
            return;
        }

        var ct = http.RequestAborted;
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();

        try
        {
            var status = await mmdb.UpdateSlotAsync(
                slot,
                body.Enabled,
                body.Mode ?? "",
                body.Format ?? "",
                body.ExternalPath ?? "",
                body.RemoteUrl ?? "",
                body.AutoUpdate,
                body.UpdateIntervalDays,
                settingsStore,
                ct);
            await WriteJsonAsync(http, status, LoginGuardJsonContext.Default.MmdbSlotStatus);
        }
        catch (Exception ex) when (ex is InvalidDataException or FileNotFoundException or IOException)
        {
            await WriteErrorAsync(http, 400, "validation_error", ex.Message);
        }
    }

    private static async Task UploadMmdbSlotAsync(HttpContext http)
    {
        NoStore(http);
        var slot = http.Request.RouteValues["slot"]?.ToString() ?? "";
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            await WriteErrorAsync(http, 400, "invalid_slot", $"未知的 IP 数据库槽位：{slot}");
            return;
        }

        if (!http.Request.HasFormContentType)
        {
            await WriteErrorAsync(http, 400, "invalid_content_type", "请使用 multipart/form-data 上传 .mmdb 文件。");
            return;
        }

        var ct = http.RequestAborted;
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();

        try
        {
            var form = await http.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
            if (file is null || file.Length == 0)
            {
                await WriteErrorAsync(http, 400, "empty_file", "请选择有效的 .mmdb 文件。");
                return;
            }

            if (file.Length > LoginGuardIds.MaxMmdbUploadBytes)
            {
                await WriteErrorAsync(http, 413, "file_too_large", "文件超过 200 MB 上传上限。");
                return;
            }

            await using var stream = file.OpenReadStream();
            var status = await mmdb.UploadManagedWithStoreAsync(
                slot,
                form["format"].ToString(),
                stream,
                settingsStore,
                ct);

            await WriteJsonAsync(http, status, LoginGuardJsonContext.Default.MmdbSlotStatus);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException)
        {
            await WriteErrorAsync(http, 400, "upload_failed", $"MMDB 校验或加载失败：{ex.Message}");
        }
    }

    private static async Task SyncMmdbSlotAsync(HttpContext http)
    {
        NoStore(http);
        var slot = http.Request.RouteValues["slot"]?.ToString() ?? "";
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            await WriteErrorAsync(http, 400, "invalid_slot", $"未知的 IP 数据库槽位：{slot}");
            return;
        }

        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.SyncMmdbSlotRequest, allowEmpty: true);
        if (!okJson)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "请求体不是合法的 JSON。");
            return;
        }

        body ??= new SyncMmdbSlotRequest();
        var ct = http.RequestAborted;
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();

        try
        {
            var result = await mmdb.SyncRemoteSlotAsync(
                slot,
                settingsStore,
                force: body.Force,
                overrideUrl: body.RemoteUrl,
                overrideFormat: body.Format,
                overrideAutoUpdate: body.AutoUpdate,
                overrideIntervalDays: body.UpdateIntervalDays,
                cancellationToken: ct);

            await WriteJsonAsync(
                http,
                new SyncMmdbSlotResponse(result.Status, result.Changed, result.Message),
                LoginGuardJsonContext.Default.SyncMmdbSlotResponse);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException)
        {
            await WriteErrorAsync(http, 400, "sync_failed", ex.Message);
        }
    }

    private static async Task SyncAllMmdbAsync(HttpContext http)
    {
        NoStore(http);
        var ct = http.RequestAborted;
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();

        var settings = await settingsStore.ReadAsync(ct);
        var updated = 0;
        var unchanged = 0;
        var failed = 0;
        var errors = new List<string>();

        foreach (var slot in new[]
        {
            LoginGuardIds.MmdbSlots.GlobalCity,
            LoginGuardIds.MmdbSlots.CnPrecision,
            LoginGuardIds.MmdbSlots.Asn,
        })
        {
            var cfg = settings.SlotOf(slot);
            if (!cfg.Enabled || cfg.Mode != LoginGuardIds.MmdbModes.Remote || string.IsNullOrWhiteSpace(cfg.RemoteUrl))
            {
                continue;
            }

            try
            {
                var res = await mmdb.SyncRemoteSlotAsync(slot, settingsStore, force: false, cancellationToken: ct);
                if (res.Changed) updated++;
                else unchanged++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                errors.Add($"{slot}: {ex.Message}");
            }
        }

        var refreshed = await settingsStore.ReadAsync(ct);
        var overview = new MmdbOverviewResponse(refreshed.ManagedStorageDirectory, refreshed.MmdbAccessMode, mmdb.GetAllStatuses(refreshed));
        var msg = (updated + unchanged + failed) == 0
            ? "当前没有启用远程模式的 IP 数据库槽位。"
            : $"同步完成：已更新 {updated} 个，已是最新 {unchanged} 个{(failed > 0 ? $"，失败 {failed} 个（{string.Join("；", errors)}）" : "")}。";

        await WriteJsonAsync(
            http,
            new SyncAllMmdbResponse(overview, updated, unchanged, failed, msg),
            LoginGuardJsonContext.Default.SyncAllMmdbResponse);
    }

    private static async Task ReloadMmdbSlotAsync(HttpContext http)
    {
        NoStore(http);
        var slot = http.Request.RouteValues["slot"]?.ToString() ?? "";
        if (!LoginGuardIds.MmdbSlots.IsKnown(slot))
        {
            await WriteErrorAsync(http, 400, "invalid_slot", $"未知的 IP 数据库槽位：{slot}");
            return;
        }

        var ct = http.RequestAborted;
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();

        try
        {
            var status = await mmdb.ReloadSlotLockedAsync(slot, settingsStore, ct);
            await WriteJsonAsync(http, status, LoginGuardJsonContext.Default.MmdbSlotStatus);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(http, 400, "reload_failed", $"重新加载失败：{ex.Message}");
        }
    }

    private static async Task LookupMmdbAsync(HttpContext http)
    {
        NoStore(http);
        if (!await CanViewAsync(http))
        {
            await WriteForbiddenAsync(http);
            return;
        }

        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.MmdbLookupRequest, allowEmpty: true);
        if (!okJson)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "请求体不是合法的 JSON。");
            return;
        }

        body ??= new MmdbLookupRequest();
        var resolver = http.RequestServices.GetRequiredService<IpGeoResolver>();
        var proxyHealth = http.RequestServices.GetRequiredService<ProxyHealthDetector>();

        var ipText = string.IsNullOrWhiteSpace(body.Ip)
            ? (ActivityCollector.NormalizeIp(http.Connection.RemoteIpAddress) ?? "")
            : body.Ip.Trim();

        if (string.IsNullOrEmpty(ipText))
        {
            await WriteErrorAsync(http, 400, "missing_ip", "请输入要查询的 IPv4 或 IPv6 地址。");
            return;
        }

        try
        {
            var diagnostics = resolver.Diagnose(ipText);
            await WriteJsonAsync(
                http,
                new MmdbLookupResponse(diagnostics, proxyHealth.GetStatus()),
                LoginGuardJsonContext.Default.MmdbLookupResponse);
        }
        catch (InvalidDataException ex)
        {
            await WriteErrorAsync(http, 400, "invalid_ip", ex.Message);
        }
    }

    private static async Task GetSettingsAsync(HttpContext http)
    {
        NoStore(http);
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var settings = await settingsStore.ReadAsync(http.RequestAborted);
        await WriteJsonAsync(http, settings, LoginGuardJsonContext.Default.LoginGuardSettings);
    }

    private static async Task SaveSettingsAsync(HttpContext http)
    {
        NoStore(http);
        var (okJson, body) = await TryReadJsonAsync(http, LoginGuardJsonContext.Default.SavePolicySettingsRequest, allowEmpty: false);
        if (!okJson || body is null)
        {
            await WriteErrorAsync(http, 400, "invalid_body", "设置格式无效。");
            return;
        }

        var ct = http.RequestAborted;
        var settingsStore = http.RequestServices.GetRequiredService<LoginGuardSettingsStore>();
        var mmdb = http.RequestServices.GetRequiredService<MmdbFileManager>();

        try
        {
            var trimmedDir = (body.ManagedStorageDirectory ?? "").Trim();
            if (string.IsNullOrEmpty(trimmedDir))
            {
                throw new InvalidDataException("请填写有效的托管存储目录绝对路径。");
            }

            if (!Path.IsPathFullyQualified(trimmedDir))
            {
                throw new InvalidDataException("托管存储目录必须是绝对路径。");
            }

            string normalizedDir;
            try
            {
                normalizedDir = Path.GetFullPath(trimmedDir);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException($"托管存储目录路径无效：{ex.Message}", ex);
            }

            var reloadNeeded = false;
            var saved = await settingsStore.UpdateAsync(
                existing =>
                {
                    var dirChanged = !string.Equals(existing.ManagedStorageDirectory, normalizedDir, StringComparison.Ordinal);
                    if (dirChanged)
                    {
                        foreach (var slotCfg in new[] { existing.GlobalCity, existing.CnPrecision, existing.Asn })
                        {
                            if (slotCfg.Mode != LoginGuardIds.MmdbModes.Path
                                && !string.IsNullOrWhiteSpace(slotCfg.ManagedFileName))
                            {
                                var targetFile = Path.Combine(normalizedDir, Path.GetFileName(slotCfg.ManagedFileName));
                                if (!File.Exists(targetFile))
                                {
                                    throw new InvalidDataException(
                                        $"目标托管目录缺少现有数据库文件 {slotCfg.ManagedFileName}，请先将原目录中的 .mmdb 文件复制到新目录后再修改存储目录。");
                                }
                            }
                        }
                    }

                    reloadNeeded = dirChanged
                        || !string.Equals(existing.MmdbAccessMode, body.MmdbAccessMode ?? "", StringComparison.Ordinal);

                    // 仅合并策略、存储与通知字段，在设置锁内完整保留三个 MMDB 槽位状态（防止覆盖并发同步/上传产物）。
                    existing.Enabled = body.Enabled;
                    existing.Preset = body.Preset ?? "";
                    existing.SampleIntervalMinutes = body.SampleIntervalMinutes;
                    existing.RetentionDays = body.RetentionDays;
                    existing.ConcurrentWindowMinutes = body.ConcurrentWindowMinutes;
                    existing.DeviceThresholdWatch = body.DeviceThresholdWatch;
                    existing.DeviceThresholdMedium = body.DeviceThresholdMedium;
                    existing.DeviceThresholdHigh = body.DeviceThresholdHigh;
                    existing.ProxyJumpWeight = body.ProxyJumpWeight;
                    existing.ExcludeTokenTraffic = body.ExcludeTokenTraffic;
                    existing.CustomHostingAsns = body.CustomHostingAsns is null ? [] : [.. body.CustomHostingAsns];
                    existing.ManagedStorageDirectory = normalizedDir;
                    existing.MmdbAccessMode = body.MmdbAccessMode ?? "";
                    existing.AlertEmailEnabled = body.AlertEmailEnabled;
                    existing.AlertEmailRecipients = body.AlertEmailRecipients ?? "";
                    existing.AlertCooldownHours = body.AlertCooldownHours;
                    return existing;
                },
                ct);

            if (reloadNeeded)
            {
                await mmdb.ReloadAllLockedAsync(settingsStore, ct);
            }

            await WriteJsonAsync(http, saved, LoginGuardJsonContext.Default.LoginGuardSettings);
        }
        catch (InvalidDataException ex)
        {
            await WriteErrorAsync(http, 400, "validation_error", ex.Message);
        }
    }

    private static async Task ApplyDismissAsync(
        LoginGuardDbContext db,
        long userId,
        long? operatorId,
        string note,
        DateTime nowUtc,
        CancellationToken ct)
    {
        var emptyEvidence = JsonSerializer.Serialize(
            new RiskEvidenceDocument
            {
                EvaluatedAt = nowUtc,
                WindowStart = nowUtc,
                WindowEnd = nowUtc,
                TotalScore = 0,
            },
            LoginGuardJsonContext.Relaxed.RiskEvidenceDocument);

        var exists = await db.Profiles.AsNoTracking().AnyAsync(p => p.UserId == userId, ct);
        if (!exists)
        {
            db.Profiles.Add(new RiskProfileRow
            {
                UserId = userId,
                Version = 1,
                RiskScore = 0,
                RiskLevel = LoginGuardIds.RiskLevels.Normal,
                SummaryReason = "",
                EvidenceJson = emptyEvidence,
                RiskResetAt = nowUtc,
                ReviewNote = note,
                ReviewedBy = operatorId,
                ReviewedAt = nowUtc,
                UpdatedAt = nowUtc,
            });
            await db.SaveChangesAsync(ct);
            return;
        }

        await db.Profiles
            .Where(p => p.UserId == userId)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(static p => p.Version, static p => p.Version + 1)
                    .SetProperty(static p => p.RiskScore, 0)
                    .SetProperty(static p => p.RiskLevel, LoginGuardIds.RiskLevels.Normal)
                    .SetProperty(static p => p.SummaryReason, "")
                    .SetProperty(static p => p.EvidenceJson, emptyEvidence)
                    .SetProperty(static p => p.RecentConcurrentHits, 0)
                    .SetProperty(static p => p.RiskResetAt, nowUtc)
                    .SetProperty(static p => p.ReviewNote, note)
                    .SetProperty(static p => p.ReviewedBy, operatorId)
                    .SetProperty(static p => p.ReviewedAt, nowUtc)
                    .SetProperty(static p => p.UpdatedAt, nowUtc),
                ct);
    }

    private static void AddReviewRow(
        HttpContext http,
        LoginGuardDbContext db,
        long targetUserId,
        string action,
        int scoreSnapshot,
        string reasonSnapshot,
        DateTime? lockUntilUtc,
        bool isPermanent,
        string note,
        DateTime nowUtc)
    {
        var operatorId = http.User.GetUserId() ?? 0;
        var operatorName = http.User.FindFirst(NetPressClaims.UserName)?.Value ?? "system";

        db.Reviews.Add(new ReviewLogRow
        {
            UserId = targetUserId,
            Action = action,
            ScoreSnapshot = scoreSnapshot,
            ReasonSnapshot = Truncate(reasonSnapshot, 260),
            LockUntil = lockUntilUtc,
            IsPermanent = isPermanent,
            Note = Truncate(note, 500),
            OperatorId = operatorId,
            OperatorName = Truncate(operatorName, 128),
            CreatedAt = nowUtc,
        });
    }

    private static async Task AppendAuditLogAsync(
        HttpContext http,
        long targetUserId,
        string targetUserName,
        string action,
        DateTime? lockUntilUtc,
        bool isPermanent,
        string note,
        CancellationToken ct)
    {
        var audit = http.RequestServices.GetService<IAuditLog>();
        if (audit is null) return;

        var operatorId = http.User.GetUserId() ?? 0;
        var operatorName = http.User.FindFirst(NetPressClaims.UserName)?.Value ?? "system";

        try
        {
            var summary = action switch
            {
                LoginGuardIds.ReviewActions.Lock => isPermanent
                    ? $"通过 Login Guard 永久锁定用户 {targetUserName}"
                    : $"通过 Login Guard 锁定用户 {targetUserName} 至 {lockUntilUtc:yyyy-MM-dd HH:mm} UTC",
                LoginGuardIds.ReviewActions.Unlock => $"通过 Login Guard 解锁用户 {targetUserName}",
                LoginGuardIds.ReviewActions.Dismiss => $"通过 Login Guard 将用户 {targetUserName} 标记为已核查正常",
                LoginGuardIds.ReviewActions.WhitelistAdd => $"通过 Login Guard 将用户 {targetUserName} 加入白名单",
                LoginGuardIds.ReviewActions.WhitelistRemove => $"通过 Login Guard 将用户 {targetUserName} 移出白名单",
                _ => $"Login Guard 人工处置用户 {targetUserName}",
            };

            if (!string.IsNullOrEmpty(note))
            {
                summary += $"（备注：{note}）";
            }

            await audit.AppendAsync(
                new AuditEntryDraft
                {
                    Action = "login-guard." + action,
                    ObjectType = AuditObjectTypes.User,
                    ObjectId = targetUserId.ToString(CultureInfo.InvariantCulture),
                    ObjectTitle = targetUserName,
                    Summary = summary,
                    UserId = operatorId > 0 ? operatorId : null,
                    UserName = operatorName,
                    Ip = ActivityCollector.NormalizeIp(http.Connection.RemoteIpAddress),
                },
                ct);
        }
        catch (Exception ex)
        {
            var logger = http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("NetPress.Plugins.LoginGuard.Admin");
            logger?.LogWarning(ex, "写入 Login Guard 站点审计日志失败，不影响处置记录。");
        }
    }

    private static async Task<(bool CanLock, bool CanUnlock, string? Reason)> CheckLockEligibilityAsync(
        HttpContext http,
        User target,
        ICapabilityChecker capabilities,
        CancellationToken ct)
    {
        var hasManage = await capabilities.HasAsync(http.User, LoginGuardIds.Manage, ct);
        var hasUsersEdit = await capabilities.HasAsync(http.User, LoginGuardIds.UsersEdit, ct);
        var canUnlock = hasManage && hasUsersEdit;
        if (!canUnlock)
        {
            return (false, false, "需要同时具备「登录监测管理」与「编辑用户」权限才能锁定或解锁账号。");
        }

        var actorId = http.User.GetUserId();
        if (actorId is { } id && id == target.Id)
        {
            return (false, true, "不能锁定当前登录的管理员账号自身。");
        }

        if (target.IsInRole(CoreRoles.Administrator))
        {
            return (false, true, "为防止站点失控，禁止在登录监测页锁定管理员角色账号。");
        }

        return (true, true, null);
    }

    private static List<EventTimelineItemDto> EnrichTimeline(List<LoginEventRow> descendingRows)
    {
        var list = new List<EventTimelineItemDto>(descendingRows.Count);
        for (var i = 0; i < descendingRows.Count; i++)
        {
            var curr = descendingRows[i];
            var prev = i + 1 < descendingRows.Count ? descendingRows[i + 1] : null;
            int? gapMinutes = null;
            int? distanceKm = null;
            var isCrossProvince = false;

            if (prev is not null)
            {
                gapMinutes = Math.Max(0, (int)Math.Round((curr.OccurredAt - prev.OccurredAt).TotalMinutes));
                if (!string.IsNullOrEmpty(curr.ProvinceKey)
                    && !string.IsNullOrEmpty(prev.ProvinceKey)
                    && !string.Equals(curr.ProvinceKey, prev.ProvinceKey, StringComparison.Ordinal))
                {
                    isCrossProvince = true;
                    if (GeoDistance.Kilometers(prev.Latitude, prev.Longitude, curr.Latitude, curr.Longitude) is { } km)
                    {
                        distanceKm = (int)Math.Round(km);
                    }
                }
            }

            list.Add(new EventTimelineItemDto(
                curr.Id,
                curr.EventType,
                curr.AuthMethod,
                curr.Ip,
                curr.DeviceId,
                curr.UaFamily,
                curr.CountryCode,
                RiskScoringEngine.FormatEventRegion(curr),
                curr.District,
                curr.Isp,
                curr.Asn,
                curr.AsnOrg,
                curr.NetworkType,
                curr.OccurredAt,
                gapMinutes,
                distanceKm,
                isCrossProvince));
        }

        return list;
    }

    private static RiskEvidenceDocument ParseEvidence(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new RiskEvidenceDocument();
        }

        try
        {
            return JsonSerializer.Deserialize(json, LoginGuardJsonContext.Default.RiskEvidenceDocument)
                ?? new RiskEvidenceDocument();
        }
        catch
        {
            return new RiskEvidenceDocument();
        }
    }

    private static async Task<bool> CanViewAsync(HttpContext http)
    {
        var checker = http.RequestServices.GetRequiredService<ICapabilityChecker>();
        return await checker.HasAsync(http.User, LoginGuardIds.View, http.RequestAborted)
            || await checker.HasAsync(http.User, LoginGuardIds.Manage, http.RequestAborted);
    }

    private static ValueTask<bool> HasManageAsync(HttpContext http)
    {
        var checker = http.RequestServices.GetRequiredService<ICapabilityChecker>();
        return checker.HasAsync(http.User, LoginGuardIds.Manage, http.RequestAborted);
    }

    private static void NoStore(HttpContext http) =>
        http.Response.Headers.CacheControl = "private, no-store";

    private static async Task WriteForbiddenAsync(HttpContext http)
    {
        await WriteErrorAsync(http, 403, "forbidden", "当前账号没有查看登录监测数据的权限。");
    }

    private static async Task WriteErrorAsync(HttpContext http, int statusCode, string code, string detail)
    {
        http.Response.StatusCode = statusCode;
        await Results.Json(new ErrorResponse(code, detail), LoginGuardJsonContext.Relaxed.ErrorResponse, statusCode: statusCode)
            .ExecuteAsync(http);
    }

    private static Task WriteJsonAsync<T>(HttpContext http, T value, JsonTypeInfo<T> typeInfo)
    {
        var relaxed = (JsonTypeInfo<T>)(LoginGuardJsonContext.Relaxed.GetTypeInfo(typeof(T)) ?? typeInfo);
        return Results.Json(value, relaxed).ExecuteAsync(http);
    }

    private static async Task<(bool Ok, T? Value)> TryReadJsonAsync<T>(HttpContext http, JsonTypeInfo<T> typeInfo, bool allowEmpty)
        where T : class
    {
        if (http.Request.ContentLength is 0)
        {
            return (allowEmpty, null);
        }

        try
        {
            var value = await JsonSerializer.DeserializeAsync(http.Request.Body, typeInfo, http.RequestAborted);
            return (value is not null || allowEmpty, value);
        }
        catch (JsonException)
        {
            return (false, null);
        }
    }

    private static bool TryGetRouteLong(HttpContext http, string name, out long value)
    {
        value = 0;
        var raw = http.Request.RouteValues[name]?.ToString();
        return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    private static int ParseInt(string? raw, int fallback, int min, int max) =>
        int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max)
            : fallback;

    private static long? ParseOptionalLong(string? raw) =>
        long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : null;

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen];

    private sealed class MmdbUploadLimitMetadata : IRequestSizeLimitMetadata, IFormOptionsMetadata
    {
        private const long Overhead = 2L * 1024 * 1024;
        public static readonly MmdbUploadLimitMetadata Instance = new();

        public long? MaxRequestBodySize => LoginGuardIds.MaxMmdbUploadBytes + Overhead;
        public bool? BufferBody => null;
        public int? MemoryBufferThreshold => null;
        public long? BufferBodyLengthLimit => null;
        public int? ValueCountLimit => null;
        public int? KeyLengthLimit => null;
        public int? ValueLengthLimit => null;
        public int? MultipartBoundaryLengthLimit => null;
        public int? MultipartHeadersCountLimit => null;
        public int? MultipartHeadersLengthLimit => null;
        public long? MultipartBodyLengthLimit => LoginGuardIds.MaxMmdbUploadBytes + Overhead;
    }
}
