using BetterGenshinImpact.Core.Config;
using Serilog;
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// loghub 远程回传 REST 客户端：设备注册与配对码生成。
/// 每次请求与失败都写日志，便于在 BetterGI 日志里定位问题。
/// </summary>
public sealed class RemotePairingClient
{
    private static readonly ILogger Logger = Log.ForContext<RemotePairingClient>();

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string _serverBase;

    public RemotePairingClient(string serverBase)
    {
        _serverBase = serverBase.TrimEnd('/');
    }

    /// <summary>
    /// 注册设备，返回 device_id 与 device_token。
    /// </summary>
    public async Task<(string DeviceId, string DeviceToken)> RegisterDeviceAsync(string name)
    {
        Logger.Information("注册远程设备：{Server} name={Name}", _serverBase, name);
        var response = await PostAsync("device/register", new { kind = "pc", name }, token: null);
        var deviceId = response.GetProperty("device_id").GetString() ?? string.Empty;
        Logger.Information("远程设备注册成功：{DeviceId}", deviceId);
        return (deviceId, response.GetProperty("device_token").GetString() ?? string.Empty);
    }

    /// <summary>
    /// 生成 6 位绑定码（5 分钟有效）。服务器 expires_at 为 Unix 秒。
    /// </summary>
    public async Task<(string Code, DateTime ExpiresAt)> CreatePairCodeAsync(string deviceToken)
    {
        Logger.Information("请求生成绑定码：{Server}", _serverBase);
        var response = await PostAsync("pair/create", new { }, deviceToken);
        var code = response.GetProperty("code").GetString() ?? string.Empty;
        var expires = response.GetPropertyOrNull("expires_at");
        var expiresAt = expires?.ValueKind == JsonValueKind.Number
            ? DateTimeOffset.FromUnixTimeSeconds(expires.Value.GetInt64()).LocalDateTime
            : DateTime.Now.AddMinutes(5);
        Logger.Information("绑定码生成成功：{Code}，{ExpiresAt:HH:mm:ss} 过期", code, expiresAt);
        return (code, expiresAt);
    }

    private async Task<JsonElement> PostAsync(string path, object body, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_serverBase}/api/v1/remote/{path}");
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        var response = await _http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
        {
            Logger.Error("远程接口 {Path} 失败：{Status} {Body}", path, (int)response.StatusCode, text);
            throw new InvalidOperationException($"服务器返回 {(int)response.StatusCode}：{TrimBody(text)}");
        }

        JsonElement json;
        try
        {
            json = JsonSerializer.Deserialize<JsonElement>(text);
        }
        catch (JsonException ex)
        {
            Logger.Error(ex, "远程接口 {Path} 返回不是 JSON：{Body}", path, text);
            throw new InvalidOperationException($"服务器返回了无法解析的内容：{TrimBody(text)}");
        }

        if (json.GetPropertyOrNull("ok")?.GetBoolean() != true)
        {
            var message = json.GetPropertyOrNull("error")?.GetPropertyOrNull("message")?.GetString()
                          ?? TrimBody(text);
            Logger.Error("远程接口 {Path} 返回失败：{Body}", path, text);
            throw new InvalidOperationException(message);
        }

        return json;
    }

    private static string TrimBody(string text) => text.Length > 200 ? text[..200] + "…" : text;
}
