using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using BetterGenshinImpact.Core.Special;
using Wpf.Ui.Controls;

namespace BetterGenshinImpact.View.Windows;

/// <summary>
///     云控公告窗口。正文按 HTML 渲染，支持链接和小按钮样式；
///     外链交给系统浏览器打开，不在客户端里再开网页窗口。
/// </summary>
public partial class SpecialNoticeWindow : FluentWindow
{
    private static readonly Regex HtmlTagPattern = new(
        @"<\s*(a|button|div|span|p|br|b|strong|i|em|img|h[1-6]|ul|ol|li|table|code|pre|hr|small|section|article|video|iframe)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DangerousTagPattern = new(
        @"<\s*/

?\s*(script|iframe|object|embed|form|meta|link)\b[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly string _html;

    public SpecialNoticeWindow(IReadOnlyList<SpecialCloudNotice> notices)
    {
        InitializeComponent();
        _html = BuildHtml(notices);
        SourceInitialized += (_, _) => BetterGenshinImpact.Helpers.Ui.WindowHelper.TryApplySystemBackdrop(this);
        Loaded += (_, _) => WebpagePanel.NavigateToHtml(_html);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private static string BuildHtml(IReadOnlyList<SpecialCloudNotice> notices)
    {
        var body = new StringBuilder();
        foreach (var notice in notices)
        {
            string level = (notice.Level ?? "info").ToLowerInvariant();
            string badgeClass = level switch
            {
                "important" => "badge important",
                "warning" => "badge warning",
                _ => "badge",
            };
            string badgeText = level switch
            {
                "important" => "重要",
                "warning" => "提醒",
                _ => "公告",
            };

            body.Append("<section class=\"card ").Append(level).Append("\">");
            body.Append("<div class=\"head\"><span class=\"").Append(badgeClass).Append("\">")
                .Append(badgeText).Append("</span><h2>")
                .Append(WebUtility.HtmlEncode(notice.Title)).Append("</h2></div>");
            if (!string.IsNullOrWhiteSpace(notice.Body))
            {
                body.Append("<div class=\"content\">").Append(RenderBody(notice.Body)).Append("</div>");
            }

            body.Append("</section>");
        }

        string baseUrl = WebUtility.HtmlEncode(SpecialCloud.BaseUrl.TrimEnd('/') + "/");
        return $$"""
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<base href="{{baseUrl}}">
<style>
  :root { color-scheme: dark; }
  * { box-sizing: border-box; }
  html, body { margin: 0; padding: 0; background: #202020; color: #f2f2f2; }
  body {
    font-family: "Microsoft YaHei UI", "Microsoft YaHei", "Segoe UI", sans-serif;
    font-size: 14px; line-height: 1.7; padding: 14px 16px 6px;
  }
  .card {
    background: #2a2a2a; border: 1px solid #3a3a3a; border-left: 4px solid #4ea1ff;
    border-radius: 8px; padding: 14px 16px; margin-bottom: 12px;
  }
  .card.warning { border-left-color: #ffb020; }
  .card.important { border-left-color: #ff5b5b; }
  .head { display: flex; align-items: center; gap: 8px; margin-bottom: 6px; }
  h2 { font-size: 17px; margin: 0; font-weight: 600; color: #fff; }
  .badge {
    display: inline-block; font-size: 12px; line-height: 1; padding: 4px 7px;
    border-radius: 4px; background: #23415f; color: #8ec5ff; white-space: nowrap;
  }
  .badge.warning { background: #4a3a16; color: #ffcc66; }
  .badge.important { background: #522121; color: #ff9b9b; }
  .content { color: #e3e3e3; }
  .content p { margin: 0 0 10px; }
  a { color: #6cb6ff; text-decoration: none; }
  a:hover { text-decoration: underline; }
  a.btn, button.btn, .btn {
    display: inline-block; margin: 6px 8px 4px 0; padding: 8px 16px;
    border: none; border-radius: 6px; background: #3b82f6; color: #fff !important;
    font-size: 14px; font-weight: 600; text-decoration: none !important; cursor: pointer;
  }
  a.btn:hover, button.btn:hover, .btn:hover { background: #2f6fe0; }
  a.btn.secondary, button.btn.secondary, .btn.secondary { background: #555; }
  img, video { max-width: 100%; border-radius: 6px; }
  ul, ol { padding-left: 22px; margin: 6px 0 10px; }
  .muted { color: #999; font-size: 12px; }
</style>
</head>
<body>
{{body}}
<script>
  // 公告里的链接与按钮统一交给系统浏览器打开，同时支持 data-url 的 <button>
  document.addEventListener('click', function (e) {
    var el = e.target && e.target.closest ? e.target.closest('a[href], [data-url]') : null;
    if (!el) return;
    var url = el.getAttribute('href') || el.getAttribute('data-url');
    if (!url) return;
    e.preventDefault();
    window.open(url, '_blank');
  }, true);
</script>
</body>
</html>
""";
    }

    private static string RenderBody(string body)
    {
        // 含 HTML 标签就按 HTML 渲染；否则按纯文本转义并保留换行
        bool hasHtml = HtmlTagPattern.IsMatch(body);
        if (!hasHtml)
        {
            return WebUtility.HtmlEncode(body).Replace("\r\n", "\n").Replace("\n", "<br>").Replace("\r", "<br>");
        }

        return DangerousTagPattern.Replace(body, string.Empty);
    }
}
