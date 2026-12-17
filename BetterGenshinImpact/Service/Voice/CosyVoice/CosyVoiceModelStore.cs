using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Service.Voice.CosyVoice;

/// <summary>
/// CosyVoice3 模型文件的本地仓库：负责完整性检查、下载、校验与目录布局。
/// <para>
/// 模型放在 <c>User/Voice/cosyvoice3</c>，和绿色版一起搬走就能继续用，不写系统目录。
/// 布局与上游一致：<c>decoder/</c>、<c>flow/</c>、<c>llm/</c>、<c>tokenizer/</c>、<c>roles/</c>。
/// </para>
/// </summary>
public sealed class CosyVoiceModelStore
{
    private const string ModelBaseUrl =
        "https://modelscope.cn/models/HZYgrandma/cosyvoice3-0.5b-zh-v1/resolve/master/";

    private const string VoiceBaseUrl =
        "https://www.bilibilitoy.com/toy/tts/55476339604480-v63454/voices/roles/";

    private static readonly string[] TokenizerFiles =
    [
        "tokenizer/vocab.json",
        "tokenizer/merges.txt",
        "tokenizer/tokenizer_config.json"
    ];

    private readonly ILogger<CosyVoiceModelStore> _logger;

    private readonly HttpClient _httpClient;

    private readonly SemaphoreSlim _gate = new(1, 1);

    private CosyVoiceManifest? _manifest;

    /// <summary>
    /// 创建模型仓库。
    /// </summary>
    /// <param name="httpClientFactory">HTTP 工厂，下载用。</param>
    /// <param name="logger">日志。</param>
    public CosyVoiceModelStore(IHttpClientFactory httpClientFactory, ILogger<CosyVoiceModelStore> logger)
    {
        _httpClient = httpClientFactory.CreateClient();
        _httpClient.Timeout = TimeSpan.FromMinutes(10);
        // ModelScope 的 LFS 下载接口会拒绝没有 User-Agent 的请求，直接返回 403 Forbidden。
        // HttpClient 默认不带 UA，这里必须显式补上，否则模型永远下载不了。
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("BetterGI-Special/1.0");
        _httpClient.DefaultRequestHeaders.Referrer = new Uri("https://modelscope.cn/");
        _logger = logger;
        Root = Path.Combine(AppContext.BaseDirectory, "User", "Voice", "cosyvoice3");
    }

    /// <summary>模型根目录。</summary>
    public string Root { get; }

    /// <summary>模型主体是否已经下载完整（不含角色参考音色）。</summary>
    public bool IsModelReady
    {
        get
        {
            var manifest = Manifest;
            if (manifest is null)
            {
                return false;
            }

            return manifest.Files.All(f => IsFileComplete(Path.Combine(Root, f.Key), f.Value.Bytes));
        }
    }

    /// <summary>已下载的模型占用字节数。</summary>
    public long DownloadedBytes
    {
        get
        {
            var manifest = Manifest;
            if (manifest is null)
            {
                return 0;
            }

            long total = 0;
            foreach (var file in manifest.Files)
            {
                var path = Path.Combine(Root, file.Key);
                if (File.Exists(path))
                {
                    total += new FileInfo(path).Length;
                }
            }

            return total;
        }
    }

    /// <summary>模型总字节数。</summary>
    public long TotalBytes => Manifest?.TotalBytes ?? 0;

    /// <summary>清单里的文件与目标大小。</summary>
    public IReadOnlyDictionary<string, ModelFile> Files => Manifest?.Files ?? new Dictionary<string, ModelFile>();

    /// <summary>角色参考音色是否已经就位。</summary>
    public bool HasRole(string roleId)
    {
        var path = Path.Combine(Root, "roles", roleId + ".bin");
        return File.Exists(path) && new FileInfo(path).Length > 1024;
    }

    /// <summary>
    /// 确保模型与全部角色音色都已下载。
    /// </summary>
    /// <param name="progress">进度回调，按已下载字节上报。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task EnsureAsync(
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manifest = Manifest ?? throw new VoiceSynthesisException("模型清单缺失，安装包可能不完整。");
            Directory.CreateDirectory(Root);

            var tasks = new List<DownloadItem>();
            foreach (var file in manifest.Files)
            {
                tasks.Add(new DownloadItem(
                    ModelBaseUrl + file.Key,
                    Path.Combine(Root, file.Key),
                    file.Value.Bytes,
                    file.Value.Sha256));
            }

            foreach (var file in TokenizerFiles)
            {
                tasks.Add(new DownloadItem(ModelBaseUrl + file, Path.Combine(Root, file), 0, null));
            }

            foreach (var role in VoiceCatalog.Roles)
            {
                tasks.Add(new DownloadItem(
                    VoiceBaseUrl + role.Id + ".bin",
                    Path.Combine(Root, "roles", role.Id + ".bin"),
                    0,
                    null));
            }

            var pending = tasks
                .Where(t => !IsFileComplete(t.Path, t.Bytes))
                .ToList();

            if (pending.Count == 0)
            {
                progress?.Report(new ModelDownloadProgress(tasks.Count, tasks.Count, DownloadedBytes, TotalBytes));
                return;
            }

            _logger.LogInformation(
                "开始下载语音模型：{Pending} 个文件，已就绪 {Done}/{Total}",
                pending.Count,
                tasks.Count - pending.Count,
                tasks.Count);

            long completedBytes = DownloadedBytes;
            var counter = 0;
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = 6,
                CancellationToken = cancellationToken
            };

            await Parallel.ForEachAsync(pending, options, async (item, token) =>
            {
                await DownloadOneAsync(item, token).ConfigureAwait(false);
                var done = Interlocked.Increment(ref counter);
                var bytes = Interlocked.Add(ref completedBytes, item.Bytes);
                progress?.Report(new ModelDownloadProgress(done, pending.Count, bytes, TotalBytes));
            }).ConfigureAwait(false);

            _logger.LogInformation("语音模型下载完成：{Root}", Root);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// 同步读取角色参考音色（预提取的 token / 特征 / speaker 向量）。
    /// </summary>
    /// <param name="roleId">角色标识。</param>
    public RoleReference ReadRole(string roleId)
    {
        var path = Path.Combine(Root, "roles", roleId + ".bin");
        if (!File.Exists(path))
        {
            throw new VoiceSynthesisException($"角色音色 {roleId} 还没有下载。");
        }

        return RoleReference.Parse(File.ReadAllBytes(path));
    }

    private bool IsFileComplete(string path, long expectedBytes)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        var length = new FileInfo(path).Length;
        if (expectedBytes > 0)
        {
            return length == expectedBytes;
        }

        return length > 1024;
    }

    private async Task DownloadOneAsync(DownloadItem item, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(item.Path)!);
        var part = item.Path + ".part";

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var response = await _httpClient
                    .GetAsync(item.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                response.EnsureSuccessStatusCode();

                await using (var target = new FileStream(
                    part,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    1024 * 1024,
                    useAsync: true))
                {
                    await response.Content.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }

                var length = new FileInfo(part).Length;
                if (item.Bytes > 0 && length != item.Bytes)
                {
                    throw new IOException($"文件大小不符：期望 {item.Bytes}，实际 {length}");
                }

                if (!string.IsNullOrEmpty(item.Sha256) && item.Bytes > 0)
                {
                    var actual = await ComputeSha256Async(part, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(actual, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new IOException("SHA256 校验不一致");
                    }
                }

                File.Move(part, item.Path, overwrite: true);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "下载 {File} 失败（第 {Attempt} 次）", item.Url, attempt + 1);
                try
                {
                    if (File.Exists(part))
                    {
                        File.Delete(part);
                    }
                }
                catch (Exception)
                {
                    // 清理失败不影响重试
                }

                if (attempt == 2)
                {
                    throw new VoiceSynthesisException($"下载 {Path.GetFileName(item.Path)} 失败：{exception.Message}", exception);
                }

                await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private CosyVoiceManifest? Manifest
    {
        get
        {
            if (_manifest is not null)
            {
                return _manifest;
            }

            var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Voice", "cosyvoice3-manifest.json");
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                _manifest = JsonSerializer.Deserialize<CosyVoiceManifest>(File.ReadAllText(path), new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "读取模型清单失败");
            }

            return _manifest;
        }
    }

    private sealed record DownloadItem(string Url, string Path, long Bytes, string? Sha256);
}

/// <summary>模型清单里的一条文件记录。</summary>
public sealed class ModelFile
{
    [JsonPropertyName("bytes")]
    public long Bytes { get; init; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; init; } = string.Empty;
}

/// <summary>模型清单。</summary>
public sealed class CosyVoiceManifest
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("sampleRate")]
    public int SampleRate { get; init; } = 24000;

    [JsonPropertyName("totalBytes")]
    public long TotalBytes { get; init; }

    [JsonPropertyName("config")]
    public CosyVoiceConfig Config { get; init; } = new();

    [JsonPropertyName("files")]
    public Dictionary<string, ModelFile> Files { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>推理参数，和上游 manifest 的 config 字段一一对应。</summary>
public sealed class CosyVoiceConfig
{
    [JsonPropertyName("hiddenSize")]
    public int HiddenSize { get; init; } = 896;

    [JsonPropertyName("layers")]
    public int Layers { get; init; } = 24;

    [JsonPropertyName("kvHeads")]
    public int KvHeads { get; init; } = 2;

    [JsonPropertyName("headSize")]
    public int HeadSize { get; init; } = 64;

    [JsonPropertyName("speechTokens")]
    public int SpeechTokens { get; init; } = 6761;

    [JsonPropertyName("speechVocabSize")]
    public int SpeechVocabSize { get; init; } = 6561;

    [JsonPropertyName("sosTokenId")]
    public int SosTokenId { get; init; } = 6561;

    [JsonPropertyName("eosTokenId")]
    public int EosTokenId { get; init; } = 6562;

    [JsonPropertyName("taskIdTokenId")]
    public int TaskIdTokenId { get; init; } = 6563;

    [JsonPropertyName("maxContext")]
    public int MaxContext { get; init; } = 2048;

    [JsonPropertyName("vocabSize")]
    public int VocabSize { get; init; } = 151936;

    [JsonPropertyName("embedRowsPerShard")]
    public int EmbedRowsPerShard { get; init; } = 16384;

    [JsonPropertyName("promptPrefix")]
    public string PromptPrefix { get; init; } = "You are a helpful assistant.<|endofprompt|>";

    [JsonPropertyName("ditSteps")]
    public int DitSteps { get; init; } = 10;

    [JsonPropertyName("cfgRate")]
    public double CfgRate { get; init; } = 0.7;
}

/// <summary>下载进度。</summary>
/// <param name="DoneFiles">已完成文件数。</param>
/// <param name="TotalFiles">需要下载的文件数。</param>
/// <param name="DoneBytes">已下载字节数。</param>
/// <param name="TotalBytes">总字节数。</param>
public sealed record ModelDownloadProgress(int DoneFiles, int TotalFiles, long DoneBytes, long TotalBytes)
{
    /// <summary>0~1 的完成比例。</summary>
    public double Fraction => TotalFiles <= 0 ? 0 : (double)DoneFiles / TotalFiles;
}
