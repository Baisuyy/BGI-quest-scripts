using System;
using System.Collections.Generic;

namespace BetterGenshinImpact.Core.GameOverview;

/// <summary>
///     首页「游戏一览」的数据快照：当前版本、卡池、活动、常驻挑战。
///     <para>
///         数据来自狛荷屋（见 <see cref="KomaniyaOverviewClient" />）的首页快照，
///         结构由 <see cref="KomaniyaOverviewMapper" /> 映射成下面这些字段。
///     </para>
/// </summary>
public sealed class GameOverviewData
{
    public int SchemaVersion { get; set; } = 1;

    /// <summary>抓取时间，用来在界面上显示「数据更新于 …」。</summary>
    public DateTimeOffset? FetchedAt { get; set; }

    /// <summary>komaniya / cache / seed。</summary>
    public string Source { get; set; } = "";

    public GameVersionInfo? Version { get; set; }

    public List<GachaPoolInfo> Pools { get; set; } = [];

    /// <summary>上一期卡池，用来在界面上做「上期 UP 对照」，没有就空。</summary>
    public List<GachaPoolInfo> PreviousPools { get; set; } = [];

    public List<GameActivityInfo> Activities { get; set; } = [];

    public List<ChallengeInfo> Challenges { get; set; } = [];

    /// <summary>最新一期前瞻直播的信息（首页只用其中的 <see cref="PreviewInfo.LiveAt" />）。</summary>
    public PreviewInfo? Preview { get; set; }

    /// <summary>这一份快照用到了哪些 BWiki 页面 / 接口，出问题时方便定位。</summary>
    public List<string> Sources { get; set; } = [];
}

/// <summary>版本日历：当前版本起止 + 下一次前瞻/维护预告/下个版本。</summary>
public sealed class GameVersionInfo
{
    public string Number { get; set; } = "";

    public string Title { get; set; } = "";

    /// <summary>版本主活动名，没有就空。</summary>
    public string Event { get; set; } = "";

    public DateTimeOffset? Start { get; set; }

    public DateTimeOffset? End { get; set; }

    /// <summary>下一次前瞻直播（更新日前 12 天的周五 20:00）。</summary>
    public DateTimeOffset? Preview { get; set; }

    /// <summary>维护预告 / 预下载（更新日前 2 天的周一 12:00）。</summary>
    public DateTimeOffset? MaintenanceNotice { get; set; }

    public string? NextNumber { get; set; }

    public DateTimeOffset? NextStart { get; set; }
}

/// <summary>一个祈愿池。</summary>
public sealed class GachaPoolInfo
{
    public string Name { get; set; } = "";

    /// <summary>去掉书名号和后缀的短名，界面上当标题用。</summary>
    public string Short { get; set; } = "";

    /// <summary>character / weapon / chronicled。</summary>
    public string Type { get; set; } = "character";

    public DateTimeOffset? Start { get; set; }

    public DateTimeOffset? End { get; set; }

    /// <summary>UP 角色（武器池是武器名），第一个是五星。</summary>
    public List<string> Up { get; set; } = [];

    /// <summary>UP 四星，单独拆出来，界面上比挤在一行里清楚。</summary>
    public List<string> UpFourStar { get; set; } = [];

    /// <summary>期数，来自 BWiki 子对象名（如「角色祈愿109期」），没有就空。</summary>
    public string? Period { get; set; }

    /// <summary>五星 UP，集录池可能为空。</summary>
    public string? FiveStar { get; set; }
}

/// <summary>一个版本活动。</summary>
public sealed class GameActivityInfo
{
    public string Name { get; set; } = "";

    public string Short { get; set; } = "";

    public DateTimeOffset? Start { get; set; }

    public DateTimeOffset? End { get; set; }
}

/// <summary>常驻/限时挑战：深境螺旋、幻想真境剧诗、幽境危战。</summary>
public sealed class ChallengeInfo
{
    /// <summary>abyss / theater / war。</summary>
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";

    public string Subtitle { get; set; } = "";

    public DateTimeOffset? Start { get; set; }

    public DateTimeOffset? End { get; set; }

    public string Rule { get; set; } = "";

    /// <summary>期次，如「第二十九期」「第十三期」。</summary>
    public string Period { get; set; } = "";

    /// <summary>本期机制：深境的渊月祝福、危战的紊乱爆发期。</summary>
    public string BuffTitle { get; set; } = "";

    public string Buff { get; set; } = "";

    /// <summary>幽境危战的紊乱爆发期结束时间，其它挑战为空。</summary>
    public DateTimeOffset? BurstEnd { get; set; }
}

/// <summary>最新一期前瞻直播：兑换码 + 有效期。过了有效期界面不再展示。</summary>
public sealed class PreviewInfo
{
    public string Version { get; set; } = "";

    /// <summary>直播时间（前瞻总结页正文里写的那个）。</summary>
    public DateTimeOffset? LiveAt { get; set; }

    public List<string> Codes { get; set; } = [];

    /// <summary>
    ///     兑换码过期时间。只做数据留档——界面不再展示兑换码，
    ///     这块由原版「兑换码」窗口和自动兑换任务负责。
    /// </summary>
    public DateTimeOffset? CodeExpire { get; set; }

    public string PageUrl { get; set; } = "";
}
