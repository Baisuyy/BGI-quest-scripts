using BetterGenshinImpact.Core.Config;
using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// loghub 远程回传 REST 客户端：设备注册与配对码生成。
/// </summary>
public sealed class RemotePairingClient
{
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
        var response = await PostAsync("device/register", new { kind = "pc", name }, token: null);
        return (response.GetProperty("device_id").GetString() ?? string.Empty,
                response.GetProperty("device_token").GetString() ?? string.Empty);
    }

    /// <summary>
    /// 生成 6 位绑定码（5 分钟有效）。
    /// </summary>
    public async Task<(string Code, DateTime ExpiresAt)> CreatePairCodeAsync(string deviceToken)
    {
        var response = await PostAsync("pair/create", new { }, deviceToken);
        return (response.GetProperty("code").GetString() ?? string.Empty,
                response.GetProperty("expires_at").GetDateTime());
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
            throw new InvalidOperationException($"远程接口 {path} 失败：{(int)response.StatusCode} {text}");
        }

        var json = JsonSerializer.Deserialize<JsonElement>(text);
        if (json.GetPropertyOrNull("ok")?.GetBoolean() != true)
        {
            throw new InvalidOperationException($"远程接口 {path} 返回异常：{text}");
        }

        return json;
    }
}
