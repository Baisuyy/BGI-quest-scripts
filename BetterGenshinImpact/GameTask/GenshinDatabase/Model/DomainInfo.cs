using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.GenshinDatabase.Model;

/// <summary>
/// 秘境数据库文件（domains.json）的根节点。
/// 数据由 tools/genshin-db/build_database.py 生成，来源为米游社观测枢与 BWiki。
/// </summary>
public sealed class DomainDatabaseFile
{
    public int SchemaVersion { get; set; }

    public string GeneratedAt { get; set; } = string.Empty;

    public List<DomainInfo> Domains { get; set; } = [];
}

/// <summary>
/// 单个秘境。字段名与 domains.json 一一对应，反序列化时忽略大小写。
/// </summary>
public sealed class DomainInfo
{
    public string Name { get; set; } = string.Empty;

    /// <summary>去掉“进入”“「」”等前缀后的名称，用于和任务配置里的秘境名对齐。</summary>
    public string NormalizedName { get; set; } = string.Empty;

    /// <summary>weekly / artifact / talent / weapon / character / quest / unknown。</summary>
    public string Type { get; set; } = "unknown";

    public string TypeText { get; set; } = string.Empty;

    public string Country { get; set; } = string.Empty;

    /// <summary>领取奖励消耗的原粹树脂；一次性秘境为 0。</summary>
    public int Resin { get; set; }

    public bool Coop { get; set; }

    public bool QuestOnly { get; set; }

    public bool Weekly { get; set; }

    /// <summary>周本的 BOSS 名；普通秘境为 null。</summary>
    public string? Boss { get; set; }

    /// <summary>override / bwiki；override 表示人工校正过 BWiki 的错标。</summary>
    public string? BossSource { get; set; }

    public string Entry { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>官方标注的推荐元素，如 ["冰","雷"]；周本经常为空。</summary>
    public List<string> RecommendedElements { get; set; } = [];

    /// <summary>由推荐元素两两组合得到的反应，如 ["超导"]。</summary>
    public List<string> RecommendedReactions { get; set; } = [];

    /// <summary>只有一个推荐元素时，可搭配的队友元素提示，如 ["超导（需雷）"]。</summary>
    public List<string> ReactionHints { get; set; } = [];

    /// <summary>首层地脉异常文本，没有则为 null。</summary>
    public string? LeyLineDisorder { get; set; }

    public List<DomainLevel> Levels { get; set; } = [];

    /// <summary>全部难度出现过的怪物名（去重）。</summary>
    public List<string> Monsters { get; set; } = [];

    /// <summary>全部难度掉落物（去重）。</summary>
    public List<string> Drops { get; set; } = [];

    public DomainSources Sources { get; set; } = new();
}

/// <summary>秘境的一个难度档。</summary>
public sealed class DomainLevel
{
    public int Index { get; set; }

    public string Name { get; set; } = string.Empty;

    public int AdventureRank { get; set; }

    public string LeyLineDisorder { get; set; } = string.Empty;

    public string ClearCondition { get; set; } = string.Empty;

    public List<DomainWave> Waves { get; set; } = [];

    public List<DomainDropGroup> Drops { get; set; } = [];

    public List<DomainReward> RegularRewards { get; set; } = [];
}

/// <summary>一波敌人。</summary>
public sealed class DomainWave
{
    public int Index { get; set; }

    public List<DomainMonster> Monsters { get; set; } = [];
}

public sealed class DomainMonster
{
    public string Name { get; set; } = string.Empty;

    public int Count { get; set; }
}

/// <summary>按星期开放的掉落组。weekdays 为空表示每天都掉。</summary>
public sealed class DomainDropGroup
{
    public List<int> Weekdays { get; set; } = [];

    public List<string> Items { get; set; } = [];
}

public sealed class DomainReward
{
    public string Name { get; set; } = string.Empty;

    public int Count { get; set; }
}

public sealed class DomainSources
{
    public long ObcContentId { get; set; }

    public string? Bwiki { get; set; }

    public bool BwikiMissing { get; set; }
}

/// <summary>周本数据库文件（weekly_bosses.json）。</summary>
public sealed class WeeklyBossDatabaseFile
{
    public int SchemaVersion { get; set; }

    public string GeneratedAt { get; set; } = string.Empty;

    public List<WeeklyBossInfo> Bosses { get; set; } = [];
}

/// <summary>单个周本。字段与 domains.json 的秘境条目基本一致，只是不带秘境来源筛选字段。</summary>
public sealed class WeeklyBossInfo
{
    public string Name { get; set; } = string.Empty;

    public string? Boss { get; set; }

    public string? BossSource { get; set; }

    public string Country { get; set; } = string.Empty;

    public int Resin { get; set; }

    public string Entry { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    public List<string> RecommendedElements { get; set; } = [];

    public List<string> RecommendedReactions { get; set; } = [];

    public List<string> ReactionHints { get; set; } = [];

    public List<DomainLevel> Levels { get; set; } = [];

    public List<string> Monsters { get; set; } = [];

    public List<string> Drops { get; set; } = [];

    public DomainSources Sources { get; set; } = new();
}
