using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.GenshinDatabase.Model;

namespace BetterGenshinImpact.GameTask.GenshinDatabase;

/// <summary>
/// 秘境 / 周本静态数据库。数据由 tools/genshin-db/build_database.py 生成，
/// 随程序打包在 GameTask\GenshinDatabase\Assets 下，只读、懒加载。
/// </summary>
public static class GenshinDatabase
{
    private const string DomainsJsonPath = @"GameTask\GenshinDatabase\Assets\domains.json";
    private const string WeeklyBossesJsonPath = @"GameTask\GenshinDatabase\Assets\weekly_bosses.json";

    private static readonly Lazy<Snapshot> Lazy = new(Load, true);

    /// <summary>加载失败原因；成功时为 null。</summary>
    public static string? LoadError => Lazy.Value.Error;

    public static IReadOnlyList<DomainInfo> Domains => Lazy.Value.Domains;

    public static IReadOnlyList<WeeklyBossInfo> WeeklyBosses => Lazy.Value.WeeklyBosses;

    public static DateTimeOffset? GeneratedAt => Lazy.Value.GeneratedAt;

    /// <summary>按名称查秘境。允许“进入「黄金屋」”与“黄金屋”这类写法互相命中。</summary>
    public static DomainInfo? FindDomain(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var snapshot = Lazy.Value;
        if (snapshot.ByExactName.TryGetValue(name.Trim(), out var exact))
        {
            return exact;
        }

        return snapshot.ByNormalizedName.TryGetValue(NormalizeName(name), out var normalized) ? normalized : null;
    }

    public static bool TryGetDomain(string? name, out DomainInfo domain)
    {
        var found = FindDomain(name);
        domain = found!;
        return found is not null;
    }

    /// <summary>按类型筛选：weekly / artifact / talent / weapon / character / quest。</summary>
    public static IReadOnlyList<DomainInfo> GetDomainsByType(string type)
    {
        return Lazy.Value.Domains.Where(d => string.Equals(d.Type, type, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>按推荐元素筛选。传入“冰”或“冰元素”都可以。</summary>
    public static IReadOnlyList<DomainInfo> GetDomainsByElement(string element)
    {
        var e = element.Replace("元素", string.Empty).Trim();
        return Lazy.Value.Domains.Where(d => d.RecommendedElements.Contains(e)).ToList();
    }

    public static WeeklyBossInfo? FindWeeklyBoss(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var key = NormalizeName(name);
        return Lazy.Value.WeeklyBosses.FirstOrDefault(b =>
            string.Equals(b.Name, name.Trim(), StringComparison.Ordinal) || NormalizeName(b.Name) == key);
    }

    /// <summary>
    /// 生成给界面/日志看的一句话推荐，例如“推荐元素：冰 + 雷 → 超导”。
    /// 数据不足时返回 null，调用方不要自己编元素。
    /// </summary>
    public static string? DescribeRecommendation(DomainInfo domain)
    {
        var elements = domain.RecommendedElements;
        if (elements.Count == 0)
        {
            return null;
        }

        var head = "推荐元素：" + string.Join(" + ", elements);
        if (domain.RecommendedReactions.Count > 0)
        {
            head += " → " + string.Join("、", domain.RecommendedReactions);
        }
        else if (domain.ReactionHints.Count > 0)
        {
            head += "（可搭配：" + string.Join("、", domain.ReactionHints) + "）";
        }

        return head;
    }

    /// <summary>去掉“进入”、“「」”、间隔号与空白，用于跨数据源对齐秘境名。</summary>
    public static string NormalizeName(string name)
    {
        return name
            .Replace("进入", string.Empty)
            .Replace("「", string.Empty)
            .Replace("」", string.Empty)
            .Replace("·", string.Empty)
            .Replace("：", string.Empty)
            .Replace(" ", string.Empty)
            .Trim();
    }

    private static Snapshot Load()
    {
        var snapshot = new Snapshot();
        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            var domainsPath = Global.Absolute(DomainsJsonPath);
            if (!File.Exists(domainsPath))
            {
                snapshot.Error = $"秘境数据库不存在：{domainsPath}";
                return snapshot;
            }

            var domainFile = JsonSerializer.Deserialize<DomainDatabaseFile>(File.ReadAllText(domainsPath), options);
            if (domainFile?.Domains is { Count: > 0 })
            {
                snapshot.Domains = domainFile.Domains;
                snapshot.ByExactName = domainFile.Domains
                    .GroupBy(d => d.Name)
                    .ToDictionary(g => g.Key, g => g.First());
                snapshot.ByNormalizedName = domainFile.Domains
                    .GroupBy(d => string.IsNullOrEmpty(d.NormalizedName) ? NormalizeName(d.Name) : d.NormalizedName)
                    .ToDictionary(g => g.Key, g => g.First());
                snapshot.GeneratedAt = ParseTime(domainFile.GeneratedAt);
            }

            var weeklyPath = Global.Absolute(WeeklyBossesJsonPath);
            if (File.Exists(weeklyPath))
            {
                var weeklyFile = JsonSerializer.Deserialize<WeeklyBossDatabaseFile>(File.ReadAllText(weeklyPath), options);
                if (weeklyFile?.Bosses is { Count: > 0 })
                {
                    snapshot.WeeklyBosses = weeklyFile.Bosses;
                }
            }
        }
        catch (Exception e)
        {
            snapshot.Error = $"读取秘境数据库失败：{e.Message}";
        }

        return snapshot;
    }

    private static DateTimeOffset? ParseTime(string value)
    {
        return DateTimeOffset.TryParse(value, out var time) ? time : null;
    }

    private sealed class Snapshot
    {
        public IReadOnlyList<DomainInfo> Domains { get; set; } = [];

        public IReadOnlyList<WeeklyBossInfo> WeeklyBosses { get; set; } = [];

        public Dictionary<string, DomainInfo> ByExactName { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, DomainInfo> ByNormalizedName { get; set; } = new(StringComparer.Ordinal);

        public DateTimeOffset? GeneratedAt { get; set; }

        public string? Error { get; set; }
    }
}
