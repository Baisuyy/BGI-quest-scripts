using System;
using System.Text;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.Service.Voice;

/// <summary>
/// 把聊天文本整理成适合朗读的样子：去掉 Markdown 标记、链接、表情与括号里的旁白，
/// 合并空白，并按长度截断。
/// <para>
/// 语音时长和字数直接相关，60 秒的语音在 QQ 里已经很难听完，所以默认截到
/// <see cref="DefaultMaxChars"/> 字，超出部分用一句「后面省略」收尾。
/// </para>
/// </summary>
public static partial class VoiceTextNormalizer
{
    /// <summary>默认最长朗读字数。</summary>
    public const int DefaultMaxChars = 180;

    /// <summary>
    /// 清洗文本。
    /// </summary>
    /// <param name="text">原始文本。</param>
    /// <param name="maxChars">最长字数，0 表示不截断。</param>
    public static string Normalize(string? text, int maxChars = DefaultMaxChars)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var value = text;

        // 代码块整体丢掉：读出来只会是一串符号
        value = CodeBlockRegex().Replace(value, " ");

        // 链接与图片语法
        value = MarkdownLinkRegex().Replace(value, "$1");
        value = UrlRegex().Replace(value, " ");

        // 表情、装饰符号
        value = EmojiRegex().Replace(value, " ");

        // 括号里的动作/旁白，例如「（笑）」「[叹气]」，读出来很出戏
        value = BracketRegex().Replace(value, " ");

        // Markdown 标题、列表、引用、加粗符号
        value = MarkdownMarkRegex().Replace(value, " ");

        // 连续空白与换行压成一句
        value = WhitespaceRegex().Replace(value, " ").Trim();

        if (value.Length == 0)
        {
            return string.Empty;
        }

        if (maxChars > 0 && value.Length > maxChars)
        {
            value = value[..maxChars].TrimEnd('，', '、', ',', ' ') + "……后面省略。";
        }

        return value;
    }

    /// <summary>
    /// 判断一段文本有没有可读内容（纯符号或纯数字会被合成引擎拒绝）。
    /// </summary>
    public static bool HasSpeakableContent(string text)
    {
        foreach (var c in text)
        {
            if (char.IsLetterOrDigit(c) && !char.IsWhiteSpace(c))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"```[\s\S]*?```", RegexOptions.Compiled)]
    private static partial Regex CodeBlockRegex();

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled)]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"https?://\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"[\u0000-\u001F\u007F]|[\uD800-\uDFFF]|[\u2600-\u27BF]|[\uFE00-\uFE0F]|[\uE000-\uF8FF]", RegexOptions.Compiled)]
    private static partial Regex EmojiRegex();

    [GeneratedRegex(@"[（(【\[][^）)】\]]{0,30}[）)】\]]", RegexOptions.Compiled)]
    private static partial Regex BracketRegex();

    [GeneratedRegex(@"[#*`>~_|]", RegexOptions.Compiled)]
    private static partial Regex MarkdownMarkRegex();

    [GeneratedRegex(@"\s+", RegexOptions.Compiled)]
    private static partial Regex WhitespaceRegex();
}
