using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BetterGenshinImpact.Service.Voice.CosyVoice;

/// <summary>
/// 本地 CosyVoice3 推理引擎：文本 → 语音 token（LLM）→ mel（DiT）→ 波形（HiFT）。
/// <para>
/// 模型是 ONNX 格式，直接用进程内的 OnnxRuntime 跑，不额外拉起 Python 进程。
/// 显存/内存占用约 1.8GB，首次加载需要几秒；之后常驻，单句合成在 8 核 CPU 上约 30~60 秒，
/// 用 DirectML 会快数倍。
/// </para>
/// </summary>
public sealed class CosyVoiceEngine : IDisposable
{
    private readonly CosyVoiceModelStore _store;

    private readonly ILogger<CosyVoiceEngine> _logger;

    private readonly SemaphoreSlim _loadGate = new(1, 1);

    private readonly SemaphoreSlim _runGate = new(1, 1);

    private readonly Dictionary<int, FileStream> _shardHandles = [];

    private InferenceSession? _decoder;

    private CosyVoiceFlow? _flow;

    private Qwen2BpeTokenizer? _tokenizer;

    private CosyVoiceConfig _config = new();

    private float[]? _speechEmbedding;

    private bool _disposed;

    /// <summary>
    /// 创建引擎。
    /// </summary>
    public CosyVoiceEngine(CosyVoiceModelStore store, ILogger<CosyVoiceEngine> logger)
    {
        _store = store;
        _logger = logger;
    }

    /// <summary>模型是否已经加载到内存。</summary>
    public bool IsLoaded => _decoder is not null && _flow is not null;

    /// <summary>模型是否已经下载完整。</summary>
    public bool IsAvailable => _store.IsModelReady;

    /// <summary>
    /// 加载模型；已经加载时直接返回。
    /// </summary>
    public async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (IsLoaded)
        {
            return;
        }

        await _loadGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsLoaded)
            {
                return;
            }

            if (!_store.IsModelReady)
            {
                throw new VoiceSynthesisException("语音模型还没有下载完整，请先在设置里下载。");
            }

            var root = _store.Root;
            var manifestPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Voice", "cosyvoice3-manifest.json");
            _config = LoadConfig(manifestPath);

            _logger.LogInformation("正在加载 CosyVoice3 模型：{Root}", root);
            var started = Environment.TickCount64;

            _tokenizer = Qwen2BpeTokenizer.Load(root);
            _speechEmbedding = LoadSpeechEmbedding(Path.Combine(root, "decoder", "speech-embedding.f32"), _config);

            var options = CreateSessionOptions();
            _decoder = new InferenceSession(Path.Combine(root, "decoder", "decoder.onnx"), options);
            var pre = new InferenceSession(Path.Combine(root, "flow", "flow_pre.onnx"), options);
            var dit = new InferenceSession(Path.Combine(root, "flow", "flow_dit_q8.onnx"), options);
            var hift = new InferenceSession(Path.Combine(root, "flow", "hift_fp32.onnx"), options);
            _flow = new CosyVoiceFlow(pre, dit, hift, _config);

            _logger.LogInformation(
                "CosyVoice3 模型加载完成，用时 {Elapsed} 秒",
                (Environment.TickCount64 - started) / 1000.0);
        }
        catch (Exception exception) when (exception is not VoiceSynthesisException)
        {
            Reset();
            throw new VoiceSynthesisException($"加载语音模型失败：{exception.Message}", exception);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// 合成一段语音。
    /// </summary>
    /// <param name="text">已经清洗过的朗读文本。</param>
    /// <param name="role">角色音色。</param>
    /// <param name="speed">语速倍率。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task<VoiceClip> SynthesizeAsync(
        string text,
        VoiceRole role,
        double speed,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);

        await _runGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tag = $"{role.Name}「{text[..Math.Min(12, text.Length)]}」";
            var started = Environment.TickCount64;

            var roleRef = _store.ReadRole(role.Id);
            var tokens = await Task.Run(() => GenerateTokens(text, role, roleRef, cancellationToken), cancellationToken)
                .ConfigureAwait(false);

            if (tokens.Count == 0)
            {
                throw new VoiceSynthesisException("没有生成任何语音片段。");
            }

            var samples = await Task.Run(
                    () => _flow!.Run(tokens, roleRef, speed, 42),
                    cancellationToken)
                .ConfigureAwait(false);

            var wav = CosyVoiceFlow.ToWav(samples, 24000);
            var seconds = samples.Length / 24000.0;
            _logger.LogInformation(
                "语音合成完成：{Tag}，{Tokens} token，{Seconds:F1} 秒音频，用时 {Elapsed:F1} 秒",
                tag,
                tokens.Count,
                seconds,
                (Environment.TickCount64 - started) / 1000.0);

            return new VoiceClip(wav, $"voice-{role.Id}.wav", "audio/wav", seconds);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private List<int> GenerateTokens(
        string text,
        VoiceRole role,
        RoleReference roleRef,
        CancellationToken cancellationToken)
    {
        var tokenizer = _tokenizer!;
        var config = _config;

        var promptIds = tokenizer.Encode(config.PromptPrefix + role.PromptText);
        var textIds = tokenizer.Encode(text);
        if (textIds.Length == 0)
        {
            throw new VoiceSynthesisException("这段文字没有可读内容。");
        }

        var feats = new int[promptIds.Length + textIds.Length];
        Array.Copy(promptIds, feats, promptIds.Length);
        Array.Copy(textIds, 0, feats, promptIds.Length, textIds.Length);

        var hidden = config.HiddenSize;
        var embedding = LoadEmbeddingRows(feats, config);

        var length = 1 + feats.Length + 1 + roleRef.Tokens.Length;
        var prefill = new float[length * hidden];

        Array.Copy(_speechEmbedding!, config.SosTokenId * hidden, prefill, 0, hidden);
        Array.Copy(embedding, 0, prefill, hidden, embedding.Length);
        Array.Copy(_speechEmbedding!, config.TaskIdTokenId * hidden, prefill, (1 + feats.Length) * hidden, hidden);
        for (var i = 0; i < roleRef.Tokens.Length; i++)
        {
            Array.Copy(
                _speechEmbedding!,
                roleRef.Tokens[i] * hidden,
                prefill,
                (2 + feats.Length + i) * hidden,
                hidden);
        }

        var generated = new List<int>(256);
        var position = length;
        var maxNew = Math.Min(
            config.MaxContext - length - 1,
            Math.Max(24, textIds.Length * 20));

        var embeddings = new DenseTensor<float>(prefill.AsMemory(), new[] { 1, length, hidden });
        var pastKeys = new Tensor<float>[config.Layers];
        var pastValues = new Tensor<float>[config.Layers];
        for (var i = 0; i < config.Layers; i++)
        {
            pastKeys[i] = new DenseTensor<float>(Array.Empty<float>().AsMemory(), new[] { 1, config.KvHeads, 0, config.HeadSize });
            pastValues[i] = new DenseTensor<float>(Array.Empty<float>().AsMemory(), new[] { 1, config.KvHeads, 0, config.HeadSize });
        }

        IDisposableReadOnlyCollection<DisposableNamedOnnxValue>? pending = null;
        var random = new Random(42);

        try
        {
            for (var step = 0; step < maxNew && position <= config.MaxContext; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var inputs = new List<NamedOnnxValue>(4 + config.Layers * 2)
                {
                    NamedOnnxValue.CreateFromTensor("embeddings", embeddings),
                    NamedOnnxValue.CreateFromTensor(
                        "last_position",
                        new DenseTensor<int>(new[] { position - 1 }.AsMemory(), new[] { 1 })),
                    NamedOnnxValue.CreateFromTensor(
                        "total_length",
                        new DenseTensor<int>(new[] { position }.AsMemory(), Array.Empty<int>()))
                };

                for (var layer = 0; layer < config.Layers; layer++)
                {
                    inputs.Add(NamedOnnxValue.CreateFromTensor($"past_key_{layer}", pastKeys[layer]));
                    inputs.Add(NamedOnnxValue.CreateFromTensor($"past_value_{layer}", pastValues[layer]));
                }

                var results = _decoder!.Run(inputs);
                pending?.Dispose();
                pending = results;

                for (var layer = 0; layer < config.Layers; layer++)
                {
                    pastKeys[layer] = results.First(r => r.Name == $"present_key_{layer}").AsTensor<float>();
                    pastValues[layer] = results.First(r => r.Name == $"present_value_{layer}").AsTensor<float>();
                }

                var logitsTensor = results.First(r => r.Name == "logits").AsTensor<float>();
                var limit = generated.Count < Math.Max(2, textIds.Length * 2)
                    ? config.SpeechVocabSize
                    : config.SpeechTokens;
                var logits = new float[config.SpeechTokens];
                for (var i = 0; i < logits.Length; i++)
                {
                    logits[i] = logitsTensor[0, i];
                }

                var recent = generated.Count > 10
                    ? generated.GetRange(generated.Count - 10, 10)
                    : generated;
                var next = VoiceSampler.Sample(logits, limit, recent, random);
                if (next >= config.SpeechVocabSize)
                {
                    break;
                }

                generated.Add(next);
                position++;

                var slice = new float[hidden];
                Array.Copy(_speechEmbedding!, next * hidden, slice, 0, hidden);
                embeddings = new DenseTensor<float>(slice.AsMemory(), new[] { 1, 1, hidden });
            }
        }
        finally
        {
            pending?.Dispose();
        }

        return generated.Count < 4 ? [] : generated;
    }

    private float[] LoadEmbeddingRows(int[] ids, CosyVoiceConfig config)
    {
        var hidden = config.HiddenSize;
        var result = new float[ids.Length * hidden];
        var bytes = new byte[hidden * 2];

        for (var i = 0; i < ids.Length; i++)
        {
            var id = ids[i];
            var shard = id / config.EmbedRowsPerShard;
            var row = id % config.EmbedRowsPerShard;
            var handle = GetShardHandle(shard);
            handle.Position = (long)row * hidden * 2;
            handle.ReadExactly(bytes, 0, bytes.Length);

            for (var j = 0; j < hidden; j++)
            {
                var bits = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(j * 2));
                result[i * hidden + j] = (float)BitConverter.UInt16BitsToHalf(bits);
            }
        }

        return result;
    }

    private FileStream GetShardHandle(int shard)
    {
        if (_shardHandles.TryGetValue(shard, out var handle))
        {
            return handle;
        }

        var path = Path.Combine(_store.Root, "llm", $"embed-tokens-{shard:000}.bin");
        handle = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        _shardHandles[shard] = handle;
        return handle;
    }

    private static float[] LoadSpeechEmbedding(string path, CosyVoiceConfig config)
    {
        var data = File.ReadAllBytes(path);
        var expected = config.SpeechTokens * config.HiddenSize;
        if (data.Length < expected * 4)
        {
            throw new VoiceSynthesisException("语音 token 向量文件不完整。");
        }

        // f32 内存布局与小端 float 一致，可以直接按 float 读取
        var result = new float[expected];
        Buffer.BlockCopy(data, 0, result, 0, expected * 4);
        return result;
    }

    private static CosyVoiceConfig LoadConfig(string manifestPath)
    {
        if (!File.Exists(manifestPath))
        {
            return new CosyVoiceConfig();
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
            if (document.RootElement.TryGetProperty("config", out var configElement))
            {
                return System.Text.Json.JsonSerializer.Deserialize<CosyVoiceConfig>(configElement.GetRawText())
                    ?? new CosyVoiceConfig();
            }
        }
        catch (Exception)
        {
            // 清单损坏时退回默认参数，推理仍可进行
        }

        return new CosyVoiceConfig();
    }

    private static SessionOptions CreateSessionOptions()
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            // 4 线程反而比 8/16 快：Q8 的 MatMulNBits 在小并发下缓存命中更好，
            // 线程一多就在抢同一份权重带宽。环境变量留作现场调参用。
            IntraOpNumThreads = int.TryParse(Environment.GetEnvironmentVariable("COSY_INTRA"), out var intra)
                ? intra
                : 4,
            InterOpNumThreads = 2,
            EnableCpuMemArena = true,
            EnableMemoryPattern = true
        };
        return options;
    }

    private void Reset()
    {
        _decoder?.Dispose();
        _decoder = null;
        _flow?.Dispose();
        _flow = null;
        _tokenizer = null;
        _speechEmbedding = null;
        foreach (var handle in _shardHandles.Values)
        {
            try
            {
                handle.Dispose();
            }
            catch (Exception)
            {
                // 忽略关闭异常
            }
        }

        _shardHandles.Clear();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Reset();
    }
}
