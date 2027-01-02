using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Interface;
using Serilog;
using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// 远程回传编排服务：设备注册、信令连接（自动重连）、观看会话与命令分发的总入口。
/// 设置页开关直接启停本服务，无需重启 BetterGI。
/// </summary>
public sealed class RemoteAccessService : IDisposable
{
    private static readonly ILogger Logger = Log.ForContext<RemoteAccessService>();

    private readonly IConfigService _configService;
    private readonly IScriptService _scriptService;
    private readonly TaskStopService _taskStopService;
    private readonly ExternalAccess.Logging.ExternalLogHub _logHub;

    private RemoteSignalClient? _signal;
    private RemoteStreamSession? _session;
    private CancellationTokenSource? _connectCts;
    private Task? _connectLoop;
    private int _started;

    private string _relayUdp = string.Empty;
    private string _pairSessionKey = string.Empty;
    private RemoteCommandHandler? _commandHandler;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    /// <summary>状态变化通知（连接成功/断开/推流开始/结束），供设置页刷新。</summary>
    public event Action<string>? StatusChanged;

    private string _status = "未启用";

    /// <summary>当前状态文本（设置页直接展示）。</summary>
    public string CurrentStatus => _status;

    private void SetStatus(string status)
    {
        _status = status;
        StatusChanged?.Invoke(status);
    }

    public RemoteAccessService(IConfigService configService, IScriptService scriptService,
        TaskStopService taskStopService, ExternalAccess.Logging.ExternalLogHub logHub)
    {
        _configService = configService;
        _scriptService = scriptService;
        _taskStopService = taskStopService;
        _logHub = logHub;
    }

    public string DeviceId => _configService.Get().RemoteAccessConfig.DeviceId;

    public bool IsConnected => _signal?.IsConnected == true;

    public bool IsStreaming => _session is { IsActive: true };

    /// <summary>
    /// 启动服务（幂等）：必要时注册设备，然后连接信令并保持。
    /// </summary>
    public Task StartAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
        {
            return Task.CompletedTask;
        }

        SetStatus("启动中");
        _connectCts = new CancellationTokenSource();
        _connectLoop = Task.Run(() => ConnectLoopAsync(_connectCts.Token));
        return Task.CompletedTask;
    }

    /// <summary>
    /// 生成 6 位绑定码（手机 App 输入用），返回 code 与过期时间。
    /// </summary>
    public async Task<(string Code, DateTime ExpiresAt)> CreatePairCodeAsync()
    {
        var config = _configService.Get().RemoteAccessConfig;
        if (string.IsNullOrEmpty(config.DeviceToken))
        {
            throw new InvalidOperationException("尚未注册设备，请先启用远程回传");
        }

        try
        {
            var client = new RemotePairingClient(config.ServerBase);
            var (code, expiresAt) = await client.CreatePairCodeAsync(config.DeviceToken);
            Logger.Information("生成绑定码，{ExpiresAt} 过期", expiresAt.ToLocalTime());
            return (code, expiresAt);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "生成绑定码失败：{Server}", config.ServerBase);
            throw;
        }
    }

    /// <summary>
    /// 停止服务：结束观看会话并断开信令。
    /// </summary>
    public void Stop()
    {
        if (Interlocked.Exchange(ref _started, 0) == 0)
        {
            return;
        }

        StopSession();
        _connectCts?.Cancel();
        try
        {
            _signal?.CloseAsync().Wait(TimeSpan.FromSeconds(3));
        }
        catch
        {
            // 忽略
        }

        _signal?.Dispose();
        _signal = null;
        SetStatus("已停止");
        Logger.Information("远程回传服务已停止");
    }

    public void Dispose()
    {
        Stop();
        _connectCts?.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// 信令通道发送（线程安全）。未连接时静默忽略。
    /// </summary>
    public async Task SendSignalAsync(object message)
    {
        var signal = _signal;
        if (signal == null || !signal.IsConnected)
        {
            return;
        }

        await _sendLock.WaitAsync();
        try
        {
            await signal.SendAsync(message, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Logger.Debug(ex, "信令发送失败（连接切换中）");
        }
        finally
        {
            _sendLock.Release();
        }
    }

    // ---- 连接循环 ----

    private async Task ConnectLoopAsync(CancellationToken ct)
    {
        int attempt = 0;
        int[] backoffs = [1, 2, 5, 10];

        while (!ct.IsCancellationRequested)
        {
            var config = _configService.Get().RemoteAccessConfig;
            try
            {
                if (string.IsNullOrEmpty(config.DeviceId) || string.IsNullOrEmpty(config.DeviceToken))
                {
                    await RegisterDeviceAsync(config, ct);
                }

                SetStatus("连接服务器中");
                _signal = new RemoteSignalClient(config.ServerBase, config.DeviceToken);
                _signal.Connected += () => SetStatus("已连接");
                _signal.Disconnected += () =>
                {
                    SetStatus("连接断开，自动重连");
                    StopSession();
                };
                _signal.MessageReceived += OnMessage;
                _commandHandler = new RemoteCommandHandler(this, _scriptService, _taskStopService, _logHub);

                await _signal.ConnectAsync(ct);
                attempt = 0;
                SetStatus("已连接");

                // 连接期间阻塞等待断开
                while (_signal.IsConnected && !ct.IsCancellationRequested)
                {
                    await Task.Delay(1000, ct);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "远程信令连接失败（第 {Attempt} 次）", attempt + 1);
            }

            if (_signal != null)
            {
                _signal.MessageReceived -= OnMessage;
                _signal.Dispose();
                _signal = null;
            }

            await Task.Delay(backoffs[Math.Min(attempt, backoffs.Length - 1)] * 1000, ct);
            attempt++;
        }
    }

    private async Task RegisterDeviceAsync(RemoteAccessConfig config, CancellationToken ct)
    {
        var client = new RemotePairingClient(config.ServerBase);
        var (deviceId, deviceToken) = await client.RegisterDeviceAsync(string.IsNullOrEmpty(config.DeviceName) ? "PC" : config.DeviceName);
        config.DeviceId = deviceId;
        config.DeviceToken = deviceToken;
        _configService.Save();
        Logger.Information("远程设备已注册：{DeviceId}", deviceId);
    }

    // ---- 消息分发 ----

    private void OnMessage(JsonElement msg)
    {
        var type = msg.GetPropertyOrNull("type")?.GetString();
        try
        {
            switch (type)
            {
                case "hello_ok":
                    _relayUdp = msg.GetPropertyOrNull("relay_udp")?.GetString() ?? string.Empty;
                    var peers = msg.GetPropertyOrNull("peers");
                    if (peers is { ValueKind: JsonValueKind.Array })
                    {
                        foreach (var p in peers.Value.EnumerateArray())
                        {
                            var sk = p.GetPropertyOrNull("session_key")?.GetString();
                            if (!string.IsNullOrEmpty(sk))
                            {
                                _pairSessionKey = sk;
                                break; // peers 已按最新配对在前
                            }
                        }
                    }
                    Logger.Information("信令就绪，绑定设备 {Count} 台，中继端口 {Relay}",
                        peers?.GetArrayLength() ?? 0, _relayUdp);
                    break;

                case "stream_start":
                    HandleStreamStart(msg);
                    break;

                case "stream_stop":
                    StopSession("app_stopped");
                    break;

                case "punch_request":
                    _session?.HandlePunchRequest(msg);
                    break;

                case "relay_ready":
                    _session?.HandleRelayReady(msg);
                    break;

                case "cmd":
                    _commandHandler?.Handle(msg);
                    break;

                case "event":
                    if (msg.GetPropertyOrNull("event")?.ValueEquals("paired") == true)
                    {
                        var data = msg.GetPropertyOrNull("data");
                        var phoneName = data?.GetPropertyOrNull("name")?.GetString() ?? "手机";
                        var sk = data?.GetPropertyOrNull("session_key")?.GetString();
                        if (!string.IsNullOrEmpty(sk))
                        {
                            _pairSessionKey = sk;
                        }
                        Logger.Information("新手机绑定：{Name}", phoneName);
                        SetStatus($"已配对：{phoneName}，等待手机发起观看");
                    }
                    break;

                case "session_end":
                    StopSession("server_session_end");
                    break;

                case "error":
                    Logger.Warning("信令错误：{Message}", msg.GetPropertyOrNull("message")?.GetString());
                    break;

                case "pong":
                    break;

                default:
                    Logger.Debug("忽略信令消息：{Type}", type);
                    break;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning(ex, "处理信令消息 {Type} 失败", type);
        }
    }

    private async void HandleStreamStart(JsonElement msg)
    {
        try
        {
            if (_session is { IsActive: true })
            {
                // 同一时间只允许一个观看会话
                await SendSignalAsync(new
                {
                    type = "event",
                    @event = "session_rejected",
                    reason = "已有观看会话",
                });
                return;
            }

            if (_session != null)
            {
                try
                {
                    _session.Dispose();
                }
                catch
                {
                    // 忽略
                }

                _session = null;
            }

            var config = _configService.Get().RemoteAccessConfig;
            var parameters = RemoteStreamParams.FromJson(msg);
            if (parameters.BitrateKbps == 1500 && config.DefaultBitrateKbps != 1500)
            {
                parameters = parameters with { BitrateKbps = config.DefaultBitrateKbps };
            }

            if (string.IsNullOrEmpty(_pairSessionKey))
            {
                Logger.Warning("没有绑定 session_key，拒绝推流（等待手机重新配对）");
                await SendSignalAsync(new
                {
                    type = "event",
                    @event = "session_rejected",
                    reason = "缺少会话密钥",
                });
                return;
            }

            var session = new RemoteStreamSession(_signal!, config.LocalUdpPort, _relayUdp, parameters, _pairSessionKey);
            session.Ended += reason =>
            {
                SetStatus($"观看会话结束（{reason}）");
                StopSession(raiseStatus: false);
            };
            _session = session;
            SetStatus("推流中（手机观看）");
            await session.StartAsync();
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "观看会话启动失败");
            var failed = _session;
            _session = null;
            try
            {
                failed?.Dispose();
            }
            catch
            {
                // 忽略
            }

            await SendSignalAsync(new { type = "session_end", reason = "start_failed" });
            SetStatus("会话启动失败");
        }
    }

    private void StopSession(string reason = "stopped", bool raiseStatus = true)
    {
        var session = _session;
        _session = null;
        if (session != null)
        {
            try
            {
                session.Stop();
            }
            catch
            {
                // 忽略
            }

            session.Dispose();
            _ = SendSignalAsync(new { type = "session_end", reason });
            if (raiseStatus)
            {
                SetStatus(IsConnected ? "已连接" : "连接断开，自动重连");
            }
        }
    }
}
