using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterGenshinImpact.GameTask.StoryContainer;

/// <summary>
/// 页面保存的用户配置。与运行参数分开，避免把“继续/重置”这类一次性信号写进配置。
/// </summary>
public class StoryContainerConfig
{
    public string Mode { get; set; } = "classic";
    public List<string> PlanOn { get; set; } = [];
    public Dictionary<string, List<int>> PlanSkip { get; set; } = [];
    public List<string> ActPlan { get; set; } = [];
    /// <summary>主线幕是否按节点坐标自动跑图（安柏数据原本没有坐标，已用解包数据补过的节点才有 x/y）。</summary>
    public bool ActRunMove { get; set; } = true;
    public bool FollowQuestMarker { get; set; } = true;
    public string MoveMode { get; set; } = "run";
    public bool AllowTeleport { get; set; } = true;
    public bool AllowSwim { get; set; }
    public bool AllowFly { get; set; }
    public bool AllowClimb { get; set; }
    public bool RememberStuck { get; set; } = true;
    public int ArriveRadius { get; set; } = 25;
    public int Retry { get; set; } = 1;
    public int MaxSteps { get; set; }
    public bool DryRun { get; set; }
    public bool StrictArrive { get; set; } = true;
    public bool StopOnError { get; set; } = true;
    public string StoryFile { get; set; } = "story.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static StoryContainerConfig Load()
    {
        try
        {
            if (File.Exists(StoryContainerPaths.ConfigFile))
            {
                var cfg = JsonSerializer.Deserialize<StoryContainerConfig>(
                    File.ReadAllText(StoryContainerPaths.ConfigFile), Options);
                if (cfg is not null) return cfg;
            }
        }
        catch { /* 损坏的配置退回默认值 */ }
        return new StoryContainerConfig();
    }

    public void Save()
    {
        try
        {
            StoryContainerPaths.EnsureUserDir();
            File.WriteAllText(StoryContainerPaths.ConfigFile, JsonSerializer.Serialize(this, Options));
        }
        catch { /* 配置保存失败不阻断运行 */ }
    }

    public StoryContainerParam ToParam(bool actContinue = false, bool actReset = false,
        bool dryRunOverride = false, bool preflightOnly = false)
    {
        return new StoryContainerParam
        {
            Mode = Mode,
            PlanOn = [.. PlanOn],
            PlanSkip = new Dictionary<string, List<int>>(PlanSkip),
            ActPlan = [.. ActPlan],
            ActRunMove = ActRunMove,
            FollowQuestMarker = FollowQuestMarker,
            ActContinue = actContinue,
            ActReset = actReset,
            MoveMode = MoveMode,
            AllowTeleport = AllowTeleport,
            AllowSwim = AllowSwim,
            AllowFly = AllowFly,
            AllowClimb = AllowClimb,
            RememberStuck = RememberStuck,
            ArriveRadius = ArriveRadius,
            Retry = Retry,
            MaxSteps = MaxSteps,
            DryRun = DryRun || dryRunOverride,
            PreflightOnly = preflightOnly,
            StrictArrive = StrictArrive,
            StopOnError = StopOnError,
            StoryFile = string.IsNullOrWhiteSpace(StoryFile) ? "story.json" : StoryFile
        };
    }
}
