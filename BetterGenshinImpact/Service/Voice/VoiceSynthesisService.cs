using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service.Interface;
using BetterGenshinImpact.Service.Voice.CosyVoice;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Service.Voice;

/// <summary>
/// 语音合成的统一入口：按设置选择本地 CosyVoice3 或在线 Edge 朗读，并在本地失败时自动降级。
/// <para>
/// 调用方只需要给「文本 + 角色」，不关心用的是哪条链路。
/// </para>
/// </summary>
public sealed class VoiceSynthesisService
{
    /// <summary>本地模型引擎名称。</summary>
    public const string ProviderCosyVoice = "cosyvoice";

    /// <summary>在线兜底引擎名称。</summary>
    public const string ProviderEdge = "edge";

    private readonly IConfigService _configService;

    private readonly CosyVoiceModelStore _modelStore;

    private readonly CosyVoiceEngine _engine;

    private readonly EdgeTtsClient _edge;

    private readonly ILogger<VoiceSynthesisService> _logger;

    /// <summary>
    /// 创建语音服务。
    /// </summary>
    public VoiceSynthesisService(
        IConfigService configService,
        CosyVoiceModelStore modelStore,
        CosyVoiceEngine engine,
        EdgeTtsClient edge,
        ILogger<VoiceSynthesisService> logger)
    {
        _configService = configService;
        _modelStore = modelStore;
        _engine = engine;
        _edge = edge;
        _logger = logger;
    }

    /// <summary>本地模型是否已经下载完整。</summary>
    public bool IsModelReady => _modelStore.IsModelReady;

    /// <summary>本地模型是否已经加载进内存。</summary>
    public bool IsModelLoaded => _engine.IsLoaded;

    /// <summary>模型目录。</summary>
    public string ModelRoot => _modelStore.Root;

    /// <summary>
    /// 合成语音。
    /// </summary>
    /// <param name="text">原始文本，会先做朗读清洗。</param>
    /// <param name="role">角色音色；为空时用默认音色。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<VoiceClip> SynthesizeAsync(
        string text,
        VoiceRole? role = null,
        CancellationToken cancellationToken = default)
    {
        var config = _configService.Get().RemoteTaskConfig;
        role ??= VoiceCatalog.Find(config.QqBotVoiceDefaultRole) ?? VoiceCatalog.Default;

        var normalized = VoiceTextNormalizer.Normalize(text, Math.Clamp(config.QqBotVoiceMaxChars, 20, 600));
        if (!VoiceTextNormalizer.HasSpeakableContent(normalized))
        {
            throw new VoiceSynthesisException("这段内容没有可朗读的文字。");
        }

        var provider = ResolveProvider(config);
        if (provider == ProviderCosyVoice)
        {
            try
            {
                return await _engine.SynthesizeAsync(normalized, role, config.QqBotVoiceSpeed, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "本地语音合成失败，改用在线音色");
                if (config.QqBotVoiceProvider == ProviderCosyVoice)
                {
                    // 明确指定本地时不再偷偷换声音，让用户看到失败原因
                    throw;
                }
            }
        }

        var audio = await _edge
            .SynthesizeAsync(
                normalized,
                role.EdgeVoice,
                config.QqBotVoiceSpeed,
                config.QqBotVoiceEmotion,
                cancellationToken)
            .ConfigureAwait(false);

        // 48kbps MP3：每字节 8 位，换算成秒
        var seconds = audio.Length * 8.0 / 48000.0;
        return new VoiceClip(audio, $"voice-{role.Id}.mp3", "audio/mpeg", seconds);
    }

    /// <summary>
    /// 判断当前实际会走哪条链路。
    /// </summary>
    public string ResolveProvider(RemoteTaskConfig config)
    {
        var configured = (config.QqBotVoiceProvider ?? string.Empty).Trim().ToLowerInvariant();
        return configured switch
        {
            ProviderEdge => ProviderEdge,
            ProviderCosyVoice => ProviderCosyVoice,
            _ => _modelStore.IsModelReady ? ProviderCosyVoice : ProviderEdge
        };
    }
}
