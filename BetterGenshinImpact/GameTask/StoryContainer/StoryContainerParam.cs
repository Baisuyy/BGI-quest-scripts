using System.Collections.Generic;

namespace BetterGenshinImpact.GameTask.StoryContainer;

/// <summary>
/// 剧情容器运行参数。与独立任务参数体系一致，可被远程任务/任务计划序列化。
/// </summary>
public class StoryContainerParam
{
    /// <summary>运行模式：classic=经典脚本；act=主线幕（安柏计划数据）。</summary>
    public string Mode { get; set; } = "classic";

    /// <summary>经典模式勾选的剧情 id。</summary>
    public List<string> PlanOn { get; set; } = [];

    /// <summary>经典模式每条剧情要跳过的节点序号（0 基）。</summary>
    public Dictionary<string, List<int>> PlanSkip { get; set; } = [];

    /// <summary>主线幕模式勾选的幕 id，如 aq1001-1。</summary>
    public List<string> ActPlan { get; set; } = [];

    /// <summary>继续下一幕：确认上一幕完成/战斗解密已完成，从挂起点之后继续。</summary>
    public bool ActContinue { get; set; }

    /// <summary>从头开始：先清空主线进度。</summary>
    public bool ActReset { get; set; }

    /// <summary>主线幕跑图：安柏数据一般没有坐标，默认只记录目标描述。</summary>
    public bool ActRunMove { get; set; } = true;

    /// <summary>缺坐标的移动节点：跟随屏幕上的任务黄标指引走过去（按 V 导航 + 识别黄色任务追踪标）。</summary>
    public bool FollowQuestMarker { get; set; } = true;

    /// <summary>位移方式：run / walk / dash。</summary>
    public string MoveMode { get; set; } = "run";

    public bool AllowTeleport { get; set; } = true;

    /// <summary>是否允许游泳路段。默认禁止，避免体力耗尽溺水。</summary>
    public bool AllowSwim { get; set; }

    /// <summary>是否允许飞行/滑翔路段。默认禁止，避免从崖边摔死。</summary>
    public bool AllowFly { get; set; }

    /// <summary>是否允许攀爬路段。默认禁止，避免挂在崖壁卡死。</summary>
    public bool AllowClimb { get; set; }

    /// <summary>是否记住卡死点并在后续规划中绕开。</summary>
    public bool RememberStuck { get; set; } = true;

    public int StuckRadius { get; set; } = 10;

    public double MaxWalkEdge { get; set; } = 100;

    public double PathGap { get; set; } = 8;

    public double OffNetTail { get; set; } = 8;

    public int LegMeters { get; set; } = 60;

    public int MoveTimeoutSec { get; set; } = 600;

    public int ArriveRadius { get; set; } = 25;

    public int Retry { get; set; } = 1;

    public int MaxSteps { get; set; }

    public bool DryRun { get; set; }

    public bool PreflightOnly { get; set; }

    public bool StrictArrive { get; set; } = true;

    public bool StopOnError { get; set; } = true;

    /// <summary>经典模式未勾选任何剧情时使用的兜底单剧本文件。</summary>
    public string StoryFile { get; set; } = "story.json";

    /// <summary>单节点模式（Mode=node）：要执行的脚本 id 或安柏幕 id。</summary>
    public string NodeId { get; set; } = "";

    /// <summary>单节点模式：起始步骤序号（0 基）。</summary>
    public int NodeStart { get; set; }

    /// <summary>单节点模式：结束步骤序号（含，-1 表示到脚本末尾）。</summary>
    public int NodeEnd { get; set; } = -1;
}
