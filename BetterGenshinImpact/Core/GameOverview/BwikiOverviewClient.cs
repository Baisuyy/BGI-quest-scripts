using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.Core.GameOverview;

/// <summary>
///     BWiki 抓取客户端。三个页面并行请求，任一失败只影响对应部分。
///     <para>
///         <b>已停用</b>：首页一览的数据源在 2026-11-30 换成了狛荷屋
///         （<see cref="KomaniyaOverviewClient" />），这里不再被调用。
///         保留是为了对照原来的字段含义和回退路径；BWiki 的解包 / 头像 / 武器图地址仍在用。
///     </para>
///     <para>
///         只用 MediaWiki 的公开 api.php，不需要登录。首页返回的是渲染后的 HTML（约 450 KB，
///         gzip 后不到 100 KB），版本页返回 wikitext，几十 KB。
///     </para>
/// </summary>
public sealed class BwikiOverviewClient
{
    private const string Api = "https://wiki.biligame.com/ys/api.php";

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

    private static readonly string[] UserAgents =
    [
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Safari/537.36",
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) BetterGI-Special-GameOverview"
    ];

    /// <summary>
    ///     一次拿最近若干期卡池。角色、武器、集录三种池子都在「分类:祈愿」下，
    ///     用 OR 语法（<c>[[分类:A||分类:B]]</c>）反而查不出东西，只能这样查。
    /// </summary>
    private const string PoolQuery =
        "[[分类:祈愿]]|?祈愿名称|?UP角色|?UP武器|?开始时间|?结束时间|sort=开始时间|order=desc|limit=40";

    /// <summary>拉一次完整数据。失败会抛异常，由调用方决定回落到缓存还是内置数据。</summary>
    public async Task<GameOverviewData> FetchAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // 首页（活动时间的唯一来源）、版本表、危战、深渊祝福、剧诗期次、卡池结构化查询，全部并行。
        var homeTask = ParsePageAsync("首页", "text", cancellationToken);
        var versionTask = ParsePageAsync("版本历史", "wikitext", cancellationToken);
        var warTask = ParsePageAsync("幽境危战/7.X", "wikitext", cancellationToken);
        var abyssTask = ParsePageAsync("渊月螺旋", "wikitext", cancellationToken);
        var theaterTask = ParsePageAsync("幻想真境剧诗/当期", "wikitext", cancellationToken);
        var poolTask = AskAsync(PoolQuery, cancellationToken);

        var home = await homeTask.ConfigureAwait(false);
        if (string.IsNullOrEmpty(home))
        {
            throw new InvalidOperationException("BWiki 首页返回空内容");
        }

        var (homePools, activities) = BwikiOverviewParser.ParseHome(home, now);
        var sources = new List<string> { "首页" };

        var versions = new List<(string Number, string Title, string Event, DateTimeOffset Start)>();
        try
        {
            var wikitext = await versionTask.ConfigureAwait(false);
            if (!string.IsNullOrEmpty(wikitext))
            {
                versions = BwikiOverviewParser.ParseVersions(wikitext);
                // 只保留近两年的版本，避免把 1.0 到现在全部塞进内存
                versions.RemoveAll(v => v.Start < now.AddYears(-2));
                sources.Add("版本历史");
            }
        }
        catch
        {
            // 版本页失败不影响卡池/活动
        }

        var version = BwikiOverviewParser.BuildVersion(versions, now);

        // 卡池优先用 SMW 的结构化结果（有 UP 名单、有上一期），失败再退回首页解析的。
        var pools = homePools;
        var previousPools = new List<GachaPoolInfo>();
        try
        {
            var json = await poolTask.ConfigureAwait(false);
            if (!string.IsNullOrEmpty(json))
            {
                var (current, previous) = BwikiOverviewParser.ParseAskPools(json, now);
                if (current.Count > 0)
                {
                    pools = current;
                    previousPools = previous;
                    sources.Add("祈愿(ask)");
                }
            }
        }
        catch
        {
            // 结构化查询失败就用首页那份
        }

        WarWindow? war = null;
        try
        {
            var warText = await warTask.ConfigureAwait(false);
            if (!string.IsNullOrEmpty(warText))
            {
                war = BwikiOverviewParser.ParseWar(warText);
                if (war is not null) sources.Add("幽境危战/7.X");
            }
        }
        catch
        {
            // 危战页失败就按版本推算
        }

        AbyssInfo? abyss = null;
        try
        {
            var abyssText = await abyssTask.ConfigureAwait(false);
            if (!string.IsNullOrEmpty(abyssText))
            {
                abyss = BwikiOverviewParser.ParseAbyss(abyssText);
                if (abyss is not null) sources.Add("渊月螺旋");
            }
        }
        catch
        {
            // 拿不到就退回「每月 16 日」的规则
        }

        (string Period, DateTimeOffset Start)? theater = null;
        try
        {
            var theaterText = await theaterTask.ConfigureAwait(false);
            if (!string.IsNullOrEmpty(theaterText))
            {
                theater = BwikiOverviewParser.ParseTheater(theaterText);
                if (theater is not null) sources.Add("幻想真境剧诗/当期");
            }
        }
        catch
        {
            // 同上，退回规则推算
        }

        var challenges = BwikiOverviewParser.BuildChallenges(now, war, abyss, theater, version);
        var preview = await FetchPreviewAsync(version, sources, cancellationToken).ConfigureAwait(false);

        return new GameOverviewData
        {
            SchemaVersion = 2,
            FetchedAt = now,
            Source = "bwiki",
            Version = version,
            Pools = pools,
            PreviousPools = previousPools,
            Activities = activities,
            Challenges = challenges,
            Preview = preview,
            Sources = sources
        };
    }

    /// <summary>前瞻直播页：页面名带版本号，所以得先解析出版本表才知道拉哪一页。</summary>
    private async Task<PreviewInfo?> FetchPreviewAsync(GameVersionInfo? version, List<string> sources,
        CancellationToken cancellationToken)
    {
        if (version is null || string.IsNullOrEmpty(version.Number)) return null;

        var page = $"原神{version.Number}版本前瞻直播总结";
        try
        {
            var wikitext = await ParsePageAsync(page, "wikitext", cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(wikitext)) return null;

            var preview = BwikiOverviewParser.ParsePreview(wikitext, version.Number,
                $"https://wiki.biligame.com/ys/{Uri.EscapeDataString(page)}");
            if (preview is not null) sources.Add(page);
            return preview;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>跑一次 SMW 的 <c>action=ask</c>，返回原始 JSON 交给解析器。</summary>
    private static async Task<string?> AskAsync(string query, CancellationToken cancellationToken)
    {
        var url = $"{Api}?action=ask&query={Uri.EscapeDataString(query)}&format=json";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", UserAgents[0]);
        request.Headers.TryAddWithoutValidation("Referer", "https://wiki.biligame.com/ys/");

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) return null;

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string?> ParsePageAsync(string page, string prop, CancellationToken cancellationToken)
    {
        var url = $"{Api}?action=parse&page={Uri.EscapeDataString(page)}&prop={prop}&format=json&formatversion=2";

        Exception? last = null;
        foreach (var agent in UserAgents)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", agent);
                request.Headers.TryAddWithoutValidation("Referer", "https://wiki.biligame.com/ys/");

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    last = new HttpRequestException($"HTTP {(int)response.StatusCode}");
                    continue;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(json);
                if (!document.RootElement.TryGetProperty("parse", out var parse))
                {
                    return null;
                }

                return parse.TryGetProperty(prop, out var value) ? value.GetString() : null;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                last = e;
            }
        }

        if (last is not null) throw last;
        return null;
    }
}
