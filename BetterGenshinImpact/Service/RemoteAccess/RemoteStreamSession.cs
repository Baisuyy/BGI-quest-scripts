using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime;
using Fischless.GameCapture;
using OpenCvSharp;
using Serilog;
using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// 一次观看会话：信令协调打洞/中继，捕获游戏画面 → NV12 → H.264 → UDP 分片发送。
/// 会话生命周期：stream_start → 打洞或中继 → 推流 → stream_stop / 异常结束。
/// </summary>
public sealed class RemoteStreamSession : IDisposable
{
    /// <summary>PC 端给本会话分配的会话号（v1 固定 1）。</summary>
    public const byte SessionId = 1;

    private const int PunchTimeoutSeconds = 6;

    private readonly ILogger _logger = Log.ForContext<RemoteStreamSession>();
    private readonly RemoteSignalClient _signal;
    private readonly int _localUdpPort;
    private readonly string _relayUdpText;
    private readonly RemoteStreamParams _params;

    private readonly Socket _udp = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly CancellationTokenSource _cts = new();

    private readonly byte[] _recvBuffer = new byte[64 * 1024];
    private readonly object _stateLock = new();

    private IH264VideoEncoder? _encoder;
    private int _width;
    private int _height;
    private int _fps;

    private IPEndPoint? _directEndpoint;
    private byte _relaySession;
    private IPEndPoint? _relayEndpoint;
    private string _sessionKeyHex = string.Empty;
    private readonly string _pairSessionKey;

    private uint _streamSeq;
    private volatile bool _forceKeyframe = true; // 会话开始即关键帧

    private Task? _encodeLoop;
    private Stopwatch? _clock;

    private long _bytesSinceLastStats;
    private long _framesSinceLastStats;
    private long _framesDropped;
    private DateTime _lastStatsTime = DateTime.UtcNow;

    private TaskCompletionSource<string?>? _pendingRelayProbe;
    private int _ended;

    /// <summary>会话结束（正常或异常）时触发。</summary>
    public event Action<string>? Ended;

    public bool IsActive => !_cts.IsCancellationRequested;

    public RemoteStreamSession(RemoteSignalClient signal, int localUdpPort, string relayUdpText,
        RemoteStreamParams parameters, string pairSessionKey)
    {
        _signal = signal;
        _localUdpPort = localUdpPort;
        _relayUdpText = relayUdpText;
        _params = parameters;
        _pairSessionKey = pairSessionKey;
        _udp.Bind(new IPEndPoint(IPAddress.Any, localUdpPort));
    }

    /// <summary>
    /// 启动会话：生成会话密钥，回 stream_started，随后等待对端 probe / punch_request。
    /// </summary>
    public async Task StartAsync()
    {
        _width = Math.Clamp(_params.Width, 256, 2560) & ~1;
        _height = Math.Clamp(_params.Height, 256, 1440) & ~1;
        _fps = Math.Clamp(_params.Fps, 5, 60);
        // session_key 必须用配对时服务器颁发的绑定密钥：服务器 relay_hello 会校验
        // 它与绑定一致，自行随机生成会被拒「session_key 与绑定不符」
        if (string.IsNullOrEmpty(_pairSessionKey))
        {
            throw new InvalidOperationException("缺少配对 session_key，无法建立中继会话（请让手机重新配对）");
        }
        _sessionKeyHex = _pairSessionKey;

        _ = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        StartPunchTimeoutTimer();

        await _signal.SendAsync(new
        {
            type = "stream_started",
            session = (int)SessionId,
            session_key = _sessionKeyHex,
        }, CancellationToken.None);

        _logger.Information("远程回传会话启动：{W}x{H} @{Fps}fps {Kbps}kbps，等待对端打洞",
            _width, _height, _fps, _params.BitrateKbps);
    }

    /// <summary>
    /// 收到 punch_request：记录候选地址，回 punch_reply（带本机局域网地址），并开始向候选地址发 probe。
    /// </summary>
    public void HandlePunchRequest(JsonElement msg)
    {
        var candidates = new IPEndPoint[8];
        int candidateCount = 0;
        try
        {
            if (msg.GetPropertyOrNull("lan")?.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in msg.GetProperty("lan").EnumerateArray())
                {
                    if (TryParseEndPoint(item.GetString(), out var ep) && candidateCount < candidates.Length)
                    {
                        candidates[candidateCount++] = ep;
                    }
                }
            }

            if (TryParseEndPoint(msg.GetPropertyOrNull("wan")?.GetString(), out var wanEp) && candidateCount < candidates.Length)
            {
                candidates[candidateCount++] = wanEp;
            }
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "punch_request 解析失败");
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // 回 punch_reply：本机局域网候选地址
                await _signal.SendAsync(new
                {
                    type = "punch_reply",
                    session = (int)SessionId,
                    lan = GetLanEndpoints(),
                }, CancellationToken.None);

                // 向对端候选地址发 probe（对方收到后回 probe，即直连确立）
                var probe = MakeProbe();
                for (int round = 0; round < PunchTimeoutSeconds * 2; round++)
                {
                    lock (_stateLock)
                    {
                        if (_directEndpoint != null || _relaySession > 0 || _cts.IsCancellationRequested)
                        {
                            return;
                        }
                    }

                    for (int i = 0; i < candidateCount; i++)
                    {
                        await SendUdpAsync(probe, candidates[i]);
                    }

                    await Task.Delay(500, _cts.Token);
                }
            }
            catch (OperationCanceledException)
            {
                // 会话结束
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "打洞探测失败");
            }
        });
    }

    private void StartPunchTimeoutTimer()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(PunchTimeoutSeconds), _cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_stateLock)
            {
                if (_directEndpoint != null || _relaySession > 0)
                {
                    return;
                }

                _logger.Information("打洞 {Seconds}s 超时，切换中继模式", PunchTimeoutSeconds);
            }

            await _signal.SendAsync(new { type = "use_relay", session = (int)SessionId }, CancellationToken.None);
            await SetupRelayAsync();
        });
    }

    /// <summary>
    /// 中继模式：向中继端口发 probe 学习本机映射地址 → relay_hello → 等 relay_ready 后开推流。
    /// </summary>
    private async Task SetupRelayAsync()
    {
        var relayAddr = await GetRelayAddressAsync().ConfigureAwait(false);
        if (relayAddr == null)
        {
            _logger.Error("中继地址探测失败");
            End("relay_failed");
            return;
        }

        await _signal.SendAsync(new
        {
            type = "relay_hello",
            session_key = _sessionKeyHex,
            udp_addr = relayAddr,
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// 向中继端口发 probe，服务器回 type=stats 包，payload 是我们映射后的地址文本。
    /// </summary>
    private async Task<string?> GetRelayAddressAsync()
    {
        if (TryParseEndPoint(_relayUdpText, out var relayEp) != true || relayEp == null)
        {
            return null;
        }

        var probe = MakeProbe();
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRelayProbe = tcs;
        try
        {
            for (int i = 0; i < 5 && !_cts.IsCancellationRequested; i++)
            {
                await SendUdpAsync(probe, relayEp);
                var done = await Task.WhenAny(tcs.Task, Task.Delay(1000, _cts.Token)).ConfigureAwait(false);
                if (done == tcs.Task && tcs.Task.Result != null)
                {
                    return tcs.Task.Result;
                }
            }
        }
        finally
        {
            _pendingRelayProbe = null;
        }

        return null;
    }

    /// <summary>
    /// 收到 relay_ready：记录中继短会话号与中继端口，启动推流。
    /// </summary>
    public void HandleRelayReady(JsonElement msg)
    {
        var session = (byte)(msg.GetPropertyOrNull("session")?.GetInt32() ?? 0);
        var relayUdp = msg.GetPropertyOrNull("relay_udp")?.GetString();
        if (session == 0 || relayUdp == null || !TryParseEndPoint(relayUdp, out var ep) || ep == null)
        {
            _logger.Warning("relay_ready 消息不完整");
            return;
        }

        lock (_stateLock)
        {
            if (_directEndpoint != null)
            {
                _logger.Information("直连已建立，忽略 relay_ready");
                return;
            }
        }

        _relaySession = session;
        _relayEndpoint = ep;
        _logger.Information("中继就绪：会话 {Session} → {Relay}", _relaySession, ep);
        StartEncodingLoop();
    }

    /// <summary>
    /// UDP 接收循环：probe / keyframe_req / stats 回包。
    /// </summary>
    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await _udp.ReceiveFromAsync(_recvBuffer, SocketFlags.None, remote, ct);
                HandleUdpPacket(_recvBuffer.AsSpan(0, result.ReceivedBytes), (IPEndPoint)result.RemoteEndPoint);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // 忽略瞬时网络错误
            }
        }
    }

    private void HandleUdpPacket(ReadOnlySpan<byte> data, IPEndPoint remote)
    {
        var header = RemoteUdpPacket.ParseHeader(data);
        if (header == null)
        {
            return;
        }

        switch (header.Type)
        {
            case RemoteUdpPacket.TypeProbe:
                bool newlyDirect = false;
                lock (_stateLock)
                {
                    if (_directEndpoint == null && _relaySession == 0)
                    {
                        _directEndpoint = remote;
                        newlyDirect = true;
                    }
                }

                if (newlyDirect)
                {
                    _logger.Information("UDP 直连建立：{Remote}", remote);
                    // addr 必须是本机（PC）可达地址，手机收到后才能把视频发过来；
                    // 原实现填的是 remote（手机地址），手机照做会把包发给自己
                    var lanAddr = GetLanEndpoints().FirstOrDefault() ?? remote.ToString();
                    _ = _signal.SendAsync(new
                    {
                        type = "punch_ok",
                        session = (int)SessionId,
                        addr = lanAddr,
                    }, CancellationToken.None);
                    // 只回一次 probe：双向都回会形成 probe 乒乓死循环
                    _ = SendUdpAsync(MakeProbe(), remote);
                    StartEncodingLoop();
                }
                break;

            case RemoteUdpPacket.TypeKeyframeReq:
                _forceKeyframe = true;
                break;

            case RemoteUdpPacket.TypeStats:
                // 中继 probe 回包：payload 是我们的映射地址文本
                var pending = _pendingRelayProbe;
                if (pending != null && data.Length > RemoteUdpPacket.HeaderSize)
                {
                    pending.TrySetResult(Encoding.UTF8.GetString(data[RemoteUdpPacket.HeaderSize..]));
                }
                break;
        }
    }

    private async Task SendUdpAsync(byte[] data, IPEndPoint ep)
    {
        try
        {
            await _udp.SendToAsync(data, SocketFlags.None, ep, _cts.Token);
        }
        catch
        {
            // 发送失败静默丢弃
        }
    }

    /// <summary>
    /// 取 Mat 数据指针（Mat.DataPointer 在当前 OpenCvSharp 版本是 unsafe 属性，包一层）。
    /// </summary>
    private static unsafe IntPtr GetNv12Pointer(Mat mat) => (IntPtr)mat.DataPointer;

    private static byte[] MakeProbe()
    {
        // 必须用 BuildControl 写完整的 16 字节头（magic/版本/长度），
        // 原实现只置了 type，magic 为 0 会被服务器直接丢弃，中继地址探测必失败
        var payload = new byte[8];
        RandomNumberGenerator.Fill(payload);
        return RemoteUdpPacket.BuildControl(RemoteUdpPacket.TypeProbe, 0, payload);
    }

    // ---- 推流循环 ----

    private void StartEncodingLoop()
    {
        lock (_stateLock)
        {
            if (_encodeLoop != null)
            {
                return;
            }

            _encodeLoop = Task.Run(() => EncodeLoopAsync(_cts.Token));
        }
    }

    private async Task EncodeLoopAsync(CancellationToken ct)
    {
        var runtime = App.GetService<GameRuntimeService>()?.Current;
        if (runtime == null)
        {
            _logger.Error("没有可用的游戏运行环境，无法推流");
            End("no_runtime");
            return;
        }

        _encoder = H264EncoderFactory.Create();
        if (_encoder == null)
        {
            _logger.Error("本机没有可用的 H.264 编码器");
            End("no_encoder");
            return;
        }

        try
        {
            _encoder.Configure(_width, _height, _fps, _params.BitrateKbps);
        }
        catch (Exception ex)
        {
            _logger.Error(ex, "H.264 编码器配置失败");
            End("encoder_failed");
            return;
        }

        _clock = Stopwatch.StartNew();
        var frameInterval = TimeSpan.FromMilliseconds(1000.0 / _fps);
        _logger.Information("开始推流：{Mode}", _relaySession > 0 ? "中继" : "直连");
        _forceKeyframe = true;
        _lastStatsTime = DateTime.UtcNow;

        while (!ct.IsCancellationRequested)
        {
            var tickStart = DateTime.UtcNow;
            IPEndPoint? target;
            lock (_stateLock)
            {
                target = _relaySession > 0 ? _relayEndpoint : _directEndpoint;
            }

            try
            {
                using var frame = runtime.Capture.Capture();
                var mat = frame?.Frame;
                if (mat == null || mat.Empty())
                {
                    _framesDropped++;
                }
                else
                {
                    var nv12Size = _width * _height * 3 / 2;
                    bool keyframe;
                    using (var resized = new Mat())
                    {
                        Cv2.Resize(mat, resized, new Size(_width, _height));
                        using var nv12 = BgraToNv12Converter.Convert(resized);
                        if (_forceKeyframe)
                        {
                            _encoder.ForceKeyFrame();
                            _forceKeyframe = false;
                            keyframe = true;
                        }
                        else
                        {
                            keyframe = false;
                        }

                        var timestamp = _clock.ElapsedTicks * 10_000_000L / Stopwatch.Frequency;
                        var annexB = _encoder.EncodeFrame(GetNv12Pointer(nv12), nv12Size, timestamp);
                        if (annexB is { Length: > 0 } && target != null)
                        {
                            var packets = RemoteUdpFragments.Packetize(++_streamSeq,
                                _relaySession > 0 ? _relaySession : SessionId, annexB, keyframe);
                            foreach (var packet in packets)
                            {
                                await SendUdpAsync(packet, target);
                            }

                            _framesSinceLastStats++;
                            _bytesSinceLastStats += annexB.Length;
                        }
                        else if (annexB == null || target == null)
                        {
                            _framesDropped++;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Warning(ex, "推流帧处理失败");
                _framesDropped++;
            }

            MaybeSendStats(target);

            var elapsed = DateTime.UtcNow - tickStart;
            if (elapsed < frameInterval)
            {
                try
                {
                    await Task.Delay(frameInterval - elapsed, ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void MaybeSendStats(IPEndPoint? target)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastStatsTime).TotalSeconds < 1 || target == null)
        {
            return;
        }

        _lastStatsTime = now;
        var statsJson = JsonSerializer.Serialize(new
        {
            fps = _framesSinceLastStats,
            kbps = _bytesSinceLastStats * 8 / 1000,
            mode = _relaySession > 0 ? "relay" : "direct",
            dropped = _framesDropped,
        });
        _framesSinceLastStats = 0;
        _bytesSinceLastStats = 0;
        _framesDropped = 0;

        var payload = Encoding.UTF8.GetBytes(statsJson);
        _ = SendUdpAsync(RemoteUdpPacket.BuildControl(RemoteUdpPacket.TypeStats,
            _relaySession > 0 ? _relaySession : SessionId, payload), target);
    }

    // ---- 结束 ----

    public void Stop()
    {
        try
        {
            IPEndPoint? target;
            lock (_stateLock)
            {
                target = _relaySession > 0 ? _relayEndpoint : _directEndpoint;
            }

            if (target != null)
            {
                _ = SendUdpAsync(RemoteUdpPacket.BuildControl(RemoteUdpPacket.TypeBye, SessionId), target);
            }
        }
        catch
        {
            // 忽略
        }

        End("stopped");
    }

    private void End(string reason)
    {
        if (Interlocked.Exchange(ref _ended, 1) == 1)
        {
            return;
        }

        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 已释放
        }

        Ended?.Invoke(reason);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _encoder?.Dispose();
        _udp.Dispose();
        _cts.Dispose();
    }

    // ---- 工具 ----

    private string[] GetLanEndpoints()
    {
        try
        {
            var host = Dns.GetHostName();
            var addresses = Dns.GetHostAddresses(host);
            var list = new System.Collections.Generic.List<string>();
            foreach (var address in addresses)
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address))
                {
                    list.Add($"{address}:{_localUdpPort}");
                }
            }
            return list.ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static bool TryParseEndPoint(string? text, out IPEndPoint? endpoint)
    {
        endpoint = null;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var parts = text.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[1], out var port))
        {
            return false;
        }

        if (!IPAddress.TryParse(parts[0].TrimStart('[').TrimEnd(']'), out var ip))
        {
            return false;
        }

        endpoint = new IPEndPoint(ip, port);
        return true;
    }
}

/// <summary>
/// stream_start 参数。
/// </summary>
public sealed record RemoteStreamParams
{
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;
    public int Fps { get; init; } = 15;
    public int BitrateKbps { get; init; } = 1500;

    public static RemoteStreamParams FromJson(JsonElement msg)
    {
        var p = msg.GetPropertyOrNull("params");
        return new RemoteStreamParams
        {
            Width = p?.GetPropertyOrNull("width")?.GetInt32() ?? 1280,
            Height = p?.GetPropertyOrNull("height")?.GetInt32() ?? 720,
            Fps = p?.GetPropertyOrNull("fps")?.GetInt32() ?? 15,
            BitrateKbps = p?.GetPropertyOrNull("bitrate_kbps")?.GetInt32() ?? 1500,
        };
    }
}
