using System;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// loghub 远程信令 WebSocket 客户端（wss，JSON 文本帧）。
/// 负责连接、心跳与收发，重连由 RemoteAccessService 控制。
/// </summary>
public sealed class RemoteSignalClient : IDisposable
{
    private readonly Uri _endpoint;
    private readonly ClientWebSocket _socket = new();
    private readonly CancellationTokenSource _cts = new();

    private Task? _receiveLoop;
    private Task? _pingLoop;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private long _lastReceivedTicks;

    /// <summary>连接成功并收到 hello_ok 时触发（UI 线程外）。</summary>
    public event Action? Connected;

    /// <summary>连接断开时触发（UI 线程外）。</summary>
    public event Action? Disconnected;

    /// <summary>收到任意服务器/对端消息时触发（UI 线程外）。</summary>
    public event Action<JsonElement>? MessageReceived;

    public RemoteSignalClient(string serverBase, string deviceToken)
    {
        _endpoint = new Uri(BuildSignalUrl(serverBase, deviceToken));
    }

    public static string BuildSignalUrl(string serverBase, string deviceToken)
    {
        var baseUri = serverBase.TrimEnd('/');
        var ws = baseUri.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            ? "wss://" + baseUri["https://".Length..]
            : baseUri.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "ws://" + baseUri["http://".Length..]
                : baseUri;
        return $"{ws}/api/v1/remote/signal?token={Uri.EscapeDataString(deviceToken)}";
    }

    /// <summary>
    /// 连接并发送 hello。失败抛异常，由调用方决定重试节奏。
    /// </summary>
    public async Task ConnectAsync(CancellationToken ct)
    {
        await _socket.ConnectAsync(_endpoint, ct).ConfigureAwait(false);

        // 关键：接收循环必须先启动——hello_ok 是靠接收循环分发的，
        // 先等 hello_ok 再启动接收循环会永远等不到（10s 超时，信令永远连不上）
        _helloOkTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        MessageReceived += OnHello;
        _lastReceivedTicks = Environment.TickCount64;
        _receiveLoop = Task.Run(() => ReceiveLoopAsync(_cts.Token));
        try
        {
            await SendAsync(new
            {
                type = "hello",
                role = "pc",
                version = "1.0",
            }, ct).ConfigureAwait(false);

            // 等 hello_ok，超时视为失败
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            var done = await Task.WhenAny(_helloOkTcs.Task,
                Task.Delay(Timeout.Infinite, timeoutCts.Token)).ConfigureAwait(false);
            if (done != _helloOkTcs.Task)
            {
                ct.ThrowIfCancellationRequested();
                throw new TimeoutException("等待 hello_ok 超时");
            }
        }
        finally
        {
            MessageReceived -= OnHello;
        }

        _pingLoop = Task.Run(() => PingLoopAsync(_cts.Token));
    }

    private TaskCompletionSource<bool> _helloOkTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void OnHello(JsonElement msg)
    {
        if (msg.GetPropertyOrNull("type")?.ValueEquals("hello_ok") == true)
        {
            _helloOkTcs.TrySetResult(true);
        }
    }

    public bool IsConnected => _socket.State == WebSocketState.Open;

    public async Task SendAsync(object message, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(message);
        var bytes = Encoding.UTF8.GetBytes(json);
        // ClientWebSocket 同一时刻只允许一个 SendAsync：命令、心跳、会话信令共用连接必须串行
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (!ct.IsCancellationRequested && _socket.State == WebSocketState.Open)
            {
                var message = new MemoryStreamBuffer();
                WebSocketReceiveResult result;
                do
                {
                    result = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        throw new WebSocketException("服务器关闭连接");
                    }

                    message.Append(buffer, result.Count);
                } while (!result.EndOfMessage);

                Interlocked.Exchange(ref _lastReceivedTicks, Environment.TickCount64);
                var text = Encoding.UTF8.GetString(message.ToArray());
                JsonElement json;
                try
                {
                    json = JsonSerializer.Deserialize<JsonElement>(text);
                }
                catch (JsonException)
                {
                    continue;
                }

                try
                {
                    MessageReceived?.Invoke(json);
                }
                catch
                {
                    // 事件处理器异常不影响接收循环
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常关闭
        }
        catch
        {
            // 网络/协议错误走断开流程
        }
        finally
        {
            Disconnected?.Invoke();
        }
    }

    private async Task PingLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _socket.State == WebSocketState.Open)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                var idleMs = Environment.TickCount64 - Interlocked.Read(ref _lastReceivedTicks);
                if (idleMs > 75_000)
                {
                    // 75 秒没收到任何帧（含 pong）：连接已死，主动中断让上层重连
                    _socket.Abort();
                    return;
                }
                await SendAsync(new { type = "ping" }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                return; // 发送失败交由接收循环感知断开
            }
        }
    }

    public async Task CloseAsync()
    {
        try
        {
            await SendAsync(new { type = "bye" }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 忽略关闭阶段的错误
        }

        _cts.Cancel();
        try
        {
            await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // 忽略
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _socket.Dispose();
        _cts.Dispose();
    }

    private sealed class MemoryStreamBuffer
    {
        private byte[] _buffer = new byte[64 * 1024];
        private int _length;

        public void Append(byte[] data, int count)
        {
            if (_length + count > _buffer.Length)
            {
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + count));
            }

            Array.Copy(data, 0, _buffer, _length, count);
            _length += count;
        }

        public byte[] ToArray()
        {
            var result = new byte[_length];
            Array.Copy(_buffer, result, _length);
            return result;
        }
    }
}

/// <summary>
/// JsonElement 取值辅助（字段可能缺失）。
/// </summary>
public static class JsonElementExtensions
{
    public static JsonElement? GetPropertyOrNull(this JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return element.TryGetProperty(name, out var value) ? value : null;
    }
}
