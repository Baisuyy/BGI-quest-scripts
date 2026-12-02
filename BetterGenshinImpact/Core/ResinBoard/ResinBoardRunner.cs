using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoBoss;
using BetterGenshinImpact.GameTask.AutoDomain;
using BetterGenshinImpact.GameTask.AutoLeyLineOutcrop;
using BetterGenshinImpact.GameTask.Common.Resin;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using Serilog;

namespace BetterGenshinImpact.Core.ResinBoard;

/// <summary>计划里一行的执行结果。</summary>
/// <param name="Name">副本 / 首领名。</param>
/// <param name="Party">这一行指定的队伍，空串表示跟随当前队伍。</param>
/// <param name="Count">计划次数。</param>
/// <param name="Points">这一行计划消耗的树脂点数，成功后按它扣减看板读数。</param>
/// <param name="Message">结果摘要或失败原因。</param>
/// <param name="Succeeded">成功 true、失败 false、跳过（如周本）为 null。</param>
public sealed record ResinRunLine(string Name, string Party, int Count, int Points, string Message, bool? Succeeded);

/// <summary>
///     把看板里的计划行翻译成游戏任务，按顺序执行。
///     <para>
///         秘境走 <see cref="AutoDomainTask" />（按副本名传送、进本、领奖），首领走 <see cref="AutoBossTask" />，
///         地脉花走 <see cref="AutoLeyLineOutcropTask" />。三个任务本身都支持按名字切队伍，
///         所以队伍跟着行一起传下去，中途不需要单独调 <c>SwitchPartyTask</c>。
///     </para>
///     <para>周本（征讨领域）目前没有可复用的自动任务，明确跳过并提示手动，不假装能打。</para>
/// </summary>
public sealed class ResinBoardRunner
{
    private readonly AllConfig _config;
    private readonly GameRuntime _runtime;

    /// <summary>创建执行器。</summary>
    /// <param name="runtime">本次运行环境。</param>
    /// <param name="config">配置根。</param>
    public ResinBoardRunner(GameRuntime runtime, AllConfig config)
    {
        _runtime = runtime;
        _config = config;
    }

    /// <summary>
    ///     按顺序执行计划行。单行失败不影响后续行，取消时直接向外抛。
    /// </summary>
    /// <param name="entries">计划行（已按用户排序）。</param>
    /// <param name="resolve">按 Id 找回内容，数据重建后找不到的会被跳过。</param>
    /// <param name="report">每行结束后的回调，供界面实时刷新。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>逐行结果。</returns>
    public async Task<IReadOnlyList<ResinRunLine>> RunAsync(
        IReadOnlyList<ResinPlanEntry> entries,
        Func<string, ResinTarget?> resolve,
        Action<ResinRunLine>? report,
        CancellationToken ct)
    {
        var lines = new List<ResinRunLine>();

        foreach (var entry in entries)
        {
            ct.ThrowIfCancellationRequested();

            var target = resolve(entry.TargetId);
            if (target is null)
            {
                continue;
            }

            ResinRunLine line;
            try
            {
                line = target.Category switch
                {
                    "artifact" or "talent" or "weapon" => await RunDomainAsync(target, entry, ct),
                    "boss" => await RunBossAsync(target, entry, ct),
                    "leyline" => await RunLeylineAsync(target, entry, ct),
                    _ => new ResinRunLine(target.Name, entry.PartyName, entry.Count, target.Resin * entry.Count,
                        "周本暂时只能手动打：自动流程还没接征讨领域", null)
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception e)
            {
                Log.Warning(e, "体力计划：{Name} 执行失败", target.Name);
                line = new ResinRunLine(target.Name, entry.PartyName, entry.Count, target.Resin * entry.Count,
                    e.Message, false);
            }

            lines.Add(line);
            report?.Invoke(line);
        }

        return lines;
    }

    /// <summary>秘境：按副本名传送、进本、打完领奖 count 次。</summary>
    private async Task<ResinRunLine> RunDomainAsync(ResinTarget target, ResinPlanEntry entry, CancellationToken ct)
    {
        var param = new AutoDomainParam
        {
            DomainName = target.Name,
            PartyName = entry.PartyName,
            ResinUsage = BuildUsage(entry.Count)
        };

        var result = await new AutoDomainTask(_runtime, _config).RunAsync(param, ct);
        return new ResinRunLine(target.Name, entry.PartyName, entry.Count, target.Resin * entry.Count,
            string.IsNullOrEmpty(result.Message) ? Describe(result.Kind) : result.Message,
            result.Kind == SoloTaskResultKind.Succeeded);
    }

    /// <summary>首领：按 BOSS 名传送、打完领奖 count 次。</summary>
    private async Task<ResinRunLine> RunBossAsync(ResinTarget target, ResinPlanEntry entry, CancellationToken ct)
    {
        var param = new AutoBossParam
        {
            BossName = target.Name,
            TeamName = entry.PartyName,
            ResinUsage = BuildUsage(entry.Count)
        };

        var result = await new AutoBossTask(_runtime, _config).RunAsync(param, ct);
        return new ResinRunLine(target.Name, entry.PartyName, entry.Count, target.Resin * entry.Count,
            string.IsNullOrEmpty(result.Message) ? Describe(result.Kind) : result.Message,
            result.Kind == SoloTaskResultKind.Succeeded);
    }

    /// <summary>地脉花：启示 / 藏金按名字判断，国家沿用自动地脉花的配置。</summary>
    private async Task<ResinRunLine> RunLeylineAsync(ResinTarget target, ResinPlanEntry entry, CancellationToken ct)
    {
        var country = _config.AutoLeyLineOutcropConfig.Country;
        var param = new AutoLeyLineOutcropParam
        {
            LeyLineOutcropType = target.Name.Contains("藏金", StringComparison.Ordinal) ? "藏金之花" : "启示之花",
            Team = entry.PartyName,
            Country = string.IsNullOrWhiteSpace(country) ? "蒙德" : country
        };

        var result = await new AutoLeyLineOutcropTask(_runtime, _config).RunAsync(param, ct);
        return new ResinRunLine(target.Name, entry.PartyName, entry.Count, target.Resin * entry.Count,
            string.IsNullOrEmpty(result.Message) ? Describe(result.Kind) : result.Message,
            result.Kind == SoloTaskResultKind.Succeeded);
    }

    /// <summary>把「这次打几次」翻译成统一树脂设置：只限制次数，原粹和浓缩都允许。</summary>
    private static ResinUsage BuildUsage(int count) => new()
    {
        Mode = ResinUsageMode.RunCount,
        RunCount = Math.Max(1, count)
    };

    private static string Describe(SoloTaskResultKind kind) => kind switch
    {
        SoloTaskResultKind.Succeeded => "完成",
        SoloTaskResultKind.Failed => "失败",
        _ => kind.ToString()
    };
}
