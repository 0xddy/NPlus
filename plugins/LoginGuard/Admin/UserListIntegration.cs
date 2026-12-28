using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NetPress.Admin;
using NetPress.Plugins.LoginGuard.Data;
using NetPress.Users;

namespace NetPress.Plugins.LoginGuard.Admin;

/// <summary>
/// 与 NetPress 原生 /admin/users 用户列表的集成：
/// 注入风险评分列（数据库级排序）、近 7 天活跃列、风险等级下拉筛选与行/编辑页快捷入口，严格受 login-guard:view 能力门控。
/// </summary>
internal static class UserListIntegration
{
    private const string RiskScoreColumnId = "risk-score";
    private const string ActivityColumnId = "recent-activity";

    public static ValueTask<IReadOnlyList<UserAdminColumnSet>> AddColumnsAsync(
        IReadOnlyList<UserAdminColumnSet> sets,
        UserAdminListContext context)
    {
        if (!context.Capabilities.Contains(LoginGuardIds.View)
            && !context.Capabilities.Contains(LoginGuardIds.Manage))
        {
            return ValueTask.FromResult(sets);
        }

        // 仅未加白名单的用户参与风险分排序；白名单用户排在末尾。
        var scoreOrder = new UserNumericOrder(
            $"SELECT user_id, risk_score AS sort_value FROM netpress_login_guard_profiles WHERE is_whitelisted = {false}",
            Descending: true);

        var set = new UserAdminColumnSet(
            LoginGuardIds.Plugin,
            [
                new UserAdminColumn(RiskScoreColumnId, "登录风险")
                {
                    Order = 80,
                    Capability = LoginGuardIds.View,
                    NumberOrder = scoreOrder,
                },
                new UserAdminColumn(ActivityColumnId, "近 7 天活跃")
                {
                    Order = 85,
                    DefaultHidden = false,
                    Capability = LoginGuardIds.View,
                },
            ],
            LoadColumnValuesAsync);

        var next = new List<UserAdminColumnSet>(sets.Count + 1);
        next.AddRange(sets);
        next.Add(set);
        return ValueTask.FromResult<IReadOnlyList<UserAdminColumnSet>>(next);
    }

    public static ValueTask<IReadOnlyList<UserAdminFilterGroup>> AddFiltersAsync(
        IReadOnlyList<UserAdminFilterGroup> groups,
        UserAdminListContext context)
    {
        if (!context.Capabilities.Contains(LoginGuardIds.View)
            && !context.Capabilities.Contains(LoginGuardIds.Manage))
        {
            return ValueTask.FromResult(groups);
        }

        var group = new UserAdminFilterGroup(
            LoginGuardIds.Plugin,
            "login-risk",
            "登录风险",
            [
                new UserAdminFilterOption(
                    "high",
                    "高风险待审",
                    (_, _, _) => ValueTask.FromResult(new UserRelationalFilter(
                        $"SELECT user_id FROM netpress_login_guard_profiles WHERE is_whitelisted = {false} AND risk_level = {LoginGuardIds.RiskLevels.High}")))
                {
                    Order = 10,
                    Capability = LoginGuardIds.View,
                },
                new UserAdminFilterOption(
                    "medium-plus",
                    "中风险及以上",
                    (_, _, _) => ValueTask.FromResult(new UserRelationalFilter(
                        $"SELECT user_id FROM netpress_login_guard_profiles WHERE is_whitelisted = {false} AND risk_score >= {65}")))
                {
                    Order = 20,
                    Capability = LoginGuardIds.View,
                },
                new UserAdminFilterOption(
                    "watch-plus",
                    "观察及以上",
                    (_, _, _) => ValueTask.FromResult(new UserRelationalFilter(
                        $"SELECT user_id FROM netpress_login_guard_profiles WHERE is_whitelisted = {false} AND risk_score >= {40}")))
                {
                    Order = 30,
                    Capability = LoginGuardIds.View,
                },
                new UserAdminFilterOption(
                    "whitelisted",
                    "已加白名单",
                    (_, _, _) => ValueTask.FromResult(new UserRelationalFilter(
                        $"SELECT user_id FROM netpress_login_guard_profiles WHERE is_whitelisted = {true}")))
                {
                    Order = 40,
                    Capability = LoginGuardIds.View,
                },
            ])
        {
            Order = 80,
            Capability = LoginGuardIds.View,
            EmptyLabel = "全部登录风险",
        };

        var next = new List<UserAdminFilterGroup>(groups.Count + 1);
        next.AddRange(groups);
        next.Add(group);
        return ValueTask.FromResult<IReadOnlyList<UserAdminFilterGroup>>(next);
    }

    public static ValueTask<IReadOnlyList<UserAdminRowAction>> AddRowActionsAsync(
        IReadOnlyList<UserAdminRowAction> actions,
        UserAdminRowActionsArgs args)
    {
        if (args.Users.Count == 0)
        {
            return ValueTask.FromResult(actions);
        }

        var next = new List<UserAdminRowAction>(actions.Count + args.Users.Count);
        next.AddRange(actions);
        foreach (var user in args.Users)
        {
            next.Add(new UserAdminRowAction(
                LoginGuardIds.Plugin,
                "login-trace",
                user.Id,
                "登录轨迹",
                $"{LoginGuardIds.AdminUsersPath}?userId={user.Id.ToString(CultureInfo.InvariantCulture)}")
            {
                Order = 80,
                Capability = LoginGuardIds.View,
            });
        }

        return ValueTask.FromResult<IReadOnlyList<UserAdminRowAction>>(next);
    }

    private static async ValueTask<IReadOnlyList<UserAdminColumnValues>> LoadColumnValuesAsync(
        UserAdminList list,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        if (list.Users.Count == 0)
        {
            return [];
        }

        var ids = list.Users.Select(static u => u.Id).ToList();
        var db = services.GetRequiredService<LoginGuardDbContext>();
        var profiles = await db.Profiles.AsNoTracking()
            .Where(p => ids.Contains(p.UserId))
            .ToDictionaryAsync(static p => p.UserId, cancellationToken);

        var result = new List<UserAdminColumnValues>(2);

        if (list.ColumnIds.Contains(RiskScoreColumnId))
        {
            var cells = new Dictionary<long, UserAdminCell>(profiles.Count);
            foreach (var user in list.Users)
            {
                if (!profiles.TryGetValue(user.Id, out var p))
                {
                    cells[user.Id] = new UserAdminCell("—");
                    continue;
                }

                var detailUrl = $"{LoginGuardIds.AdminUsersPath}?userId={user.Id.ToString(CultureInfo.InvariantCulture)}";
                if (p.IsWhitelisted)
                {
                    cells[user.Id] = new UserAdminCell("白名单")
                    {
                        Badge = "豁免",
                        BadgeTone = AdminNoticeTone.Info,
                        Url = detailUrl,
                    };
                    continue;
                }

                var (badge, tone) = p.RiskLevel switch
                {
                    LoginGuardIds.RiskLevels.High => ("高风险", (AdminNoticeTone?)AdminNoticeTone.Danger),
                    LoginGuardIds.RiskLevels.Medium => ("中风险", AdminNoticeTone.Warning),
                    LoginGuardIds.RiskLevels.Watch => ("观察", AdminNoticeTone.Info),
                    _ => ("正常", null),
                };

                cells[user.Id] = new UserAdminCell(p.RiskScore.ToString(CultureInfo.InvariantCulture))
                {
                    Badge = badge,
                    BadgeTone = tone,
                    Secondary = string.IsNullOrEmpty(p.SummaryReason) ? null : Truncate(p.SummaryReason, 40),
                    Url = detailUrl,
                };
            }

            result.Add(new UserAdminColumnValues(RiskScoreColumnId, cells));
        }

        if (list.ColumnIds.Contains(ActivityColumnId))
        {
            var cells = new Dictionary<long, UserAdminCell>(profiles.Count);
            foreach (var user in list.Users)
            {
                if (!profiles.TryGetValue(user.Id, out var p) || p.LastActiveAt is null)
                {
                    cells[user.Id] = new UserAdminCell("暂无记录");
                    continue;
                }

                cells[user.Id] = new UserAdminCell($"{p.RecentProvinces} 省 / {p.RecentDevices} 设备")
                {
                    Secondary = string.IsNullOrEmpty(p.LastRegion) ? p.LastIp : p.LastRegion,
                    Url = $"{LoginGuardIds.AdminUsersPath}?userId={user.Id.ToString(CultureInfo.InvariantCulture)}",
                };
            }

            result.Add(new UserAdminColumnValues(ActivityColumnId, cells));
        }

        return result;
    }

    private static string Truncate(string value, int maxLen) =>
        value.Length <= maxLen ? value : value[..maxLen] + "…";
}
