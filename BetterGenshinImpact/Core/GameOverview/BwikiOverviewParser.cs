using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.Core.GameOverview;

/// <summary>
///     把 BWiki 的页面文本解析成 <see cref="GameOverviewData" />。
///     <para>
///         这里的正则和 tools/game-overview/build_overview.py 一一对应：两边任何一边改了，
///         都要保证输出的 JSON 结构一致，否则内置兜底数据和运行时数据会对不上。
///     </para>
///     <para>
///         卡池/活动都用首页的 <c>eventTimer</c>：BWiki 自己的倒计时脚本读的就是这几个
///         <c>data-start</c> / <c>data-end</c>，时间就是国服时间。它们把时间写成
///         <c>%2026/%11/%24 %18:%00</c>，把所有 % 去掉才是正常日期。
///     </para>
/// </summary>
/// <summary>幽境危战的一期：挑战时间 + 爆发期。</summary>
public sealed record WarWindow(DateTimeOffset Start, DateTimeOffset End, string Period, DateTimeOffset? BurstEnd);

/// <summary>渊月螺旋的一期：期名（如「凌振之月」）+ 起止 + 渊月祝福正文。</summary>
public sealed record AbyssInfo(string Period, DateTimeOffset Start, DateTimeOffset End, string Buff);

public static partial class BwikiOverviewParser
{
    /// <summary>国服时区。</summary>
    public static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    private static readonly string[] DateTimeFormats =
    [
        "yyyy/M/d H:mm", "yyyy-M-d H:mm", "yyyy/M/d H:mm:ss", "yyyy-M-d H:mm:ss"
    ];

    [GeneratedRegex("<span class=\"eventTimer\"\\s+data-start=\"([^\"]*)\"\\s+data-end=\"([^\"]*)\"\\s+data-info=\"([^\"]*)\"></span>")]
    private static partial Regex TimerRegex();

    [GeneratedRegex("「([^」]{1,40})」((?:角色|武器|集录)?活动祈愿)?")]
    private static partial Regex TitleRegex();

    [GeneratedRegex("<img[^>]+alt=\"([^\"]+)\"[^>]+src=\"[^\"]*patchwiki[^\"]*\"")]
    private static partial Regex ImageAltRegex();

    [GeneratedRegex(@"\{\{版本历史\|([^{}]*)\}\}")]
    private static partial Regex VersionBlockRegex();

    [GeneratedRegex(@"挑战时间：(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})～(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})")]
    private static partial Regex WarRangeRegex();

    [GeneratedRegex("===幽境危战/([^（(]+)（([^）)]+)）===")]
    private static partial Regex WarPeriodRegex();

    /// <summary>子对象名里的期数，如「往期祈愿#角色祈愿109-2期」→ 109。</summary>
    [GeneratedRegex(@"#\D*?(\d+)-\d+期|#\D*?(\d+)期")]
    private static partial Regex PeriodRegex();

    /// <summary>渊月螺旋页的「当前版本祝福一览」：期名 + 起止 + 祝福正文。</summary>
    [GeneratedRegex(
        "===当前版本祝福一览===[\\s\\S]{0,160}?\\{\\|\\s*class=\"wikitable\"[^\\n]*\\n!\\s*([^\\n（(]{2,14})（\\s*(\\d{4}/\\d{1,2}/\\d{1,2})\\s*[-~—]\\s*(\\d{4}/\\d{1,2}/\\d{1,2})\\s*）\\s*\\r?\\n\\|([^\\n]+)")]
    private static partial Regex AbyssBlessingRegex();

    /// <summary>幻想真境剧诗当期页：本期为第 N 期 + 计时模板。</summary>
    [GeneratedRegex("本期为<b>([^<]{1,20})</b>")]
    private static partial Regex TheaterPeriodRegex();

    [GeneratedRegex(@"\{\{计时\|(\d{4})\|(\d{1,2})\|(\d{1,2})\|(\d{1,2})\|")]
    private static partial Regex TimerTemplateRegex();

    /// <summary>幽境危战的紊乱爆发期。</summary>
    [GeneratedRegex(@"紊乱爆发期：(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})～(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})")]
    private static partial Regex WarBurstRegex();

    /// <summary>前瞻直播页：直播时间。</summary>
    [GeneratedRegex(@"(\d{4})年(\d{1,2})月(\d{1,2})日\s*<b>(\d{1,2}):(\d{2})</b>")]
    private static partial Regex PreviewLiveRegex();

    /// <summary>前瞻直播页：兑换码块（到「有效期」或下一个列表项为止）。</summary>
    [GeneratedRegex(@"兑换码[^：:\n]{0,12}[：:]\s*([\s\S]{0,600}?)(?=有效期|==|\n\*[^<\n])")]
    private static partial Regex PreviewCodesRegex();

    /// <summary>前瞻直播页：兑换码有效期。</summary>
    [GeneratedRegex(@"有效期至\s*(\d{4})年(\d{1,2})月(\d{1,2})日\s*(中午|早上|凌晨)?\s*(\d{1,2})?:?(\d{2})?")]
    private static partial Regex PreviewExpireRegex();

    [GeneratedRegex(@"\{\{颜色\|[^|}]+\|([^}]+)\}\}")]
    private static partial Regex ColorTemplateRegex();

    [GeneratedRegex(@"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]")]
    private static partial Regex WikiLinkRegex();

    /// <summary>BWiki 每个卡池/活动都包在带这个边框的 div 里，用来确定「一块」的起点。</summary>
    private const string BlockAnchor = "border: 1px solid #AF9D7D";

    /// <summary>版本周期：一个小版本 6 周。</summary>
    public const int VersionCycleDays = 42;

    private static DateTimeOffset? ParseLocal(string text)
    {
        text = text.Trim();
        if (DateTime.TryParseExact(text, DateTimeFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var value))
        {
            return new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Unspecified), ChinaOffset);
        }

        return null;
    }

    /// <summary>BWiki 把时间写成 <c>%2026/%11/%24 %18:%00</c>，去掉所有 % 才是 2026/11/24 18:00。</summary>
    internal static string StripTimerEncoding(string raw)
    {
        return raw.Replace("%", "", StringComparison.Ordinal).Trim();
    }

    /// <summary>解析首页 HTML，返回卡池和活动。</summary>
    public static (List<GachaPoolInfo> Pools, List<GameActivityInfo> Activities) ParseHome(string html, DateTimeOffset now)
    {
        var pools = new List<GachaPoolInfo>();
        var activities = new List<GameActivityInfo>();
        var seen = new HashSet<string>();

        var timers = TimerRegex().Matches(html);
        for (var i = 0; i < timers.Count; i++)
        {
            var match = timers[i];
            var start = ParseLocal(StripTimerEncoding(match.Groups[1].Value));
            var end = ParseLocal(StripTimerEncoding(match.Groups[2].Value));
            var info = match.Groups[3].Value;
            if (start is null || end is null) continue;

            // 向前找本块起点：从 timer 往前最近的一个 #AF9D7D 边框，再往外一层 <div>。
            // 不这么切的话，第一块会把页面顶部的「伤害计算器」等工具图标算成 UP 角色。
            var previousEnd = i > 0 ? timers[i - 1].Index + timers[i - 1].Length : 0;
            var chunkStart = previousEnd;
            if (match.Index > previousEnd)
            {
                var anchor = html.LastIndexOf(BlockAnchor, match.Index - 1, match.Index - previousEnd, StringComparison.Ordinal);
                if (anchor > previousEnd)
                {
                    var divStart = html.LastIndexOf("<div", anchor, anchor - previousEnd, StringComparison.Ordinal);
                    if (divStart >= 0) chunkStart = divStart;
                }
            }

            var chunk = html.Substring(chunkStart, match.Index - chunkStart);

            // 标题取最靠近时间的那个
            var titles = TitleRegex().Matches(chunk);
            if (titles.Count == 0) continue;
            var title = titles[^1];
            var shortName = title.Groups[1].Value;
            var suffix = title.Groups[2].Success ? title.Groups[2].Value : "";
            var name = $"「{shortName}」{suffix}";

            var key = $"{name}|{start:O}|{end:O}";
            if (!seen.Add(key)) continue;

            if (info == "祈愿")
            {
                var poolType = suffix.Contains("角色") ? "character"
                    : suffix.Contains("武器") ? "weapon"
                    : suffix.Contains("集录") ? "chronicled" : "character";

                var alts = new List<string>();
                var rest = chunk.Substring(title.Index + title.Length);
                foreach (Match img in ImageAltRegex().Matches(rest))
                {
                    var alt = img.Groups[1].Value;
                    if (alt.Contains("计算器") || alt.Contains("一览") || alt.Contains("模拟器")
                        || alt.Contains(".png") || alt.Contains("图标") || alt.Contains("导航"))
                    {
                        continue;
                    }

                    if (!alts.Contains(alt)) alts.Add(alt);
                }

                pools.Add(new GachaPoolInfo
                {
                    Name = name,
                    Short = shortName,
                    Type = poolType,
                    Start = start,
                    End = end,
                    Up = alts,
                    FiveStar = poolType == "chronicled" ? null : alts.FirstOrDefault()
                });
            }
            else if (info == "活动")
            {
                // 9999 年是常驻活动，不参与倒计时；跨三个版本以上的长期活动也不列。
                if (end.Value.Year >= 2100) continue;
                if (end <= now || (end.Value - now).TotalDays > 90) continue;

                activities.Add(new GameActivityInfo
                {
                    Name = name,
                    Short = shortName,
                    Start = start,
                    End = end
                });
            }
        }

        activities.Sort((a, b) => Nullable.Compare(a.End, b.End));
        return (pools, activities);
    }

    /// <summary>解析「版本历史」页的 wikitext，返回按开始时间升序的版本列表。</summary>
    public static List<(string Number, string Title, string Event, DateTimeOffset Start)> ParseVersions(string wikitext)
    {
        var rows = new List<(string, string, string, DateTimeOffset)>();
        foreach (Match block in VersionBlockRegex().Matches(wikitext))
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var part in block.Groups[1].Value.Split('|'))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) continue;
                fields[part[..eq].Trim()] = part[(eq + 1)..].Trim();
            }

            if (!fields.TryGetValue("版本数", out var number) || string.IsNullOrWhiteSpace(number)) continue;
            if (!fields.TryGetValue("更新时间", out var updated) || string.IsNullOrWhiteSpace(updated)) continue;

            var start = ParseLocal($"{updated} 06:00");
            if (start is null) continue;

            rows.Add((number, fields.GetValueOrDefault("版本标题", ""), fields.GetValueOrDefault("活动名", ""), start.Value));
        }

        rows.Sort((a, b) => a.Item4.CompareTo(b.Item4));
        return rows;
    }

    /// <summary>解析「幽境危战/7.X」页，取结束时间最晚的一期。</summary>
    public static WarWindow? ParseWar(string wikitext)
    {
        (DateTimeOffset Start, DateTimeOffset End, Match Match)? best = null;
        foreach (Match match in WarRangeRegex().Matches(wikitext))
        {
            var start = ParseLocal(match.Groups[1].Value);
            var end = ParseLocal(match.Groups[2].Value);
            if (start is null || end is null) continue;

            if (best is null || end > best.Value.End)
            {
                best = (start.Value, end.Value, match);
            }
        }

        if (best is null) return null;

        var periods = WarPeriodRegex().Matches(wikitext[..best.Value.Match.Index]);
        var period = periods.Count > 0 ? periods[^1].Groups[1].Value.Trim() : "";

        // 紊乱爆发期只在危战里出现，过了爆发期就只剩常规奖励
        DateTimeOffset? burstEnd = null;
        var burst = WarBurstRegex().Match(wikitext, best.Value.Match.Index);
        if (burst.Success) burstEnd = ParseLocal(burst.Groups[2].Value);

        return new WarWindow(best.Value.Start, best.Value.End, period, burstEnd);
    }

    /// <summary>
    ///     解析「渊月螺旋」页的当前祝福。<b>这是深渊卡的准确来源</b>——比按「每月 16 日」硬算准，
    ///     因为遇到版本更新或官方调期时页面会跟着改。解析不到就退回规则推算。
    /// </summary>
    public static AbyssInfo? ParseAbyss(string wikitext)
    {
        var match = AbyssBlessingRegex().Match(wikitext);
        if (!match.Success) return null;

        // 祝福表头只写日期（2026/11/16），深渊固定在当天 04:00 换期
        var start = ParseDateAt4(match.Groups[2].Value);
        var end = ParseDateAt4(match.Groups[3].Value);
        if (start is null || end is null) return null;

        return new AbyssInfo(match.Groups[1].Value.Trim(), start.Value, end.Value, CleanMarkup(match.Groups[4].Value));
    }

    /// <summary>解析「幻想真境剧诗/当期」的期次与刷新时间（每月 1 日 04:00）。</summary>
    public static (string Period, DateTimeOffset Start)? ParseTheater(string wikitext)
    {
        var period = TheaterPeriodRegex().Match(wikitext);
        var timer = TimerTemplateRegex().Match(wikitext);
        if (!timer.Success) return null;

        var start = new DateTimeOffset(
            int.Parse(timer.Groups[1].Value),
            int.Parse(timer.Groups[2].Value),
            int.Parse(timer.Groups[3].Value),
            int.Parse(timer.Groups[4].Value),
            0, 0, ChinaOffset);

        return (period.Success ? period.Groups[1].Value.Trim() : "", start);
    }

    /// <summary>
    ///     解析「原神 N.N 版本前瞻直播总结」：直播时间、兑换码、有效期。
    ///     兑换码有效期一般只有三天，过期后界面不再展示。
    /// </summary>
    public static PreviewInfo? ParsePreview(string wikitext, string version, string pageUrl)
    {
        var codes = new List<string>();

        var block = PreviewCodesRegex().Match(wikitext);
        if (block.Success)
        {
            foreach (var raw in block.Groups[1].Value.Split("<br>", StringSplitOptions.RemoveEmptyEntries))
            {
                var line = CleanMarkup(raw).Trim().Trim('*', '·', ' ');
                if (line.Length is < 2 or > 24) continue;
                if (line.Contains("有效期") || line.Contains("兑换码") || line.Contains("地址")) continue;
                if (!codes.Contains(line)) codes.Add(line);
            }
        }

        var live = PreviewLiveRegex().Match(wikitext);
        var expire = PreviewExpireRegex().Match(wikitext);
        if (codes.Count == 0 && !expire.Success) return null;

        DateTimeOffset? liveAt = null;
        if (live.Success)
        {
            liveAt = new DateTimeOffset(
                int.Parse(live.Groups[1].Value), int.Parse(live.Groups[2].Value), int.Parse(live.Groups[3].Value),
                int.Parse(live.Groups[4].Value), int.Parse(live.Groups[5].Value), 0, ChinaOffset);
        }

        DateTimeOffset? codeExpire = null;
        if (expire.Success)
        {
            var hour = expire.Groups[5].Success && expire.Groups[5].Length > 0
                ? int.Parse(expire.Groups[5].Value)
                : expire.Groups[4].Value switch { "中午" => 12, "早上" => 8, "凌晨" => 4, _ => 0 };
            var minute = expire.Groups[6].Success && expire.Groups[6].Length > 0
                ? int.Parse(expire.Groups[6].Value)
                : 0;

            codeExpire = new DateTimeOffset(
                int.Parse(expire.Groups[1].Value), int.Parse(expire.Groups[2].Value), int.Parse(expire.Groups[3].Value),
                hour, minute, 0, ChinaOffset);
        }

        return new PreviewInfo
        {
            Version = version,
            LiveAt = liveAt,
            Codes = codes,
            CodeExpire = codeExpire,
            PageUrl = pageUrl
        };
    }

    /// <summary>只写到日期的字段（如深渊祝福表头），按当天 04:00 算。</summary>
    private static DateTimeOffset? ParseDateAt4(string text)
    {
        if (!DateTime.TryParseExact(text.Trim(), "yyyy/M/d", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var date))
        {
            return null;
        }

        return new DateTimeOffset(date.Year, date.Month, date.Day, 4, 0, 0, ChinaOffset);
    }

    /// <summary>把 wikitext 里的颜色模板、内链标记洗掉，只留人能读的正文。</summary>
    internal static string CleanMarkup(string text)
    {
        var clean = ColorTemplateRegex().Replace(text, "$1");
        clean = WikiLinkRegex().Replace(clean, "$1");
        clean = clean.Replace("'''", "").Replace("<br>", "\n").Replace("&nbsp;", " ");
        return clean.Trim();
    }

    /// <summary>
    ///     由版本列表组装版本日历：当前版本取最后一个已开始的；前瞻直播按
    ///     「更新周的上一周周五 20:00」（即更新日前 12 天）算，取下一次还没到的那场。
    /// </summary>
    public static GameVersionInfo? BuildVersion(IReadOnlyList<(string Number, string Title, string Event, DateTimeOffset Start)> versions,
        DateTimeOffset now)
    {
        if (versions.Count == 0) return null;

        var current = versions.LastOrDefault(v => v.Start <= now);
        if (current.Number is null) current = versions[0];

        var start = current.Start;
        var end = start.AddDays(VersionCycleDays);

        var previewCandidates = new[] { start.AddDays(-12), end.AddDays(-12) }
            .Select(d => new DateTimeOffset(d.Year, d.Month, d.Day, 20, 0, 0, ChinaOffset))
            .ToList();
        var preview = previewCandidates.FirstOrDefault(p => p > now);
        if (preview == default) preview = previewCandidates[^1];

        var notice = new DateTimeOffset(start.Year, start.Month, start.Day, 12, 0, 0, ChinaOffset).AddDays(-2);

        string? nextNumber = null;
        var dot = current.Number.Split('.');
        if (dot.Length == 2 && int.TryParse(dot[0], out var major) && int.TryParse(dot[1], out var minor))
        {
            nextNumber = $"{major}.{minor + 1}";
        }

        return new GameVersionInfo
        {
            Number = current.Number,
            Title = current.Title,
            Event = current.Event,
            Start = start,
            End = end,
            Preview = preview,
            MaintenanceNotice = notice,
            NextNumber = nextNumber,
            NextStart = end
        };
    }

    /// <summary>
    ///     常驻挑战。优先用页面给的准确时间（渊月祝福的表头、危战的挑战时间、剧诗的计时模板），
    ///     拿不到才退回官方规则推算：深境螺旋每月 16 日 04:00（4.7 起由半月改成每月），
    ///     幻想真境剧诗每月 1 日 04:00。
    /// </summary>
    public static List<ChallengeInfo> BuildChallenges(DateTimeOffset now,
        WarWindow? war,
        AbyssInfo? abyss,
        (string Period, DateTimeOffset Start)? theater,
        GameVersionInfo? version)
    {
        var list = new List<ChallengeInfo>();

        if (abyss is { } a)
        {
            list.Add(new ChallengeInfo
            {
                Key = "abyss",
                Name = "深境螺旋",
                Subtitle = "渊月螺旋",
                Period = a.Period,
                Start = a.Start,
                End = a.End,
                BuffTitle = "渊月祝福",
                Buff = a.Buff,
                Rule = "每月 16 日 04:00 重置"
            });
        }
        else
        {
            var (abyssStart, abyssEnd) = Monthly(now, 16);
            list.Add(new ChallengeInfo
            {
                Key = "abyss",
                Name = "深境螺旋",
                Subtitle = "渊月螺旋",
                Start = abyssStart,
                End = abyssEnd,
                Rule = "每月 16 日 04:00 重置"
            });
        }

        if (theater is { } t)
        {
            list.Add(new ChallengeInfo
            {
                Key = "theater",
                Name = "幻想真境剧诗",
                Subtitle = string.IsNullOrEmpty(t.Period) ? "每月 1 日刷新" : t.Period,
                Period = t.Period,
                Start = t.Start,
                End = t.Start.AddMonths(1),
                Rule = "每月 1 日 04:00 刷新"
            });
        }
        else
        {
            var (theaterStart, theaterEnd) = Monthly(now, 1);
            list.Add(new ChallengeInfo
            {
                Key = "theater",
                Name = "幻想真境剧诗",
                Subtitle = "每月 1 日刷新",
                Start = theaterStart,
                End = theaterEnd,
                Rule = "每月 1 日 04:00 刷新"
            });
        }

        if (war is { } w)
        {
            list.Add(new ChallengeInfo
            {
                Key = "war",
                Name = "幽境危战",
                Subtitle = string.IsNullOrEmpty(w.Period) ? "版本内限时" : w.Period,
                Period = w.Period,
                Start = w.Start,
                End = w.End,
                BurstEnd = w.BurstEnd,
                BuffTitle = "紊乱爆发期",
                Buff = w.BurstEnd is { } burst
                    ? $"在此之前挑战可拿额外奖励，{burst.ToOffset(ChinaOffset):MM-dd HH:mm} 结束"
                    : "",
                Rule = "版本内限时开放"
            });
        }
        else if (version?.Start is { } vs && version.End is { } ve)
        {
            list.Add(new ChallengeInfo
            {
                Key = "war",
                Name = "幽境危战",
                Subtitle = "版本内限时",
                Start = vs.AddDays(7).AddHours(4),
                End = ve.AddHours(-2),
                Rule = "版本内限时开放（按版本推算）"
            });
        }

        return list;
    }

    /// <summary>
    ///     解析 BWiki 的 SMW 查询结果（<c>action=ask</c>），拿到结构化的卡池数据。
    ///     <para>
    ///         比首页 HTML 靠谱得多：首页的头像是从 <c>img alt</c> 猜出来的，UP 四星常常混进
    ///     工具图标；这里「往期祈愿」页每个池子都是一个子对象，UP 名单、起止时间都是字段，
    ///     还能直接拿到<b>上一期</b>（首页只有当期）。
    ///     </para>
    /// </summary>
    /// <returns>本期卡池、上期卡池（各自按 角色1 → 角色2 → 武器 → 集录 排序）。</returns>
    public static (List<GachaPoolInfo> Current, List<GachaPoolInfo> Previous) ParseAskPools(string json, DateTimeOffset now)
    {
        var all = new List<GachaPoolInfo>();

        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("query", out var query)) return ([], []);
        if (!query.TryGetProperty("results", out var results)) return ([], []);

        // formatversion=2 时 results 是数组，默认是对象；两种都接住
        var entries = new List<(string Key, JsonElement Value)>();
        if (results.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in results.EnumerateObject()) entries.Add((property.Name, property.Value));
        }
        else if (results.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in results.EnumerateArray())
            {
                var key = element.TryGetProperty("fulltext", out var ft) ? ft.GetString() ?? "" : "";
                entries.Add((key, element));
            }
        }

        foreach (var (key, value) in entries)
        {
            if (!value.TryGetProperty("printouts", out var printouts)) continue;

            var title = FirstString(printouts, "祈愿名称");
            if (string.IsNullOrWhiteSpace(title)) continue;

            var ups = FirstStringArray(printouts, "UP角色");
            if (ups.Count == 0) ups = FirstStringArray(printouts, "UP武器");
            if (ups.Count == 0) continue;

            var start = FirstTimestamp(printouts, "开始时间");
            var end = FirstTimestamp(printouts, "结束时间");
            if (start is null || end is null) continue;

            var type = key.Contains("武器祈愿") ? "weapon"
                : key.Contains("集录") ? "chronicled"
                : "character";

            var shortName = ShortName(title);
            var suffix = type switch
            {
                "weapon" => "武器活动祈愿",
                "chronicled" => "集录祈愿",
                _ => "角色活动祈愿"
            };

            // 武器池前两个是五星（两把 UP 武器），角色池只有第一个是五星
            var fiveStarCount = type == "weapon" ? 2 : 1;
            var fourStar = type == "chronicled" ? [] : ups.Skip(fiveStarCount).ToList();

            all.Add(new GachaPoolInfo
            {
                Name = $"「{shortName}」{suffix}",
                Short = shortName,
                Type = type,
                Start = start,
                End = end,
                Up = ups,
                UpFourStar = fourStar,
                Period = ParsePeriod(key),
                FiveStar = type == "chronicled" ? null : ups[0]
            });
        }

        return (PickWave(all, now, true), PickWave(all, now, false));
    }

    /// <summary>同一期的池子开始时间相同，按开始时间归组，取本期 / 上一期。</summary>
    private static List<GachaPoolInfo> PickWave(List<GachaPoolInfo> pools, DateTimeOffset now, bool wantCurrent)
    {
        DateTimeOffset? anchor = null;
        foreach (var pool in pools)
        {
            if (pool.Start is not { } start || pool.End is not { } end) continue;

            if (wantCurrent)
            {
                if (start <= now && now < end && (anchor is null || start > anchor)) anchor = start;
            }
            else
            {
                if (end <= now && (anchor is null || end > anchor)) anchor = end;
            }
        }

        if (anchor is null) return [];

        var wave = wantCurrent
            ? pools.Where(p => p.Start == anchor).ToList()
            : pools.Where(p => p.End == anchor).ToList();

        return wave
            .OrderBy(p => p.Type switch { "character" => 0, "weapon" => 1, "chronicled" => 2, _ => 3 })
            .ThenBy(p => p.Short, StringComparer.Ordinal)
            .ToList();
    }

    private static string ShortName(string title)
    {
        var left = title.IndexOf('「');
        var right = title.IndexOf('」');
        return left >= 0 && right > left ? title[(left + 1)..right] : title;
    }

    private static string? ParsePeriod(string key)
    {
        var match = PeriodRegex().Match(key);
        if (!match.Success) return null;

        // 两个分组分别对应「109-2期」和「109期」，取到哪个用哪个
        var number = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;
        return string.IsNullOrEmpty(number) ? null : $"{number}期";
    }

    private static string FirstString(JsonElement printouts, string field)
    {
        if (!printouts.TryGetProperty(field, out var value)) return "";
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0) return "";

        var first = value[0];
        return first.ValueKind == JsonValueKind.String ? first.GetString() ?? "" : "";
    }

    private static List<string> FirstStringArray(JsonElement printouts, string field)
    {
        var list = new List<string>();
        if (!printouts.TryGetProperty(field, out var value)) return list;
        if (value.ValueKind != JsonValueKind.Array) return list;

        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var text = item.GetString();
            if (!string.IsNullOrWhiteSpace(text)) list.Add(text);
        }

        return list;
    }

    private static DateTimeOffset? FirstTimestamp(JsonElement printouts, string field)
    {
        if (!printouts.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() == 0) return null;

        var first = value[0];
        if (first.ValueKind != JsonValueKind.Object) return null;
        if (!first.TryGetProperty("timestamp", out var ts)) return null;

        var seconds = ts.ValueKind == JsonValueKind.String
            ? long.TryParse(ts.GetString(), out var parsed) ? parsed : 0
            : ts.TryGetInt64(out var number) ? number : 0;

        if (seconds <= 0) return null;
        return DateTimeOffset.FromUnixTimeSeconds(seconds).ToOffset(ChinaOffset);
    }

    /// <summary>某月某日 04:00 的周期：返回 (本期开始, 下期开始)。</summary>
    private static (DateTimeOffset Start, DateTimeOffset End) Monthly(DateTimeOffset now, int day)
    {
        var local = now.ToOffset(ChinaOffset);
        var anchor = new DateTimeOffset(local.Year, local.Month, Math.Min(day, DateTime.DaysInMonth(local.Year, local.Month)),
            4, 0, 0, ChinaOffset);

        DateTimeOffset start;
        if (anchor > now)
        {
            var prevMonth = anchor.AddMonths(-1);
            var prevDay = Math.Min(day, DateTime.DaysInMonth(prevMonth.Year, prevMonth.Month));
            start = new DateTimeOffset(prevMonth.Year, prevMonth.Month, prevDay, 4, 0, 0, ChinaOffset);
        }
        else
        {
            start = anchor;
        }

        var nextMonth = start.AddMonths(1);
        var nextDay = Math.Min(day, DateTime.DaysInMonth(nextMonth.Year, nextMonth.Month));
        var end = new DateTimeOffset(nextMonth.Year, nextMonth.Month, nextDay, 4, 0, 0, ChinaOffset);
        return (start, end);
    }
}
