using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.Core.GameOverview;

/// <summary>
///     狛荷屋（Komaniya）首页快照 → <see cref="GameOverviewData" /> 的纯映射。
///     <para>
///         不碰网络也不碰磁盘，方便单独测：输入一份 home.json、一份 ID 索引、一个当前时间，
///         输出和 BWiki 客户端同构的 <see cref="GameOverviewData" />，界面层不用改。
///     </para>
///     <para>
///         狛荷屋把「上半祈愿 + 神铸赋形」合成一条 event，这里按现有界面拆回两张卡：
///         每个五星角色一张角色池，武器一张武器池，集录单独一张。
///     </para>
/// </summary>
public static class KomaniyaOverviewMapper
{
    /// <summary>狛荷屋的数据时间是不带时区的服务器本地时间，国服按 UTC+8 解释。</summary>
    public static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    private static readonly Regex VersionPattern = new(@"(\d+\.\d+)", RegexOptions.Compiled);

    /// <summary>把一份快照映射成界面用的数据。</summary>
    public static GameOverviewData Map(KomaniyaHome home, KomaniyaIndex? index, DateTimeOffset now)
    {
        index ??= new KomaniyaIndex();

        var data = new GameOverviewData
        {
            SchemaVersion = 2,
            FetchedAt = now,
            Source = "komaniya",
            Sources = ["狛荷屋 home.json"]
        };

        var events = home.Events ?? [];

        var wishes = events
            .Where(e => string.Equals(e.Kind, "wish", StringComparison.OrdinalIgnoreCase))
            .Select(e => (Event: e, Start: ParseTime(e.Start), End: ParseTime(e.End)))
            .Where(x => x.Start is not null && x.End is not null)
            .Select(x => (x.Event, Start: x.Start!.Value, End: x.End!.Value))
            .OrderBy(x => x.Start)
            .ToList();

        data.Version = BuildVersion(home, wishes, events);

        var (pools, previous) = BuildPools(wishes, index, now);
        data.Pools = pools;
        data.PreviousPools = previous;

        data.Activities = BuildActivities(events, now);
        data.Preview = BuildPreview(events);

        // 前瞻节目就是下个版本；界面的「下版本 X 版本 MM-dd」用它
        if (data.Preview?.Version is { Length: > 0 } next)
        {
            data.Version.NextNumber = next;
            data.Version.NextStart = data.Version.End;
        }

        data.Challenges = BwikiOverviewParser.BuildChallenges(now, null, null, null, data.Version);

        return data;
    }

    private static GameVersionInfo BuildVersion(KomaniyaHome home,
        List<(KomaniyaEvent Event, DateTimeOffset Start, DateTimeOffset End)> wishes,
        List<KomaniyaEvent> events)
    {
        var version = new GameVersionInfo
        {
            Number = home.VersionMeta?.Version ?? "",
            Title = Localized(home.VersionMeta?.Title)
        };

        if (wishes.Count > 0)
        {
            version.Start = wishes.Min(w => w.Start);
            version.End = NextVersionReset(wishes.Max(w => w.End));
        }

        // 版本主活动：狛荷屋给旗舰活动打了 flagship 标签
        version.Event = events
            .Where(e => string.Equals(e.Tag, "flagship", StringComparison.OrdinalIgnoreCase))
            .Select(e => Localized(e.Title))
            .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "";

        if (version.End is { } end)
        {
            // 维护预告固定是更新日前两天的 12:00
            version.MaintenanceNotice = new DateTimeOffset(end.Year, end.Month, end.Day, 12, 0, 0, ChinaOffset)
                .AddDays(-2);
        }

        return version;
    }

    private static (List<GachaPoolInfo> Current, List<GachaPoolInfo> Previous) BuildPools(
        List<(KomaniyaEvent Event, DateTimeOffset Start, DateTimeOffset End)> wishes,
        KomaniyaIndex index,
        DateTimeOffset now)
    {
        if (wishes.Count == 0) return ([], []);

        var active = wishes.Where(w => w.Start <= now && w.End > now).ToList();
        if (active.Count == 0)
        {
            // 两期之间有一小段空窗时，显示即将开始的一期，不要留白
            active = wishes.Where(w => w.Start > now).OrderBy(w => w.Start).Take(1).ToList();
        }
        if (active.Count == 0)
        {
            // 整份数据都过期了（例如离线很久）：把最后结束的那批一起摆出来，
            // 同一时期上/下半和集录往往是同一时刻下架
            var lastEnd = wishes.Max(w => w.End);
            active = wishes.Where(w => w.End == lastEnd).ToList();
        }

        var previous = wishes.Where(w => w.End <= now).TakeLast(1).ToList();

        var pools = new List<GachaPoolInfo>();
        foreach (var wish in active)
        {
            pools.AddRange(BuildWishCards(wish.Event, wish.Start, wish.End, index));
        }

        // 保持界面习惯的顺序：角色池 → 武器池 → 集录池
        pools = pools
            .OrderBy(p => p.Type switch
            {
                "character" => 0,
                "weapon" => 1,
                "chronicled" => 2,
                _ => 3
            })
            .ToList();

        var previousPools = new List<GachaPoolInfo>();
        foreach (var wish in previous)
        {
            previousPools.AddRange(BuildWishCards(wish.Event, wish.Start, wish.End, index));
        }

        // 上期提示只列角色池，把武器池也塞进去会变成一长串名字
        previousPools = previousPools.Where(p => p.Type != "weapon").ToList();

        return (pools, previousPools);
    }

    private static IEnumerable<GachaPoolInfo> BuildWishCards(KomaniyaEvent wish,
        DateTimeOffset start, DateTimeOffset end, KomaniyaIndex index)
    {
        var title = Localized(wish.Title);
        var phase = PhaseOf(title);

        var charNames = (wish.Chars ?? [])
            .Select(id => index.CharName(id))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList();

        var weaponNames = (wish.Weapons ?? [])
            .Select(id => index.WeaponName(id))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList();

        if (string.Equals(wish.Tag, "chronicled", StringComparison.OrdinalIgnoreCase))
        {
            yield return new GachaPoolInfo
            {
                Name = title,
                Short = "集录祈愿",
                Type = "chronicled",
                Start = start,
                End = end,
                Up = charNames.Concat(weaponNames).ToList(),
                Period = phase
            };
            yield break;
        }

        var fives = (wish.Chars ?? [])
            .Where(id => index.IsFiveStarChar(id))
            .Select(id => index.CharName(id))
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!)
            .ToList();

        var fours = charNames.Where(n => !fives.Contains(n)).ToList();
        if (fives.Count == 0 && charNames.Count > 0) fives = [charNames[0]];

        foreach (var five in fives)
        {
            yield return new GachaPoolInfo
            {
                Name = title,
                Short = five,
                Type = "character",
                Start = start,
                End = end,
                Up = [five, .. fours],
                UpFourStar = fours,
                FiveStar = five,
                Period = phase
            };
        }

        if (weaponNames.Count > 0)
        {
            yield return new GachaPoolInfo
            {
                Name = title,
                Short = "神铸赋形",
                Type = "weapon",
                Start = start,
                End = end,
                Up = weaponNames,
                FiveStar = weaponNames[0],
                Period = phase
            };
        }
    }

    private static List<GameActivityInfo> BuildActivities(List<KomaniyaEvent> events, DateTimeOffset now)
    {
        return events
            .Where(e => !string.Equals(e.Kind, "wish", StringComparison.OrdinalIgnoreCase))
            .Where(e => !string.Equals(e.Tag, "stream", StringComparison.OrdinalIgnoreCase))
            .Select(e => (Event: e, Start: ParseTime(e.Start), End: ParseTime(e.End)))
            .Where(x => x.Start is not null && x.End is not null && x.End > now)
            .OrderBy(x => x.Start)
            .Select(x => new GameActivityInfo
            {
                Name = Localized(x.Event.Title),
                Short = Localized(x.Event.Title).Trim('「', '」', ' '),
                Start = x.Start,
                End = x.End
            })
            .Where(a => !string.IsNullOrWhiteSpace(a.Name))
            .ToList();
    }

    private static PreviewInfo? BuildPreview(List<KomaniyaEvent> events)
    {
        var stream = events.FirstOrDefault(e =>
            string.Equals(e.Tag, "stream", StringComparison.OrdinalIgnoreCase));
        if (stream is null) return null;

        var title = Localized(stream.Title);
        var match = VersionPattern.Match(title);

        return new PreviewInfo
        {
            Version = match.Success ? match.Value : "",
            LiveAt = ParseTime(stream.Start)
        };
    }

    /// <summary>
    ///     版本结束时间：卡池结束后最近的周三 06:00（国服更新固定在这个点）。
    /// </summary>
    private static DateTimeOffset NextVersionReset(DateTimeOffset lastWishEnd)
    {
        for (var i = 0; i <= 7; i++)
        {
            var candidate = new DateTimeOffset(lastWishEnd.Year, lastWishEnd.Month, lastWishEnd.Day, 6, 0, 0, ChinaOffset)
                .AddDays(i);
            if (candidate > lastWishEnd && candidate.DayOfWeek == DayOfWeek.Wednesday) return candidate;
        }
        return lastWishEnd.AddDays(1);
    }

    /// <summary>狛荷屋的时间没有时区，按国服 UTC+8 解释；带时区的原样解析。</summary>
    private static DateTimeOffset? ParseTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var withZone)
            && (text.Contains('+') || text.EndsWith('Z')))
        {
            return withZone.ToOffset(ChinaOffset);
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
        {
            return new DateTimeOffset(local, ChinaOffset);
        }

        return null;
    }

    private static string PhaseOf(string title)
    {
        if (title.Contains("上半", StringComparison.Ordinal)) return "上半";
        if (title.Contains("下半", StringComparison.Ordinal)) return "下半";
        return "";
    }

    private static string Localized(Dictionary<string, string>? map)
    {
        if (map is null) return "";
        if (map.TryGetValue("zh-CN", out var zh) && !string.IsNullOrWhiteSpace(zh)) return zh;
        return map.Values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";
    }
}

/// <summary>狛荷屋 <c>data/home.json</c> 的根对象，只声明用得到的字段。</summary>
public sealed class KomaniyaHome
{
    [JsonPropertyName("versionMeta")] public KomaniyaVersionMeta? VersionMeta { get; set; }

    [JsonPropertyName("birthdays")] public List<KomaniyaBirthday>? Birthdays { get; set; }

    [JsonPropertyName("events")] public List<KomaniyaEvent>? Events { get; set; }
}

/// <summary>当前版本号与标题。</summary>
public sealed class KomaniyaVersionMeta
{
    [JsonPropertyName("version")] public string? Version { get; set; }

    [JsonPropertyName("title")] public Dictionary<string, string>? Title { get; set; }
}

/// <summary>角色生日（暂时只保留结构，界面还没用）。</summary>
public sealed class KomaniyaBirthday
{
    [JsonPropertyName("id")] public string? Id { get; set; }

    [JsonPropertyName("m")] public int Month { get; set; }

    [JsonPropertyName("d")] public int Day { get; set; }
}

/// <summary>一条卡池 / 活动 / 前瞻。</summary>
public sealed class KomaniyaEvent
{
    [JsonPropertyName("id")] public string? Id { get; set; }

    /// <summary>wish 为卡池，其余是活动。</summary>
    [JsonPropertyName("kind")] public string? Kind { get; set; }

    /// <summary>chronicled / flagship / tcg / quest / explore / stream，可为空。</summary>
    [JsonPropertyName("tag")] public string? Tag { get; set; }

    [JsonPropertyName("title")] public Dictionary<string, string>? Title { get; set; }

    [JsonPropertyName("sub")] public Dictionary<string, string>? Sub { get; set; }

    [JsonPropertyName("start")] public string? Start { get; set; }

    [JsonPropertyName("end")] public string? End { get; set; }

    /// <summary>UP 角色 ID。</summary>
    [JsonPropertyName("chars")] public List<string>? Chars { get; set; }

    /// <summary>UP 武器 ID。</summary>
    [JsonPropertyName("weapons")] public List<string>? Weapons { get; set; }
}

/// <summary>ID → 名字/星级 的精简索引，随程序打包。</summary>
public sealed class KomaniyaIndex
{
    [JsonPropertyName("chars")] public Dictionary<string, KomaniyaIndexEntry>? Chars { get; set; }

    [JsonPropertyName("weapons")] public Dictionary<string, KomaniyaIndexEntry>? Weapons { get; set; }

    public string? CharName(string id) => Chars is not null && Chars.TryGetValue(id, out var e) ? e.Name : null;

    public string? WeaponName(string id) => Weapons is not null && Weapons.TryGetValue(id, out var e) ? e.Name : null;

    public bool IsFiveStarChar(string id) =>
        Chars is not null && Chars.TryGetValue(id, out var e) && e.IsFiveStar;
}

/// <summary>索引里的一项。</summary>
public sealed class KomaniyaIndexEntry
{
    [JsonPropertyName("n")] public string? Name { get; set; }

    [JsonPropertyName("q")] public string? Quality { get; set; }

    [JsonPropertyName("e")] public string? Element { get; set; }

    public bool IsFiveStar => string.Equals(Quality, "QUALITY_ORANGE", StringComparison.Ordinal);
}
