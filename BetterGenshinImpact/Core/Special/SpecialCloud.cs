using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Infrastructure.Network;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BetterGenshinImpact.Core.Special;

/// <summary>云控接口 <c>GET /api/v1/cloud/manifest</c> 的返回。</summary>
public sealed class SpecialCloudManifest
{
    [JsonProperty("ok")] public bool Ok { get; set; }

    [JsonProperty("update")] public SpecialCloudUpdate? Update { get; set; }

    [JsonProperty("notices")] public List<SpecialCloudNotice>? Notices { get; set; }

    [JsonProperty("server_time")] public long ServerTime { get; set; }
}

/// <summary>云控下发的更新记录。</summary>
public sealed class SpecialCloudUpdate
{
    [JsonProperty("version")] public string Version { get; set; } = "";

    [JsonProperty("download_url")] public string DownloadUrl { get; set; } = "";

    [JsonProperty("fallback_url")] public string FallbackUrl { get; set; } = "";

    [JsonProperty("release_url")] public string ReleaseUrl { get; set; } = "";

    [JsonProperty("sha256")] public string Sha256 { get; set; } = "";

    [JsonProperty("size")] public long Size { get; set; }

    [JsonProperty("notes")] public string Notes { get; set; } = "";

    [JsonProperty("mandatory")] public bool Mandatory { get; set; }

    [JsonProperty("required")] public bool Required { get; set; }

    [JsonProperty("min_version")] public string MinVersion { get; set; } = "";

    [JsonProperty("published_at")] public long PublishedAt { get; set; }
}

/// <summary>云控下发的公告。正文可以是纯文本，也可以是 HTML（支持链接、按钮样式）。</summary>
public sealed class SpecialCloudNotice
{
    [JsonProperty("id")] public long Id { get; set; }

    [JsonProperty("title")] public string Title { get; set; } = "";

    [JsonProperty("body")] public string Body { get; set; } = "";

    [JsonProperty("level")] public string Level { get; set; } = "info";

    [JsonProperty("pinned")] public bool Pinned { get; set; }

    [JsonProperty("channel")] public string Channel { get; set; } = "all";

    [JsonProperty("starts_at")] public long StartsAt { get; set; }

    [JsonProperty("ends_at")] public long EndsAt { get; set; }

    [JsonProperty("updated_at")] public long UpdatedAt { get; set; }
}

/// <summary>
///     特别版云控客户端：从自建 loghub 拉取更新与公告。
///     <para>
///         云控是主渠道，GitHub Release 仍保留作兜底：云控挂了、被限流或没录记录时，
///         更新检查会退回原来的 GitHub 流程，用户不会因此完全收不到更新。
///     </para>
/// </summary>
public static class SpecialCloud
{
    private const string ManifestPath = "/api/v1/cloud/manifest";

    /// <summary>已读公告记录。放 User 下，避开上游同步脚本覆盖配置文件。</summary>
    private static string StatePath => Global.Absolute(@"User\config\special-cloud.json");

    /// <summary>当前生效的 loghub 地址，末尾不带斜杠。</summary>
    public static string BaseUrl => LogUploader.Endpoint;

    public static string ManifestUrl(string version, string channel)
    {
        return $"{BaseUrl}{ManifestPath}?version={Uri.EscapeDataString(version ?? "")}" +
               $"&channel={Uri.EscapeDataString(channel ?? "stable")}&platform=win-x64";
    }

    /// <summary>
    ///     拉一次云控清单。任何失败都返回 null，不抛异常——调用方据此回退 GitHub 检查。
    /// </summary>
    public static async Task<SpecialCloudManifest?> FetchManifestAsync(
        IHttpClientFactory httpClientFactory, string version, string channel, ILogger logger,
        CancellationToken ct = default)
    {
        try
        {
            var client = httpClientFactory.CreateClient(HttpClientNames.Default);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));

            string url = ManifestUrl(version, channel);
            string json = await client.GetStringAsync(url, cts.Token).ConfigureAwait(false);
            var manifest = JsonConvert.DeserializeObject<SpecialCloudManifest>(json);
            if (manifest is not { Ok: true })
            {
                logger.LogDebug("云控返回异常：{Url}", url);
                return null;
            }

            logger.LogDebug("云控清单来自 {Url}，更新={Version}，公告={Count} 条",
                url, manifest.Update?.Version ?? "无", manifest.Notices?.Count ?? 0);
            return manifest;
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "获取云控清单失败，回退 GitHub 检查");
            return null;
        }
    }

    /// <summary>
    ///     展示还没读过的公告。同一条公告（id + updated_at）只弹一次，
    ///     后台改了正文后 updated_at 变化，会重新提醒。
    /// </summary>
    public static async Task ShowUnreadNoticesAsync(
        IHttpClientFactory httpClientFactory, IReadOnlyList<SpecialCloudNotice>? notices, ILogger logger)
    {
        try
        {
            if (notices is not { Count: > 0 })
            {
                return;
            }

            var seen = ReadSeen();
            var unread = notices
                .Where(n => !string.IsNullOrWhiteSpace(n.Title) || !string.IsNullOrWhiteSpace(n.Body))
                .Where(n => !seen.Contains(KeyOf(n)))
                .OrderByDescending(n => n.Pinned)
                .ThenByDescending(n => n.UpdatedAt)
                .ToList();
            if (unread.Count == 0)
            {
                return;
            }

            var window = new View.Windows.SpecialNoticeWindow(unread)
            {
                Owner = System.Windows.Application.Current.MainWindow,
                WindowStartupLocation = System.Windows.WindowStartupLocation.CenterOwner,
            };
            window.ShowDialog();

            // 不管用户是点关闭还是点叉，都算看过，避免每次启动反复弹同一批
            foreach (var notice in unread)
            {
                seen.Add(KeyOf(notice));
            }

            WriteSeen(seen, notices);
            await Task.CompletedTask;
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "展示云控公告失败");
        }
    }

    private static string KeyOf(SpecialCloudNotice notice) => $"{notice.Id}:{notice.UpdatedAt}";

    private static HashSet<string> ReadSeen()
    {
        try
        {
            string path = StatePath;
            if (!File.Exists(path))
            {
                return new HashSet<string>(StringComparer.Ordinal);
            }

            var node = JObject.Parse(File.ReadAllText(path));
            var seen = node["seen"] as JObject;
            return seen == null
                ? new HashSet<string>(StringComparer.Ordinal)
                : new HashSet<string>(seen.Properties().Select(p => p.Name), StringComparer.Ordinal);
        }
        catch
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }
    }

    private static void WriteSeen(HashSet<string> seen, IReadOnlyList<SpecialCloudNotice> current)
    {
        try
        {
            // 只保留当前仍在生效的公告记录，避免文件无限增长
            var keep = new JObject();
            foreach (var notice in current)
            {
                string key = KeyOf(notice);
                if (seen.Contains(key))
                {
                    keep[key] = true;
                }
            }

            string? dir = Path.GetDirectoryName(StatePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var root = new JObject
            {
                ["seen"] = keep,
                ["updatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            File.WriteAllText(StatePath, root.ToString());
        }
        catch
        {
            // 写不了状态最多下次再提醒一次，不打断启动
        }
    }
}
