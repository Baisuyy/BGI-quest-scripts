using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.Core.ResinBoard;

/// <summary>可刷内容：秘境、周本、首领、地脉花。</summary>
public sealed class ResinTarget
{
    /// <summary>唯一键，形如 <c>artifact:临瀑之城</c>、<c>boss:急冻树</c>。</summary>
    public string Id { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>artifact / talent / weapon / leyline / weekly / boss。</summary>
    public string Category { get; set; } = "";

    /// <summary>分类的中文名，直接用来显示，省得前端再映射一遍。</summary>
    public string CategoryText { get; set; } = "";

    /// <summary>单次消耗的原粹点。</summary>
    public int Resin { get; set; }

    public string Country { get; set; } = "";

    /// <summary>周本的 BOSS 名，其余为空。</summary>
    public string Boss { get; set; } = "";

    /// <summary>补充说明，例如「每周前 3 次 30 体」。</summary>
    public string Note { get; set; } = "";

    public bool IsWeekly => Category == "weekly";
}

/// <summary>计划里的一行：刷什么、刷几次、用哪支队。</summary>
public sealed class ResinPlanEntry
{
    public string TargetId { get; set; } = "";

    public int Count { get; set; } = 1;

    /// <summary>指定队伍名，留空表示用当前队伍。</summary>
    public string PartyName { get; set; } = "";
}

/// <summary>一支队伍：名字 + 队伍里的角色。角色名来自游戏内队伍界面。</summary>
public sealed class PartyInfo
{
    public string Name { get; set; } = "";

    public List<string> Members { get; set; } = [];

    /// <summary>「雷电将军 / 夜兰 / 班尼特 / 钟离」这样一行显示。</summary>
    public string MemberText => Members.Count == 0 ? "未记录角色" : string.Join(" / ", Members);
}

/// <summary>落盘状态：树脂快照、计划、配队名单。</summary>
public sealed class ResinBoardState
{
    public int SchemaVersion { get; set; } = 1;

    public DateTimeOffset? SavedAt { get; set; }

    /// <summary>最后一次看到的原粹树脂。</summary>
    public int OriginalResin { get; set; }

    public int CondensedResin { get; set; }

    /// <summary>树脂读数的时间，用来按 8 分钟一点推算现在有多少。</summary>
    public DateTimeOffset? ResinReadAt { get; set; }

    public List<ResinPlanEntry> Entries { get; set; } = [];

    public List<PartyInfo> Parties { get; set; } = [];

    /// <summary>
    ///     副本 → 队伍 的默认映射，键是 <see cref="ResinTarget.Id" />，值是队伍名（空串表示跟随当前队伍）。
    ///     <para>只影响「加入计划时自动带出的队伍」，不改任何执行逻辑。</para>
    /// </summary>
    public Dictionary<string, string> PartyMap { get; set; } = [];

    /// <summary>取某个副本的默认队伍；没设过返回空串。</summary>
    public string MapParty(string targetId)
        => PartyMap.TryGetValue(targetId, out var name) ? name : "";

    /// <summary>按 8 分钟回 1 点，从上次读数推算到现在的原粹（不超过 200）。</summary>
    public int EstimateOriginalAt(DateTimeOffset now)
    {
        if (ResinReadAt is null) return OriginalResin;

        var minutes = Math.Max(0, (now - ResinReadAt.Value).TotalMinutes);
        var gained = (int)(minutes / 8);
        return Math.Min(200, OriginalResin + gained);
    }

    /// <summary>距离回满 200 还需要多久；已经满了返回 <see cref="TimeSpan.Zero" />。</summary>
    public TimeSpan TimeToFull(DateTimeOffset now)
    {
        var current = EstimateOriginalAt(now);
        if (current >= 200) return TimeSpan.Zero;
        return TimeSpan.FromMinutes((200 - current) * 8);
    }
}

/// <summary>计划合计。</summary>
public sealed record ResinBoardSummary(
    int TotalPoints,
    int TotalRuns,
    int AvailablePoints,
    int GapPoints,
    TimeSpan RecoverTime,
    int CondensedToCraft)
{
    public bool Covered => GapPoints <= 0;
}

public static class ResinBoardCalculator
{
    /// <summary>一点树脂 8 分钟。</summary>
    public const int MinutesPerPoint = 8;

    /// <summary>一个浓缩折算 60 点。</summary>
    public const int PointsPerCondensed = 60;

    /// <summary>合成一个浓缩要 40 点原粹。</summary>
    public const int OriginalPerCondensed = 40;

    public static ResinBoardSummary Summarize(
        IEnumerable<(ResinTarget Target, int Count)> items,
        int originalResin,
        int condensedResin)
    {
        var runs = 0;
        var points = 0;
        foreach (var (target, count) in items)
        {
            if (count <= 0) continue;
            runs += count;
            points += count * target.Resin;
        }

        var available = Math.Max(0, originalResin) + Math.Max(0, condensedResin) * PointsPerCondensed;
        var gap = Math.Max(0, points - available);

        // 缺口要么等自然回复，要么合成浓缩顶上；两种都给出，用户自己挑
        var recover = TimeSpan.FromMinutes((long)gap * MinutesPerPoint);
        var craft = gap == 0 ? 0 : (int)Math.Ceiling(gap / (double)PointsPerCondensed);

        return new ResinBoardSummary(points, runs, available, gap, recover, craft);
    }
}

/// <summary>读写 <c>User/ResinPlanner/plan.json</c>。</summary>
public sealed class ResinBoardStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly Lazy<ResinBoardStore> LazyInstance = new(() => new ResinBoardStore());

    public static ResinBoardStore Instance => LazyInstance.Value;

    private readonly object _gate = new();

    private static string Root => Path.Combine(Global.StartUpPath, "User", "ResinPlanner");

    private static string FilePath => Path.Combine(Root, "plan.json");

    public ResinBoardState Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(FilePath)) return new ResinBoardState();
                var json = File.ReadAllText(FilePath);
                return JsonSerializer.Deserialize<ResinBoardState>(json, Options) ?? new ResinBoardState();
            }
            catch
            {
                // 文件坏了就当没有，别让页面起不来
                return new ResinBoardState();
            }
        }
    }

    public void Save(ResinBoardState state)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Root);
                state.SavedAt = DateTimeOffset.Now;
                File.WriteAllText(FilePath, JsonSerializer.Serialize(state, Options));
            }
            catch
            {
                // 存盘失败只影响下次打开，不影响当前页面
            }
        }
    }

    /// <summary>删掉计划里已经不存在的项目（数据重建后 jd 变了会留下孤儿行）。</summary>
    public static void Prune(ResinBoardState state, IReadOnlyCollection<ResinTarget> catalog)
    {
        var ids = catalog.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
        state.Entries.RemoveAll(e => !ids.Contains(e.TargetId));
    }
}

/// <summary>体力计划的内容清单，读 <c>GameTask/GenshinDatabase/Assets/resin_targets.json</c>。</summary>
public sealed class ResinTargetCatalog
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly Lazy<ResinTargetCatalog> LazyInstance = new(() => new ResinTargetCatalog());

    public static ResinTargetCatalog Instance => LazyInstance.Value;

    private readonly Lazy<IReadOnlyList<ResinTarget>> _targets;

    private ResinTargetCatalog()
    {
        _targets = new Lazy<IReadOnlyList<ResinTarget>>(LoadTargets);
    }

    public IReadOnlyList<ResinTarget> All => _targets.Value;

    /// <summary>加载失败时的原因，界面上直接显示，不用猜。</summary>
    public string? LoadError { get; private set; }

    public ResinTarget? Find(string id)
        => All.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.Ordinal));

    public IReadOnlyList<ResinTarget> ByCategory(string? category)
        => string.IsNullOrEmpty(category)
            ? All
            : All.Where(t => t.Category == category).ToList();

    /// <summary>按名字、分类中文名、国家、BOSS 名做包含匹配，忽略大小写。</summary>
    public IReadOnlyList<ResinTarget> Search(string? keyword, string? category)
    {
        var items = ByCategory(category);
        if (string.IsNullOrWhiteSpace(keyword)) return items;

        var k = keyword.Trim();
        return items.Where(t =>
                t.Name.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                t.CategoryText.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                t.Country.Contains(k, StringComparison.OrdinalIgnoreCase) ||
                t.Boss.Contains(k, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private IReadOnlyList<ResinTarget> LoadTargets()
    {
        try
        {
            var path = Path.Combine(Global.StartUpPath, "GameTask", "GenshinDatabase", "Assets", "resin_targets.json");
            if (!File.Exists(path))
            {
                LoadError = "缺少 resin_targets.json，请重新生成内置数据";
                return [];
            }

            var data = JsonSerializer.Deserialize<ResinTargetFile>(File.ReadAllText(path), Options);
            if (data?.Targets is null || data.Targets.Count == 0)
            {
                LoadError = "resin_targets.json 里没有内容";
                return [];
            }

            return data.Targets;
        }
        catch (Exception e)
        {
            LoadError = $"读取失败：{e.Message}";
            return [];
        }
    }

    private sealed class ResinTargetFile
    {
        public List<ResinTarget> Targets { get; set; } = [];
    }
}
