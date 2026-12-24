using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;

namespace BetterGenshinImpact.GameTask.StoryContainer;

/// <summary>
/// 剧情容器：BetterGI 内置模块，按经典剧情或安柏主线幕自动跑图、对话与等待。
/// </summary>
[SoloTaskInfo(TaskId, "剧情容器",
    Description = "按勾选的剧情/主线幕自动传送、跑图、选对话选项并校验到位；防摔死、防卡死、防溺水。",
    Group = "工具", Order = 430, Scopes = SoloTaskScopes.Standalone)]
public sealed class StoryContainerTask : ISoloTask<StoryContainerParam, NoData>
{
    public const string TaskId = "story_container";

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;

    public StoryContainerTask(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime;
        _config = config;
    }

    public async Task<SoloTaskResult<NoData>> RunAsync(StoryContainerParam param, CancellationToken ct)
    {
        var engine = new StoryContainerEngine(_runtime, _config, param ?? new StoryContainerParam(), ct);
        return await engine.RunAsync();
    }
}
