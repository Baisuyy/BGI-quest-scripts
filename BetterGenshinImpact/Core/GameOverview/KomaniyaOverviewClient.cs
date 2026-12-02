using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;

namespace BetterGenshinImpact.Core.GameOverview;

/// <summary>
///     狛荷屋（Komaniya）首页数据客户端。
///     <para>
///         数据是 B 站「更好的原神·狛荷屋」的静态快照 <c>data/home.json</c>：
///         版本号、当期祈愿（含 UP 角色/武器 ID）、活动排期、前瞻节目。
///         资源路径带构建号，所以先读一次 B 站入口页拿到当前构建号，再拼数据地址；
///         构建号缓存 12 小时，取不到就退回上一次成功的值。
///     </para>
///     <para>
///         快照时间不带时区，按国服 UTC+8 解释（见 <see cref="KomaniyaOverviewMapper" />）。
///     </para>
/// </summary>
public sealed class KomaniyaOverviewClient
{
    private const string EntryUrl = "https://www.bilibili.com/toy/Komaniya";
    private const string DataRoot = "https://www.bilibilitoy.com/toy/Komaniya";

    /// <summary>入口页里 iframe 的地址形如 <c>.../toy/Komaniya/58414416002048-v68924/index.html</c>。</summary>
    private static readonly Regex BuildPattern =
        new(@"bilibilitoy\.com/toy/Komaniya/([A-Za-z0-9_-]+)/index\.html", RegexOptions.Compiled);

    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
    })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private string? _build;
    private DateTimeOffset _buildAt;

    /// <summary>拉一次完整快照。失败抛异常，由调用方决定继续用缓存还是内置数据。</summary>
    public async Task<GameOverviewData> FetchAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var build = await ResolveBuildAsync(now, cancellationToken).ConfigureAwait(false);
        var home = await GetHomeAsync(build, cancellationToken).ConfigureAwait(false);

        if (home?.Events is not { Count: > 0 })
        {
            throw new InvalidOperationException("狛荷屋首页数据里没有事件");
        }

        var index = LoadIndex();
        return KomaniyaOverviewMapper.Map(home, index, now);
    }

    private async Task<string> ResolveBuildAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_build is not null && now - _buildAt < TimeSpan.FromHours(12)) return _build;

        var cached = ReadCachedBuild();
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, EntryUrl);
            request.Headers.TryAddWithoutValidation("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Safari/537.36");

            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var html = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var match = BuildPattern.Match(html);
                if (match.Success)
                {
                    _build = match.Groups[1].Value;
                    _buildAt = now;
                    WriteCachedBuild(_build, now);
                    return _build;
                }
            }
        }
        catch
        {
            // 网络问题 / 页面改版都落到缓存
        }

        if (cached.Build is not null)
        {
            _build = cached.Build;
            _buildAt = cached.At;
            return _build;
        }

        throw new InvalidOperationException("拿不到狛荷屋的构建号，入口页结构可能变了");
    }

    private static async Task<KomaniyaHome?> GetHomeAsync(string build, CancellationToken cancellationToken)
    {
        // 正常是 .json.gz（内容可能已被 CDN 解成明文 JSON），老版本才是 .json
        foreach (var name in new[] { "home.json.gz", "home.json" })
        {
            var url = $"{DataRoot}/{build}/data/{name}";
            using var response = await Http.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) continue;

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return ParseJson<KomaniyaHome>(bytes);
        }

        throw new HttpRequestException($"狛荷屋数据文件取不到（构建号 {build}）");
    }

    private static T? ParseJson<T>(byte[] bytes)
    {
        // 文件本身可能是 gzip；Content-Encoding 的情况 HttpClient 已经解过了
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
        {
            using var input = new MemoryStream(bytes);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            return JsonSerializer.Deserialize<T>(gzip, JsonOptions);
        }

        return JsonSerializer.Deserialize<T>(bytes, JsonOptions);
    }

    /// <summary>随程序打包的 ID 索引，缺失说明安装不完整，直接报错比默默显示空卡池好。</summary>
    private static KomaniyaIndex LoadIndex()
    {
        var path = Path.Combine(Global.StartUpPath, "Core", "GameOverview", "Assets", "komaniya-index.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("缺少狛荷屋 ID 索引 komaniya-index.json", path);
        }

        var index = JsonSerializer.Deserialize<KomaniyaIndex>(File.ReadAllText(path), JsonOptions);
        return index ?? throw new InvalidOperationException("狛荷屋 ID 索引解析失败");
    }

    private static string CachePath => Path.Combine(Global.StartUpPath, "User", "GameOverview", "komaniya-build.txt");

    private static (string? Build, DateTimeOffset At) ReadCachedBuild()
    {
        try
        {
            if (!File.Exists(CachePath)) return (null, default);
            var lines = File.ReadAllLines(CachePath);
            if (lines.Length < 2) return (null, default);
            var build = lines[0].Trim();
            if (build.Length == 0) return (null, default);
            return DateTimeOffset.TryParse(lines[1].Trim(), out var at) ? (build, at) : (build, default);
        }
        catch
        {
            return (null, default);
        }
    }

    private static void WriteCachedBuild(string build, DateTimeOffset now)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            File.WriteAllLines(CachePath, [build, now.ToString("O")]);
        }
        catch
        {
            // 缓存写不进去只影响下次启动多一次请求
        }
    }
}
