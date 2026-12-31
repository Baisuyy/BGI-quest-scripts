using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service.ExternalAccess.Logging;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.ViewModel.Pages;
using Serilog;
using Serilog.Events;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// 手机命令白名单处理：list_tasks / start_task / stop_task / get_status / get_logs / stream_logs。
/// 只放行明确列出的动作，不透传任意键鼠。
/// </summary>
public sealed class RemoteCommandHandler
{
    private static readonly ILogger Logger = Log.ForContext<RemoteCommandHandler>();

    private readonly RemoteAccessService _service;
    private readonly IScriptService _scriptService;
    private readonly TaskStopService _taskStopService;
    private readonly ExternalLogHub _logHub;

    private ExternalLogSubscription? _logSubscription;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    private static string ScriptGroupFolder => Global.Absolute(@"User\ScriptGroup");

    public RemoteCommandHandler(RemoteAccessService service, IScriptService scriptService,
        TaskStopService taskStopService, ExternalLogHub logHub)
    {
        _service = service;
        _scriptService = scriptService;
        _taskStopService = taskStopService;
        _logHub = logHub;
    }

    /// <summary>
    /// 处理一条 cmd 消息并回 cmd_result。未知动作返回错误。
    /// </summary>
    public void Handle(JsonElement msg)
    {
        var id = msg.GetPropertyOrNull("id")?.GetInt32() ?? 0;
        var action = msg.GetPropertyOrNull("action")?.GetString() ?? string.Empty;
        _ = Task.Run(async () =>
        {
            object? data = null;
            bool ok = true;
            string? error = null;
            try
            {
                data = action switch
                {
                    "list_tasks" => ListTasks(),
                    "start_task" => await StartTaskAsync(msg),
                    "stop_task" => StopTask(),
                    "get_status" => GetStatus(),
                    "get_logs" => GetLogs(msg),
                    "stream_logs" => StreamLogs(msg),
                    _ => throw new InvalidOperationException("unknown_action"),
                };
            }
            catch (Exception ex)
            {
                ok = false;
                error = ex.Message == "unknown_action" ? "unknown_action" : ex.Message;
                if (error != "unknown_action")
                {
                    Logger.Warning(ex, "远程命令 {Action} 执行失败", action);
                }
            }

            await _service.SendSignalAsync(new
            {
                type = "cmd_result",
                id,
                ok,
                data,
                error,
            });
        });
    }

    private static object ListTasks()
    {
        var tasks = new List<object>();
        if (Directory.Exists(ScriptGroupFolder))
        {
            foreach (var file in Directory.GetFiles(ScriptGroupFolder, "*.json"))
            {
                try
                {
                    var group = ScriptGroup.FromJson(File.ReadAllText(file));
                    tasks.Add(new
                    {
                        name = group.Name,
                        projects = group.Projects.Count,
                    });
                }
                catch
                {
                    tasks.Add(new { name = Path.GetFileNameWithoutExtension(file), projects = 0 });
                }
            }
        }

        return new { tasks };
    }

    private async Task<object> StartTaskAsync(JsonElement msg)
    {
        var name = msg.GetPropertyOrNull("params")?.GetPropertyOrNull("name")?.GetString();
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new InvalidOperationException("缺少任务名");
        }

        if (!_runLock.Wait(0))
        {
            throw new InvalidOperationException("已有任务在运行");
        }

        try
        {
            var filePath = Path.Combine(ScriptGroupFolder, $"{name}.json");
            if (!File.Exists(filePath))
            {
                throw new InvalidOperationException("没有这个配置组");
            }

            var group = ScriptGroup.FromJson(File.ReadAllText(filePath));
            _ = Task.Run(async () =>
            {
                try
                {
                    await new TaskRunner().RunThreadAsync((runtime, ct) =>
                        _scriptService.RunMulti(runtime, ScriptControlViewModel.GetNextProjects(group), group.Name, ct));
                }
                catch (Exception ex)
                {
                    Logger.Warning(ex, "远程启动配置组 {Name} 异常", name);
                }
                finally
                {
                    _runLock.Release();
                }
            });

            return new { started = true, name };
        }
        catch
        {
            _runLock.Release();
            throw;
        }
    }

    private object StopTask()
    {
        _taskStopService.StopAll(TaskStopReason.UserRequested);
        return new { stopped = true };
    }

    private object GetStatus()
    {
        var runtime = App.GetService<GameRuntimeService>()?.Current;
        return new
        {
            game_running = runtime != null,
            task_running = !_runLock.CurrentCount.Equals(1),
            streaming = _service.IsStreaming,
            device_id = _service.DeviceId,
        };
    }

    private object GetLogs(JsonElement msg)
    {
        var maxLines = msg.GetPropertyOrNull("params")?.GetPropertyOrNull("max_lines")?.GetInt32() ?? 200;
        maxLines = Math.Clamp(maxLines, 1, 1000);
        var events = _logHub.GetRecent(maxLines);
        return new
        {
            lines = events.Select(e => $"[{e.TimestampUtc.ToLocalTime():HH:mm:ss.fff}] [{e.Level}] {e.Message}").ToArray(),
        };
    }

    private CancellationTokenSource? _logPumpCts;

    private object StreamLogs(JsonElement msg)
    {
        var on = msg.GetPropertyOrNull("params")?.GetPropertyOrNull("on")?.GetBoolean() ?? true;
        if (on)
        {
            if (_logSubscription == null)
            {
                _logSubscription = _logHub.Subscribe(LogEventLevel.Information);
                _logPumpCts = new CancellationTokenSource();
                _ = Task.Run(() => PumpLogsAsync(_logSubscription, _logPumpCts.Token));
            }
        }
        else
        {
            if (_logSubscription != null)
            {
                _logHub.Unsubscribe(_logSubscription.Id);
                _logSubscription = null;
            }

            _logPumpCts?.Cancel();
            _logPumpCts = null;
        }

        return new { streaming_logs = on };
    }

    private async Task PumpLogsAsync(ExternalLogSubscription subscription, CancellationToken ct)
    {
        try
        {
            await foreach (var logEvent in subscription.ReadAllAsync(ct))
            {
                await _service.SendSignalAsync(new
                {
                    type = "event",
                    @event = "log",
                    line = $"[{logEvent.TimestampUtc.ToLocalTime():HH:mm:ss.fff}] [{logEvent.Level}] {logEvent.Message}",
                });
            }
        }
        catch (OperationCanceledException)
        {
            // 停止订阅
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "远程日志订阅转发中断");
        }
    }
}
