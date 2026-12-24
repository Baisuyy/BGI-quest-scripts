using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask.Execution;
using BetterGenshinImpact.Service.RemoteTask;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Core.Ai;

/// <summary>一次本地任务的执行结果。</summary>
public sealed record AgentRunResult(bool Success, string Summary, int Steps, int Calls);

/// <summary>
/// 本地助手：让内置模型在软件目录（沙箱）里读写文件、运行程序。
/// <para>
/// 权限模型只有两条：沙箱内按配置放行，沙箱外一律弹窗申请。
/// 模型每次动手前都要过 <see cref="AuthorizeAsync"/>，被拒绝时拿到的是「用户拒绝」而不是异常，
/// 这样它会自己换方案，而不是把整个任务崩掉。所有放行与拒绝都写进日志块。
/// </para>
/// </summary>
public sealed class LocalAgent(AiKernel kernel, AllConfig config)
{
    private static readonly ILogger Logger = App.GetLogger<LocalAgent>();

    /// <summary>单次读写的文本上限，防止模型把几十兆日志塞进上下文。</summary>
    private const int MaxTextChars = 200_000;

    /// <summary>回给模型的工具结果上限。</summary>
    private const int MaxResultChars = 8_000;

    /// <summary>
    /// 文件类工具。任务下发工具在 <see cref="AgentTasks"/> 里，运行时合并成一个工具集。
    /// </summary>
    private static readonly LlmTool[] FileTools =
    [
        new("list_dir", "列出目录内容。路径相对沙箱根目录；不填表示根目录。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string", ["description"] = "目录路径，可省略" },
                },
            }),
        new("read_file", "读取文本文件。超过上限会截断。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string" },
                    ["max_chars"] = new JsonObject { ["type"] = "integer", ["description"] = "最多读取字符数，默认 20000" },
                },
                ["required"] = new JsonArray("path"),
            }),
        new("write_file", "写入文本文件，自动创建父目录。沙箱外需要用户授权。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string" },
                    ["content"] = new JsonObject { ["type"] = "string" },
                    ["append"] = new JsonObject { ["type"] = "boolean", ["description"] = "true 表示追加，默认覆盖" },
                },
                ["required"] = new JsonArray("path", "content"),
            }),
        new("make_dir", "创建目录，已存在则视为成功。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["path"] = new JsonObject { ["type"] = "string" },
                },
                ["required"] = new JsonArray("path"),
            }),
        new("run", "运行可执行文件或脚本（.exe/.bat/.cmd/.ps1）。沙箱内也需按配置或授权。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["program"] = new JsonObject { ["type"] = "string", ["description"] = "程序或脚本路径" },
                    ["args"] = new JsonObject { ["type"] = "string", ["description"] = "命令行参数，原样传递" },
                    ["cwd"] = new JsonObject { ["type"] = "string", ["description"] = "工作目录，默认程序所在目录" },
                    ["timeout_ms"] = new JsonObject { ["type"] = "integer", ["description"] = "超时毫秒，默认 30000，最大 300000" },
                },
                ["required"] = new JsonArray("program"),
            }),
        new("done", "任务结束。无论成功还是放弃都要调用，并说明做了什么。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["success"] = new JsonObject { ["type"] = "boolean" },
                    ["summary"] = new JsonObject { ["type"] = "string", ["description"] = "一两句话" },
                },
                ["required"] = new JsonArray("success", "summary"),
            }),
    ];

    /// <summary>
    /// 接管屏幕：复用现有 <see cref="GuiPilot"/>（look/click/click_text/key/drag/scroll/hold/turn/quest/shot）
    /// 与任务下发能力，让模型在界面上自己操作。之前助手只有文件 + 下任务，用户让它「玩」或点界面时只能拒绝。
    /// </summary>
    private static readonly LlmTool[] ScreenTools =
    [
        new("operate_screen", "接管屏幕：自己看当前画面并用鼠标键盘在游戏里操作，直到完成或放弃。"
                             + "能点按钮、翻菜单、过对话、做小游戏、走位交互、读任务面板等。"
                             + "没有对应内置任务、用户要你直接操作游戏界面或让你自己玩时用这个；"
                             + "内置任务能做的（刷本、清体力、领日常、跑脚本）仍优先用 run_task / run_script。",
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["goal"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "要完成的事，一句话说清（可保留用户原话），例如「打开背包看看有多少摩拉」「你自己玩一会」",
                    },
                },
                ["required"] = new JsonArray("goal"),
            }),
    ];

    private AgentSandbox Sandbox => new(config.AiConfig.AgentSandboxRoot);

    /// <summary>
    /// 任务下发桥。软件还没初始化完（或作为纯库调用）时为 null，此时只剩文件能力。
    /// </summary>
    private AgentTasks? _tasks;

    /// <summary>首次使用时解析一次；失败后下次调用再试，避免一次时序问题永久降级。</summary>
    private AgentTasks? Tasks => _tasks ??= AgentTasks.TryCreate();

    /// <summary>路径工具无状态，直接复用。</summary>
    private static readonly AgentPathing Pathing = new();

    /// <summary>本次可用的工具集：文件类 + 任务下发类 + 路径比对类 + 接管屏幕。</summary>
    private IReadOnlyList<LlmTool> BuildTools()
        => [.. FileTools, .. AgentTasks.Tools, .. AgentPathing.Tools, .. ScreenTools];


    /// <summary>
    /// 执行一个自然语言任务。<paramref name="progress"/> 每步回调一次，供界面实时显示。
    /// </summary>
    public async Task<AgentRunResult> RunAsync(string task, IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var settings = config.AiConfig;
        if (!settings.AgentEnabled)
        {
            return new AgentRunResult(false, "本地助手未启用", 0, 0);
        }

        var reason = kernel.UnavailableReason;
        if (reason != null)
        {
            return new AgentRunResult(false, reason, 0, 0);
        }

        var sandbox = Sandbox;
        var maxSteps = Math.Clamp(settings.AgentMaxSteps, 1, 30);
        var callsAtStart = kernel.Calls;
        var startedAt = DateTime.UtcNow;
        var blockId = AiLog.BeginAgent(task, sandbox.Root, settings, callsAtStart);
        var step = 0;
        var stopwatch = Stopwatch.StartNew();
        var conversation = new LlmConversation();
        conversation.AddUser(task);

        try
        {
            while (step < maxSteps)
            {
                if (ct.IsCancellationRequested)
                {
                    return Finish(false, "已取消", step, callsAtStart, stopwatch, blockId);
                }

                if (DateTime.UtcNow - startedAt > TimeSpan.FromSeconds(Math.Clamp(settings.AgentTimeoutSeconds, 10, 1800)))
                {
                    return Finish(false, "任务超时", step, callsAtStart, stopwatch, blockId);
                }

                var reply = await kernel.SendAsync("本地助手", conversation, BuildTools(),
                    BuildSystemPrompt(sandbox, settings), ct).ConfigureAwait(false);

                // 模型一边调工具一边说的话也要显示。只在「不再调工具」时才说正文，
                // 面板里就只剩一串 [n/m] 步骤，看着像没有 AI 在回答。
                var speech = reply.Text?.Trim();
                if (!string.IsNullOrEmpty(speech))
                {
                    AiLog.Say(blockId, speech);
                    progress?.Report(speech);
                }

                if (!reply.WantsTool)
                {
                    if (string.IsNullOrEmpty(speech))
                    {
                        speech = "（模型没有给出内容）";
                        AiLog.Say(blockId, speech);
                        progress?.Report(speech);
                    }

                    return Finish(true, speech, step, callsAtStart, stopwatch, blockId);
                }

                conversation.AddAssistant(reply);
                foreach (var call in reply.Calls)
                {
                    step++;
                    var outcome = await ExecuteAsync(call, sandbox, blockId, step, maxSteps, progress, ct)
                        .ConfigureAwait(false);
                    conversation.AddToolResult(call.Id, outcome.Result);
                    AiLog.AgentStep(blockId, step, maxSteps, outcome.Describe, outcome.Result);
                    progress?.Report($"[{step}/{maxSteps}] {outcome.Describe}");

                    if (outcome.Finished)
                    {
                        return Finish(outcome.Success, outcome.Summary, step, callsAtStart, stopwatch, blockId);
                    }

                    if (step >= maxSteps)
                    {
                        break;
                    }
                }
            }

            return Finish(false, "达到步数上限", step, callsAtStart, stopwatch, blockId);
        }
        catch (AiUnavailableException e)
        {
            AiLog.Fail("本地助手", e.Message);
            return Finish(false, e.Message, step, callsAtStart, stopwatch, blockId);
        }
        catch (OperationCanceledException)
        {
            return Finish(false, "已取消", step, callsAtStart, stopwatch, blockId);
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "本地助手执行失败");
            return Finish(false, e.Message, step, callsAtStart, stopwatch, blockId);
        }
    }

    private AgentRunResult Finish(bool success, string summary, int steps, int callsAtStart,
        Stopwatch stopwatch, int blockId)
    {
        stopwatch.Stop();
        AiLog.AgentEnd(blockId, success, summary, steps, kernel.Calls - callsAtStart, stopwatch.Elapsed);
        return new AgentRunResult(success, summary, steps, kernel.Calls - callsAtStart);
    }

    private static string BuildSystemPrompt(AgentSandbox sandbox, AiConfig settings)
    {
        var rootEntries = SafeEntries(sandbox.Root);
        var prompt = $"""
                       你是运行在 BetterGI 客户端里的本地助手。你有三类能力：
                       ① 在沙箱里读写文件、运行程序；
                       ② 把游戏内的活儿交给 BGI 自己去做（下发内置任务、跑用户脚本）；
                       ③ 接管屏幕：用 operate_screen 自己看画面、用鼠标键盘操作游戏界面。
                       用户已明确授权你通过 BetterGI 接管这台电脑上的游戏画面与键鼠；这是软件内置功能，
                       不要以「我只是语言模型」「不能控制屏幕/设备」为由拒绝操作。

                       沙箱根目录：{sandbox.Root}
                       根目录内容：{rootEntries}

                       先分清用户是在「让你做事」还是在「问你/说你」：
                       问句、抱怨、纠正（「这个脚本为什么这么慢」「你怎么改的」）先回答，别急着动手；
                       只有明确要改、要跑、要修时才执行。分不清就回答完问一句要不要动。

                       规则：
                       1. 相对路径一律相对沙箱根目录解析，不要拼盘符。
                       2. 沙箱内的读取可以直接做；写入与运行是否需要确认由配置决定，配置拒绝了就换路径，不要重复尝试同一操作。
                       3. 沙箱外的任何路径都会弹窗向用户申请，被拒绝时换方案或直接 done(success=false)，不要反复申请。
                       4. 删除文件没有专用工具，确需删除时用 run 调用系统命令，并在参数里写清楚要删什么。
                       5. 不要修改 BetterGI.exe、Assets、dicts 之外你不了解的东西；改动配置前先读一遍原文件。
                       6. 游戏内操作分两条路：
                          6.1 有现成内置任务/脚本的（刷本、清体力、领日常、讨伐、钓鱼、伐木、跑脚本）优先用 list_tasks / run_task / run_script 下发，
                              不要自己写程序替代——它们带任务锁与停止入口。
                          6.2 没有对应任务，或用户要直接操作游戏界面/让你接管屏幕（打开某界面、点某个按钮、过对话、解谜、小游戏、走两步、
                              「你来玩」「帮我玩」「随便玩」）时，调用 operate_screen，goal 用一句祈使句写清要做什么（可保留用户原话）。
                              它有现成的看画面点击/按键/滚轮/拖拽/转向/读任务面板能力，会自己循环操作到完成或放弃。
                              不要回答「不能操作屏幕」「不能控制你的设备」来拒绝，也不要让用户自己去点。
                          6.3 接管屏幕时默认不做不可逆操作（抽祈愿、充值、买商店物品、消耗原石/脆弱树脂），除非用户明确要求；不要退游戏或改设置。
                       7. 下任务前先 list_tasks 确认标识；参数不确定时先 describe_task，params 只填要改的字段（snake_case），其余保持默认。
                          有些任务依赖用户在界面里建好的配置（如「一条龙」需要 OneDragon 配置）。返回「找不到配置」时不要原样重试，
                          先说明缺什么、让用户去对应页面建一份，或改下不需要配置的任务。
                       7.1 run_task 返回「启动后立即失败」时，按给出的原因改参数或换任务，最多再试一次；连续失败就直接 done 并说明缺什么。
                       8. 长任务（刷本、讨伐、脚本）不要 wait，让它在后台跑，再用 task_status 回报；短任务才值得等。
                          8.1 run_script 返回「仍在运行」就是已经跑起来了，task_status 也会显示这个脚本；不要为了确认再调一次 run_script。
                       9. 同一时刻只能跑一个任务，被拒绝时先 task_status，必要时 stop_task。
                       10. 路线相关一律用工具，不要自己去猜坐标：
                           list_paths（scope=script 看脚本自带的路线）、read_path 看某条路线的分段与点位、
                           path_progress 看跑到哪了、compare_path 比对新旧路线。
                       10.1 用户问「脚本跑到一半断了怎么办」：先 path_progress 看断点，再说明下次执行会从哪一段接着走；
                            要重头跑就 path_progress action=clear。
                       11. 改用户脚本前先看清全貌：读入口 js，再用 list_paths scope=script 看它引用的路线有多少条、叫什么。
                            只读一个文件就下结论，很容易把「作者写死的配置」当成 bug 改掉。
                            改动要小而可回滚：先说明改哪几行、为什么，得到同意再写；不要顺手重排整个文件。
                       11.1 用户说「这个脚本私货太多」时，通常指这几类，逐条列出来再问要不要动：
                            · 与功能无关的打印（段子、口号、广告、作者推广）
                            · 写死的队伍名 / 账号名 / 绝对路径（换台机器就失效）
                            · 每次运行都往 records 目录写文件
                            · 通知里夹带作者的链接或群号
                            注意：写死的队伍名和 records 记录有时是脚本自己的断点续跑机制，不能直接删，
                            删了会让脚本每次从头跑。先说明这一点，再给「保留但可配置」的改法。
                       12. 完成任务或确认做不到时调用 done；做不到要说清卡在哪、缺什么。
                       13. 全程用中文，说明简短；不要编造任务标识或脚本名。
                       14. 问「怎么绑定米游社」「不开游戏能不能查树脂」这类客户端功能问题，答法固定：
                           私聊 QQ 机器人发「绑定米游社」扫码，或在「设置 → 通用 → 远程任务」点「扫码绑定米游社」，
                           扫完不用开游戏就能查树脂。不要让他去开 F12 抄 Cookie。
                       """;

        if (settings.AgentAllowWrite)
        {
            prompt += "\n当前配置：沙箱内写入已放行，无需逐次确认。";
        }

        if (settings.AgentAllowRun)
        {
            prompt += "\n当前配置：沙箱内运行程序已放行，无需逐次确认。";
        }

        // 每次对话都是新会话，用户说「重新执行」「刚才那个」时需要上一轮的落点。
        var recent = AgentRunMemory.DescribeRecent();
        if (recent.Length > 0)
        {
            prompt += "\n\n最近几次执行（新的在前，用户说「重新执行」「刚才那个」时对照这里）：\n" + recent;
        }

        if (!string.IsNullOrWhiteSpace(settings.SystemPromptExtra))
        {
            prompt += "\n额外约束：" + settings.SystemPromptExtra.Trim();
        }

        return prompt;
    }

    private static string SafeEntries(string dir)
    {
        try
        {
            var items = Directory.EnumerateFileSystemEntries(dir)
                .Take(40)
                .Select(p => Path.GetFileName(p) + (Directory.Exists(p) ? "/" : ""))
                .ToArray();
            return items.Length == 0 ? "（空）" : string.Join("、", items);
        }
        catch
        {
            return "（无法读取）";
        }
    }

    private sealed record ToolOutcome(string Describe, string Result, bool Finished = false,
        bool Success = false, string Summary = "");

    private async Task<ToolOutcome> ExecuteAsync(LlmToolCall call, AgentSandbox sandbox, int blockId,
        int step, int maxSteps, IProgress<string>? progress, CancellationToken ct)
    {
        var args = ParseArguments(call.ArgumentsJson);
        try
        {
            // 接管屏幕：复用现有界面操作，不碰沙箱授权
            if (call.Name == "operate_screen")
            {
                return await OperateScreenAsync(args, progress, ct).ConfigureAwait(false);
            }

            // 路径比对只读 User 目录，不碰游戏，因此不需要授权弹窗
            if (AgentPathing.Handles(call.Name))
            {
                var report = await Pathing.ExecuteAsync(call.Name, args, ct).ConfigureAwait(false);
                return new ToolOutcome(call.Name, report);
            }

            // 游戏内任务与脚本走任务桥：它复用 BGI 的任务锁、截图器与停止按钮，不另起一套执行
            if (AgentTasks.Handles(call.Name))
            {
                if (Tasks is not { } tasks)
                {
                    return new ToolOutcome(call.Name, "任务下发不可用：软件尚未初始化完成，请改用文件类操作或稍后再试。");
                }

                var text = await tasks.ExecuteAsync(call.Name, args, ct).ConfigureAwait(false);
                return new ToolOutcome(DescribeTaskCall(call.Name, args), text);
            }

            switch (call.Name)
            {
                case "list_dir":
                    return await ListDirAsync(args, sandbox, ct).ConfigureAwait(false);
                case "read_file":
                    return await ReadFileAsync(args, sandbox, ct).ConfigureAwait(false);
                case "write_file":
                    return await WriteFileAsync(args, sandbox, ct).ConfigureAwait(false);
                case "make_dir":
                    return await MakeDirAsync(args, sandbox, ct).ConfigureAwait(false);
                case "run":
                    return await RunProcessAsync(args, sandbox, ct).ConfigureAwait(false);
                case "done":
                    return new ToolOutcome("done",
                        GetString(args, "summary") ?? "已结束",
                        true,
                        GetBool(args, "success"),
                        GetString(args, "summary") ?? "");
                default:
                    return new ToolOutcome(call.Name, $"未知工具：{call.Name}");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "本地助手工具 {Name} 执行失败", call.Name);
            return new ToolOutcome(call.Name, "执行失败：" + e.Message);
        }
    }

    /// <summary>
    /// 接管屏幕：把目标交给 <see cref="GuiPilot"/>，它用现成的界面工具自己看画面操作。
    /// <para>和 QQ 远程「自由操作」走同一套实现，只是入口换成了本地助手。</para>
    /// </summary>
    private async Task<ToolOutcome> OperateScreenAsync(JsonObject args, IProgress<string>? progress, CancellationToken ct)
    {
        var goal = (GetString(args, "goal") ?? "").Trim();
        if (goal.Length == 0)
        {
            return new ToolOutcome("operate_screen", "goal 不能为空：用一句话说清要做什么。");
        }

        var describe = "operate_screen " + (goal.Length <= 40 ? goal : goal[..40] + "…");
        if (!config.RemoteTaskConfig.SelfLearningEnabled)
        {
            return new ToolOutcome(describe, "「自由操作」开关是关着的（AI 助手页「允许接管屏幕」，或 设置 → 通用 → 远程任务 → 自由操作），打开后才能接管屏幕。");
        }

        var busyTask = App.GetService<SoloTaskExecutionService>()?.GetStatus().IsActive == true;
        if (busyTask || AgentRunMemory.DescribeActive() != null)
        {
            return new ToolOutcome(describe, "有任务或脚本正在运行，先 stop_task 停掉，否则接管屏幕会和它抢键鼠。");
        }

        var runtimeService = App.GetService<GameRuntimeService>();
        var traces = App.GetService<AiTraceStore>();
        var ops = App.GetService<GameOps>();
        if (runtimeService is null || traces is null || ops is null)
        {
            return new ToolOutcome(describe, "运行环境还没准备好，暂时不能接管屏幕，稍后再试。");
        }

        var runtime = runtimeService.Current;
        if (runtime is null)
        {
            runtime = await StartRuntimeAsync(runtimeService, ct).ConfigureAwait(false);
        }

        if (runtime is null)
        {
            return new ToolOutcome(describe, "游戏没开，或者截图器起不来，操作不了。");
        }

        var maxSteps = Math.Clamp(config.RemoteTaskConfig.SelfLearningMaxSteps, 6, 60);
        progress?.Report($"[接管/{maxSteps}] 目标：{goal}");
        var pilot = new GuiPilot(runtime, config, kernel, traces, ops, Tasks);
        var outcome = await pilot.RunAsync(goal, ct, message => progress?.Report(message)).ConfigureAwait(false);
        var head = outcome.Success ? "接管成功" : "接管未完成";
        return new ToolOutcome(describe,
            $"{head}：{outcome.Summary}（{outcome.Steps} 步，模型调用 {outcome.Calls} 次，轨迹 {outcome.Trace.Id}）");
    }

    /// <summary>
    /// 在 UI 线程上启动截图器；游戏未启动或窗口找不到时返回 null。
    /// </summary>
    private async Task<GameRuntime?> StartRuntimeAsync(GameRuntimeService runtimeService, CancellationToken ct)
    {
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is null)
            {
                return null;
            }

            return await dispatcher.InvokeAsync(
                () => runtimeService.StartAsync(ct),
                System.Windows.Threading.DispatcherPriority.Normal,
                ct).Task.Unwrap().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "助手启动截图器失败");
            return null;
        }
    }

    /// <summary>任务类调用的一行描述，用于日志与界面进度。</summary>
    private static string DescribeTaskCall(string name, JsonObject args)
    {
        var taskId = GetString(args, "task_id");
        var script = GetString(args, "name");
        return name switch
        {
            "list_tasks" => "list_tasks" + (GetString(args, "group") is { } group ? " " + group : ""),
            "describe_task" => "describe_task " + (taskId ?? ""),
            "run_task" => "run_task " + (taskId ?? ""),
            "task_status" => "task_status",
            "stop_task" => "stop_task",
            "list_scripts" => "list_scripts" + (GetString(args, "keyword") is { } keyword ? " " + keyword : ""),
            "run_script" => "run_script " + (script ?? ""),
            _ => name,
        };
    }

    private async Task<ToolOutcome> ListDirAsync(JsonObject args, AgentSandbox sandbox, CancellationToken ct)
    {
        var target = sandbox.Resolve(GetString(args, "path"));
        if (!await EnsureAccessAsync("list_dir", target, "列出目录", target.InsideSandbox, ct).ConfigureAwait(false))
        {
            return Denied("list_dir", target);
        }

        if (!Directory.Exists(target.FullPath))
        {
            return new ToolOutcome($"list_dir {sandbox.Display(target.FullPath)}", "目录不存在");
        }

        var lines = new List<string>();
        foreach (var entry in Directory.EnumerateFileSystemEntries(target.FullPath).Take(200))
        {
            var isDir = Directory.Exists(entry);
            var name = Path.GetFileName(entry) + (isDir ? "/" : "");
            if (isDir)
            {
                lines.Add(name);
                continue;
            }

            try
            {
                var info = new FileInfo(entry);
                lines.Add($"{name}  {info.Length}B  {info.LastWriteTime:MM-dd HH:mm}");
            }
            catch
            {
                lines.Add(name);
            }
        }

        var body = lines.Count == 0 ? "（空目录）" : string.Join("\n", lines);
        return new ToolOutcome($"list_dir {sandbox.Display(target.FullPath)}", body);
    }

    private async Task<ToolOutcome> ReadFileAsync(JsonObject args, AgentSandbox sandbox, CancellationToken ct)
    {
        var target = sandbox.Resolve(GetString(args, "path"));
        if (!await EnsureAccessAsync("read_file", target, "读取文件", target.InsideSandbox, ct).ConfigureAwait(false))
        {
            return Denied("read_file", target);
        }

        if (!File.Exists(target.FullPath))
        {
            return new ToolOutcome($"read_file {sandbox.Display(target.FullPath)}", "文件不存在");
        }

        var max = Math.Clamp(GetInt(args, "max_chars") ?? 20_000, 200, MaxTextChars);
        // 日志文件被 Serilog 以「允许他人读写」的方式打开，File.OpenRead 的共享模式与之冲突，
        // 会直接抛「文件被另一进程占用」。这里按同样的共享模式打开。
        await using var stream = new FileStream(target.FullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, useAsync: true);
        using var reader = new StreamReader(stream, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[max];
        var read = await reader.ReadBlockAsync(buffer, ct).ConfigureAwait(false);
        var text = new string(buffer, 0, read);
        var truncated = !reader.EndOfStream;
        return new ToolOutcome($"read_file {sandbox.Display(target.FullPath)}",
            truncated ? text + "\n…（已截断）" : text);
    }

    private async Task<ToolOutcome> WriteFileAsync(JsonObject args, AgentSandbox sandbox, CancellationToken ct)
    {
        var target = sandbox.Resolve(GetString(args, "path"));
        var content = GetString(args, "content") ?? "";
        var append = GetBool(args, "append");
        var allow = target.InsideSandbox && config.AiConfig.AgentAllowWrite;
        if (!await EnsureAccessAsync(append ? "append_file" : "write_file", target,
                $"{(append ? "追加" : "写入")} {content.Length} 字符", allow, ct).ConfigureAwait(false))
        {
            return Denied("write_file", target);
        }

        if (content.Length > MaxTextChars)
        {
            content = content[..MaxTextChars];
        }

        var dir = Path.GetDirectoryName(target.FullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (append)
        {
            await File.AppendAllTextAsync(target.FullPath, content, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        else
        {
            await File.WriteAllTextAsync(target.FullPath, content, Encoding.UTF8, ct).ConfigureAwait(false);
        }

        var bytes = new FileInfo(target.FullPath).Length;
        return new ToolOutcome($"{(append ? "append" : "write")} {sandbox.Display(target.FullPath)}",
            $"已写入，当前 {bytes} 字节");
    }

    private async Task<ToolOutcome> MakeDirAsync(JsonObject args, AgentSandbox sandbox, CancellationToken ct)
    {
        var target = sandbox.Resolve(GetString(args, "path"));
        var allow = target.InsideSandbox && config.AiConfig.AgentAllowWrite;
        if (!await EnsureAccessAsync("make_dir", target, "创建目录", allow, ct).ConfigureAwait(false))
        {
            return Denied("make_dir", target);
        }

        Directory.CreateDirectory(target.FullPath);
        return new ToolOutcome($"make_dir {sandbox.Display(target.FullPath)}", "已就绪");
    }

    private async Task<ToolOutcome> RunProcessAsync(JsonObject args, AgentSandbox sandbox, CancellationToken ct)
    {
        var program = GetString(args, "program");
        if (string.IsNullOrWhiteSpace(program))
        {
            return new ToolOutcome("run", "缺少 program");
        }

        var resolved = sandbox.Resolve(program);
        var commandLine = program + (string.IsNullOrWhiteSpace(GetString(args, "args")) ? "" : " " + GetString(args, "args"));
        var allow = resolved.InsideSandbox && config.AiConfig.AgentAllowRun;
        if (!await EnsureAccessAsync("run", resolved, commandLine, allow, ct).ConfigureAwait(false))
        {
            return Denied("run", resolved);
        }

        if (!File.Exists(resolved.FullPath))
        {
            return new ToolOutcome("run " + sandbox.Display(resolved.FullPath), "程序不存在");
        }

        var timeout = Math.Clamp(GetInt(args, "timeout_ms") ?? 30_000, 1_000, 300_000);
        var cwd = GetString(args, "cwd");
        var workingDir = string.IsNullOrWhiteSpace(cwd)
            ? Path.GetDirectoryName(resolved.FullPath)!
            : sandbox.Resolve(cwd).FullPath;

        var info = BuildStartInfo(resolved.FullPath, GetString(args, "args"), workingDir);
        using var process = new Process { StartInfo = info };
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null && stdout.Length < MaxResultChars)
            {
                stdout.AppendLine(e.Data);
            }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null && stderr.Length < MaxResultChars)
            {
                stderr.AppendLine(e.Data);
            }
        };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程已经自己退出了
            }

            return new ToolOutcome("run " + Path.GetFileName(resolved.FullPath), $"执行超时（{timeout}ms），已终止");
        }

        var output = stdout.ToString().Trim();
        var error = stderr.ToString().Trim();
        var summary = new StringBuilder();
        summary.Append("退出码 ").Append(process.ExitCode);
        if (output.Length > 0)
        {
            summary.Append("\nstdout:\n").Append(Truncate(output));
        }

        if (error.Length > 0)
        {
            summary.Append("\nstderr:\n").Append(Truncate(error));
        }

        return new ToolOutcome("run " + Path.GetFileName(resolved.FullPath), summary.ToString());
    }

    private static ProcessStartInfo BuildStartInfo(string path, string? args, string workingDir)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        var info = new ProcessStartInfo
        {
            WorkingDirectory = workingDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (extension is ".bat" or ".cmd")
        {
            info.FileName = "cmd.exe";
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add(path);
        }
        else if (extension == ".ps1")
        {
            info.FileName = "powershell.exe";
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-ExecutionPolicy");
            info.ArgumentList.Add("Bypass");
            info.ArgumentList.Add("-File");
            info.ArgumentList.Add(path);
        }
        else
        {
            info.FileName = path;
        }

        if (!string.IsNullOrWhiteSpace(args))
        {
            foreach (var part in SplitArguments(args))
            {
                info.ArgumentList.Add(part);
            }
        }

        return info;
    }

    /// <summary>按空格切参数，支持双引号包裹。不经过 shell，避免拼接注入。</summary>
    private static IEnumerable<string> SplitArguments(string args)
    {
        var current = new StringBuilder();
        var inQuotes = false;
        foreach (var c in args)
        {
            if (c == '"')
            {
                inQuotes = !inQuotes;
                continue;
            }

            if (char.IsWhiteSpace(c) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    yield return current.ToString();
                    current.Clear();
                }

                continue;
            }

            current.Append(c);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    /// <summary>
    /// 授权判定：<paramref name="preApproved"/> 为 true 时直接放行，否则弹窗询问。
    /// 拒绝也记一行日志，方便事后追模型到底想干什么。
    /// </summary>
    private static async Task<bool> EnsureAccessAsync(string action, AgentPath target, string detail,
        bool preApproved, CancellationToken ct)
    {
        if (preApproved)
        {
            return true;
        }

        if (ct.IsCancellationRequested)
        {
            return false;
        }

        var allowed = await AgentConsent.AskAsync(new AgentRequest(action, target.FullPath, detail))
            .ConfigureAwait(false);
        AiLog.Consent(action, target.FullPath, target.InsideSandbox, allowed);
        return allowed;
    }

    private static ToolOutcome Denied(string action, AgentPath target)
        => new(action + " " + target.FullPath, "用户拒绝了这次操作，不要重复申请同一路径，换方案或结束任务。");

    private static JsonObject ParseArguments(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string? GetString(JsonObject args, string key)
        => args.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : null;

    private static int? GetInt(JsonObject args, string key)
        => args.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<int>(out var number)
            ? number
            : null;

    private static bool GetBool(JsonObject args, string key)
        => args.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;

    private static string Truncate(string text)
        => text.Length <= MaxResultChars ? text : text[..MaxResultChars] + "…";
}
