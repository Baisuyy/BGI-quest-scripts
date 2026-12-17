using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Core.GameOverview;

/// <summary>
///     首页「游戏一览」的数据服务：缓存、后台刷新、头像下载。
///     <para>
///         显示顺序永远是「先用已有数据渲染，再后台更新」：启动时读本地缓存，
///         没有缓存就用打包的内置数据，然后异步去狛荷屋拉最新的一份。
///         这样断网也不会白屏，联网时又能自动跟上换池。
///     </para>
/// </summary>
public sealed class GameOverviewService
{
    private static readonly Lazy<GameOverviewService> LazyInstance = new(() => new GameOverviewService());

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static readonly HttpClient AvatarHttp = CreateAvatarClient();

    private static readonly ILogger Logger = App.GetLogger<GameOverviewService>();

    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ConcurrentDictionary<string, Task<string?>> _avatarTasks = new();

    private static readonly Lazy<Task<Dictionary<string, string>>> RoleIconIndex =
        new(LoadRoleIconIndexAsync);
    private readonly KomaniyaOverviewClient _client = new();
    private readonly BwikiOverviewClient _wikiClient = new();

    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;

    private GameOverviewService()
    {
    }

    private static HttpClient CreateAvatarClient()
    {
        var client = new HttpClient(new HttpClientHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0 Safari/537.36");
        return client;
    }

    public static GameOverviewService Instance => LazyInstance.Value;

    /// <summary>当前快照，可能为 null（还没加载完）。</summary>
    public GameOverviewData? Data { get; private set; }

    /// <summary>最近一次失败的简短原因，成功时清空。</summary>
    public string? LastError { get; private set; }

    public bool IsRefreshing { get; private set; }

    /// <summary>数据变化（加载完、刷新完、头像下载完）时触发，可能在后台线程。</summary>
    public event Action? Changed;

    private static string Root => Path.Combine(Global.StartUpPath, "User", "GameOverview");

    private static string CachePath => Path.Combine(Root, "cache.json");

    private static string AvatarDir => Path.Combine(Root, "avatars");

    /// <summary>随程序打包的角色头像（观测枢抓取，见 tools/game-overview/build_avatars.py）。</summary>
    private static string AvatarAssetDir => Path.Combine(Global.StartUpPath, "Core", "GameOverview", "Assets", "avatars");

    private static string WeaponAssetDir => Path.Combine(Global.StartUpPath, "Core", "GameOverview", "Assets", "weapons");

    private static string WeaponIconDir => Path.Combine(Root, "weapons");

    /// <summary>内置兜底数据，打包在输出目录的 GameTask/GenshinDatabase/Assets 下。</summary>
    private static string SeedPath => Path.Combine(Global.StartUpPath, "GameTask", "GenshinDatabase", "Assets", "game-overview.json");

    /// <summary>
    ///     首次进入首页时调用：同步读缓存（很快），需要时再后台刷新。
    /// </summary>
    public void EnsureLoaded()
    {
        if (Data is null)
        {
            var cached = TryReadFile(CachePath);
            if (cached is not null)
            {
                Data = Normalize(cached);
                RaiseChanged();
            }
            else
            {
                var seed = TryReadFile(SeedPath);
                if (seed is not null)
                {
                    Data = Normalize(seed);
                    RaiseChanged();
                }
            }
        }

        // 缓存超过 30 分钟就顺手刷新一次；失败静默，界面继续用旧数据。
        // 失败后再给 5 分钟冷却，免得每次切回首页都去撞一次限流。
        var fetched = Data?.FetchedAt;
        var stale = fetched is null || DateTimeOffset.Now - fetched > TimeSpan.FromMinutes(30);
        if (stale && DateTimeOffset.Now - _lastAttempt > TimeSpan.FromMinutes(5))
        {
            _ = RefreshAsync(false);
        }
    }

    public async Task RefreshAsync(bool userInitiated)
    {
        if (!await _refreshGate.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            IsRefreshing = true;
            RaiseChanged();

            var now = DateTimeOffset.Now;
            _lastAttempt = now;
            var data = await FetchLatestAsync(now).ConfigureAwait(false);

            data = Normalize(data);
            Data = data;
            LastError = null;
            WriteCache(data);
        }
        catch (Exception e)
        {
            LastError = e.Message;
            if (userInitiated && Data is null)
            {
                RaiseChanged();
            }
        }
        finally
        {
            IsRefreshing = false;
            _refreshGate.Release();
            RaiseChanged();
        }
    }

    /// <summary>
    ///     先取狛荷屋快照；如果它还没有当前正在进行的卡池（版本刚更新时常见），
    ///     回退到 BWiki 的卡池与版本页，避免首页「当期祈愿」停在上一期。
    ///     狛荷屋失败时也走 BWiki 兜底。
    /// </summary>
    private async Task<GameOverviewData> FetchLatestAsync(DateTimeOffset now)
    {
        GameOverviewData? komaniya = null;
        Exception? komaniyaError = null;

        try
        {
            var data = await _client.FetchAsync(now).ConfigureAwait(false);
            if (data.Pools.Count > 0 || data.Activities.Count > 0)
            {
                komaniya = data;
                if (HasActiveWish(data, now)) return data;
            }
        }
        catch (Exception e)
        {
            komaniyaError = e;
        }

        try
        {
            var wiki = await _wikiClient.FetchAsync(now).ConfigureAwait(false);
            if (HasActiveWish(wiki, now)
                || (komaniya is null && (wiki.Pools.Count > 0 || wiki.Activities.Count > 0)))
            {
                Logger.LogInformation("狛荷屋数据没有进行中的卡池，已回退 BWiki 获取游戏一览");
                return wiki;
            }
        }
        catch (Exception wikiError)
        {
            Logger.LogWarning(wikiError, "BWiki 兜底获取游戏一览失败");
        }

        if (komaniya is not null) return komaniya;
        throw komaniyaError ?? new InvalidOperationException("没有解析到卡池或活动");
    }

    /// <summary>当前时间是否落在某一期卡池的开放区间内。</summary>
    private static bool HasActiveWish(GameOverviewData data, DateTimeOffset now)
        => data.Pools.Any(p => p.Start is { } start && p.End is { } end && start <= now && now < end);

    /// <summary>
    ///     长时间没联网时，缓存里的挑战时间会全部过期。这里用官方规则重新算一遍，
    ///     保证「深境螺旋/剧诗」的倒计时不会停在上个月。
    /// </summary>
    private static GameOverviewData Normalize(GameOverviewData data)
    {
        var now = DateTimeOffset.Now;

        // 缓存里的挑战已经过期（比如跨月了）就按规则重算一遍，避免界面停在上一期。
        // 重算时把还能用的那几项原样带回去——危战的爆发期、深渊的祝福正文都是抓来的，
        // 规则推不出来，丢了就只能等下次联网。
        var stale = data.Challenges.Count == 0
                    || data.Challenges.Any(c => c.Key != "war" && c.End is not null && c.End < now);
        if (stale)
        {
            var existingWar = data.Challenges.FirstOrDefault(c => c.Key == "war");
            var war = existingWar?.Start is { } ws && existingWar.End is { } we && we > now
                ? new WarWindow(ws, we, existingWar.Period, existingWar.BurstEnd)
                : null;

            var existingAbyss = data.Challenges.FirstOrDefault(c => c.Key == "abyss");
            var abyss = existingAbyss?.Start is { } abs && existingAbyss.End is { } abe && abe > now
                ? new AbyssInfo(existingAbyss.Period, abs, abe, existingAbyss.Buff)
                : null;

            var existingTheater = data.Challenges.FirstOrDefault(c => c.Key == "theater");
            (string Period, DateTimeOffset Start)? theater =
                existingTheater?.Start is { } ts && existingTheater.End is { } te && te > now
                    ? (existingTheater.Period, ts)
                    : null;

            data.Challenges = BwikiOverviewParser.BuildChallenges(now, war, abyss, theater, data.Version);
        }

        return data;
    }

    private static GameOverviewData? TryReadFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<GameOverviewData>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private static void WriteCache(GameOverviewData data)
    {
        try
        {
            Directory.CreateDirectory(Root);
            File.WriteAllText(CachePath, JsonSerializer.Serialize(data, JsonOptions));
        }
        catch
        {
            // 写缓存失败只影响下次启动速度，不影响当前显示
        }
    }

    /// <summary>
    ///     本地是否已经有这个角色的头像。有就同步返回路径，界面可以立刻画出来，
    ///     不用等一次异步回调（否则每次切回首页都会先闪一下首字占位）。
    ///     <para>
    ///         先看随程序打包的 <c>Core/GameOverview/Assets/avatars</c>（观测枢抓的 160px 头像，
    ///         覆盖全部角色，断网也有图），再看运行时下载到 <c>User/GameOverview/avatars</c> 的增量。
    ///     </para>
    /// </summary>
    public string? TryGetCachedAvatarPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var safe = SafeAvatarName(name);

        var bundled = Path.Combine(AvatarAssetDir, $"{safe}.png");
        if (File.Exists(bundled) && new FileInfo(bundled).Length > 1024) return bundled;

        var file = Path.Combine(AvatarDir, $"{safe}.png");
        return File.Exists(file) && new FileInfo(file).Length > 1024 ? file : null;
    }

    private static string SafeAvatarName(string name)
        => string.Concat(name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));

    /// <summary>
    ///     取角色头像（BWiki 的 <c>Special:FilePath</c>，会 302 到实际图片）。
    ///     同一个人只下一次，下载失败返回 null，界面用首字占位。
    /// </summary>
    public Task<string?> GetAvatarAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Task.FromResult<string?>(null);

        // 打包资源命中就不用进异步队列，省一次调度
        if (TryGetCachedAvatarPath(name) is { } hit) return Task.FromResult<string?>(hit);

        return LoadAvatarAsync(name);
    }

    private async Task<string?> LoadAvatarAsync(string name)
    {
        var task = _avatarTasks.GetOrAdd(name, n => Task.Run(async () =>
        {
            try
            {
                var safe = SafeAvatarName(n);
                var file = Path.Combine(AvatarDir, $"{safe}.png");
                if (File.Exists(file) && new FileInfo(file).Length > 1024)
                {
                    return file;
                }

                Directory.CreateDirectory(AvatarDir);

                // 第一路：BWiki。Special:FilePath 会 302 到 patchwiki，带 Referer 能少踩一半 WAF。
                var wikiUrl = $"https://wiki.biligame.com/ys/Special:FilePath/{Uri.EscapeDataString(n)}.png";
                if (await TryDownloadAsync(wikiUrl, file, referer: "https://wiki.biligame.com/ys/").ConfigureAwait(false))
                {
                    RaiseChanged();
                    return file;
                }

                // 第二路：观测枢。包里没打包的新角色（下个版本刚上、还没重新发版）走这里，
                // 官方 CDN 没有 WAF，比 BWiki 稳。
                if (await TryGetObservedIconAsync(n).ConfigureAwait(false) is { } icon
                    && await TryDownloadAsync(icon, file, referer: null).ConfigureAwait(false))
                {
                    RaiseChanged();
                    return file;
                }

                return null;
            }
            catch
            {
                return null;
            }
        }));

        var path = await task.ConfigureAwait(false);

        // 失败不留在字典里，否则断网一次就永远不再尝试
        if (path is null)
        {
            _avatarTasks.TryRemove(name, out _);
        }

        return path;
    }

    /// <summary>
    ///     武器图标的本地路径。随包的是 <c>核心流程/Assets/weapons</c> 下 128px 透明底立绘，
    ///     运行时下载的落在 <c>User/GameOverview/weapons</c>。
    /// </summary>
    public string? TryGetCachedWeaponIconPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var safe = SafeAvatarName(name);

        var bundled = Path.Combine(WeaponAssetDir, $"{safe}.png");
        if (File.Exists(bundled) && new FileInfo(bundled).Length > 1024) return bundled;

        var file = Path.Combine(WeaponIconDir, $"{safe}.png");
        return File.Exists(file) && new FileInfo(file).Length > 1024 ? file : null;
    }

    /// <summary>
    ///     取武器图标。随包没覆盖到的新武器（刚进池、还没重新发版）走 BWiki，
    ///     文件名叫「无背景-武器-&lt;名&gt;.png」——少了这个前缀就是 404。
    /// </summary>
    public Task<string?> GetWeaponIconAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Task.FromResult<string?>(null);

        if (TryGetCachedWeaponIconPath(name) is { } hit) return Task.FromResult<string?>(hit);

        return LoadWeaponIconAsync(name);
    }

    private async Task<string?> LoadWeaponIconAsync(string name)
    {
        // 和角色共用任务字典，靠前缀分开：角色名里不会有冒号
        var key = "weapon:" + name;

        var task = _avatarTasks.GetOrAdd(key, _ => Task.Run(async () =>
        {
            try
            {
                var safe = SafeAvatarName(name);
                var file = Path.Combine(WeaponIconDir, $"{safe}.png");
                if (File.Exists(file) && new FileInfo(file).Length > 1024) return file;

                Directory.CreateDirectory(WeaponIconDir);

                var url = "https://wiki.biligame.com/ys/Special:FilePath/"
                          + Uri.EscapeDataString($"无背景-武器-{name}") + ".png";
                if (!await TryDownloadAsync(url, file, referer: "https://wiki.biligame.com/ys/").ConfigureAwait(false))
                {
                    return null;
                }

                RaiseChanged();
                return file;
            }
            catch
            {
                return null;
            }
        }));

        var path = await task.ConfigureAwait(false);

        if (path is null)
        {
            _avatarTasks.TryRemove(key, out _);
        }

        return path;
    }

    /// <summary>下载一张图到 <paramref name="file" />，成功才落盘，失败不覆盖旧文件。</summary>
    private static async Task<bool> TryDownloadAsync(string url, string file, string? referer)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (referer is not null) request.Headers.Referrer = new Uri(referer);

            using var response = await AvatarHttp.SendAsync(request).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return false;

            var bytes = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);

            // 被 WAF 拦下来时返回的是 567 + 一张 HTML，长度也不小，必须验 PNG 魔数，
            // 否则会把错误页当头像存下来，界面变成一块空白。
            if (bytes.Length < 1024 || !IsPng(bytes)) return false;

            var tmp = file + ".tmp";
            await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
            File.Move(tmp, file, true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    ///     观测枢角色频道（channel_id=25）的「角色名 → 图标」索引，整个进程只拉一次。
    ///     和 tools/game-overview/build_avatars.py 用的是同一个接口，保证两边认得同一批名字。
    /// </summary>
    private static async Task<string?> TryGetObservedIconAsync(string name)
    {
        try
        {
            var index = await RoleIconIndex.Value.ConfigureAwait(false);
            return index.TryGetValue(name, out var icon) ? icon : null;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, string>> LoadRoleIconIndexAsync()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var response = await AvatarHttp
                .GetAsync("https://api-takumi-static.mihoyo.com/common/blackboard/ys_obc/v1/home/content/list?app_sn=ys_obc&channel_id=25")
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return map;

            var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("data", out var data)) return map;
            if (!data.TryGetProperty("list", out var channels)) return map;

            foreach (var channel in channels.EnumerateArray())
            {
                if (!channel.TryGetProperty("list", out var items)) continue;
                foreach (var item in items.EnumerateArray())
                {
                    var title = item.TryGetProperty("title", out var t) ? t.GetString() : null;
                    var icon = item.TryGetProperty("icon", out var i) ? i.GetString() : null;
                    if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(icon)) continue;

                    // 「达妮卡【预告】」这类宣传后缀要去掉才对得上卡池里的名字
                    var clean = Regex.Replace(title.Trim(), "【[^】]*】$", "").Trim();
                    if (clean.Length > 0) map[clean] = icon;
                }
            }
        }
        catch
        {
            // 拿不到就当作没有这路兜底，界面继续用首字占位
        }

        return map;
    }

    private static bool IsPng(byte[] bytes)
        => bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch
        {
            // 订阅方异常不该把服务带崩
        }
    }
}
