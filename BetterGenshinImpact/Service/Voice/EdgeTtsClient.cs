using System;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Service.Interface;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Service.Voice;

/// <summary>
/// 在线音色客户端：把文本发给自建语音网关，拿回 MP3。
/// <para>
/// 为什么不直连微软朗读：那条链路需要每五分钟刷新一次签名令牌，签名算法随客户端版本变化，
/// 放在每台玩家机器上维护不现实。网关只有一处，升级算法时不用让所有人更新客户端。
/// 网关地址可以在设置里改成自己的，默认用项目维护的公共实例。
/// </para>
/// </summary>
public sealed class EdgeTtsClient
{
    /// <summary>网关不可用时的提示里带的默认地址。</summary>
    public const string DefaultEndpoint = "https://log.kelibb.top/tts";

    private readonly HttpClient _httpClient;

    private readonly IConfigService _configService;

    private readonly ILogger<EdgeTtsClient> _logger;

    /// <summary>
    /// 创建客户端。
    /// </summary>
    public EdgeTtsClient(IHttpClientFactory httpClientFactory, IConfigService configService, ILogger<EdgeTtsClient> logger)
    {
        _httpClient = httpClientFactory.CreateClient();
        _httpClient.Timeout = TimeSpan.FromSeconds(60);
        _configService = configService;
        _logger = logger;
    }

    /// <summary>
    /// 合成一段语音，返回 MP3 字节。
    /// </summary>
    /// <param name="text">要朗读的文本。</param>
    /// <param name="voice">Edge 音色短名，见音色表里的 <c>edge</c> 字段。</param>
    /// <param name="speed">语速倍率，0.8~1.2。</param>
    /// <param name="style">情绪风格，空串表示自然朗读。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<byte[]> SynthesizeAsync(
        string text,
        string voice,
        double speed,
        string? style,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new VoiceSynthesisException("要朗读的文本为空。");
        }

        var endpoint = (_configService.Get().RemoteTaskConfig.QqBotVoiceTtsEndpoint ?? string.Empty).Trim();
        if (endpoint.Length == 0)
        {
            endpoint = DefaultEndpoint;
        }

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
        {
            throw new VoiceSynthesisException($"语音网关地址不合法：{endpoint}");
        }

        var payload = new JsonObject
        {
            ["text"] = text,
            ["voice"] = voice,
            ["rate"] = speed,
            ["style"] = string.IsNullOrWhiteSpace(style) ? null : style
        };

        try
        {
            using var response = await _httpClient
                .PostAsJsonAsync(uri, payload, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new VoiceSynthesisException(
                    $"语音网关返回 HTTP {(int)response.StatusCode}：{Trim(body)}");
            }

            var audio = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (audio.Length == 0)
            {
                throw new VoiceSynthesisException("语音网关没有返回音频。");
            }

            return audio;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new VoiceSynthesisException("语音网关响应超时。");
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning(exception, "请求语音网关失败：{Endpoint}", uri);
            throw new VoiceSynthesisException(
                $"连不上语音网关（{uri.Host}）。可以在设置里改成自己的网关地址，或改用本地模型。",
                exception);
        }
    }

    private static string Trim(string value)
    {
        value = value.Replace('\n', ' ').Replace('\r', ' ').Trim();
        return value.Length > 200 ? value[..200] + "…" : value;
    }
}
