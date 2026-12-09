using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterGenshinImpact.Service.Voice;

/// <summary>
/// 一个可用的角色音色。
/// <para>
/// 数据来自 B 站「提瓦特神之嘴」玩具的音色池，共 119 个角色；<see cref="Id"/> 与 CosyVoice3
/// 参考音色文件同名（<c>roles/{id}.bin</c>），换成本地模型时直接按这个 id 取参考特征。
/// </para>
/// </summary>
public sealed class VoiceRole
{
    /// <summary>音色标识，例如 <c>dendro_077</c>。</summary>
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    /// <summary>角色名，例如「绮良良」。</summary>
    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    /// <summary>元素类型：anemo/geo/electro/dendro/hydro/pyro/cryo。</summary>
    [JsonPropertyName("element")]
    public string Element { get; init; } = string.Empty;

    /// <summary>头像角标用的单字。</summary>
    [JsonPropertyName("badge")]
    public string Badge { get; init; } = string.Empty;

    /// <summary>性别推断，只用于挑选近似的在线音色。</summary>
    [JsonPropertyName("gender")]
    public string Gender { get; init; } = "F";

    /// <summary>Edge 朗读音色短名。</summary>
    [JsonPropertyName("edge")]
    public string EdgeVoice { get; init; } = "zh-CN-XiaoxiaoNeural";

    /// <summary>常见别名，例如「雷神」对应「雷电将军」。</summary>
    [JsonPropertyName("aliases")]
    public IReadOnlyList<string> Aliases { get; init; } = Array.Empty<string>();

    /// <summary>
    /// 参考音对应的原文。CosyVoice3 靠这段文本和参考特征对齐音色，
    /// 换角色时必须一起换，否则会串音。
    /// </summary>
    [JsonPropertyName("promptText")]
    public string PromptText { get; init; } = string.Empty;

    /// <summary>参考音色包含的语音 token 数，用于校验下载文件是否完整。</summary>
    [JsonPropertyName("tokenCount")]
    public int TokenCount { get; init; }

    /// <summary>参考音色的 mel 帧数。</summary>
    [JsonPropertyName("featFrames")]
    public int FeatFrames { get; init; }

    /// <summary>元素的中文名，用于列表展示。</summary>
    public string ElementName => Element switch
    {
        "anemo" => "风",
        "geo" => "岩",
        "electro" => "雷",
        "dendro" => "草",
        "hydro" => "水",
        "pyro" => "火",
        "cryo" => "冰",
        _ => "?"
    };
}

/// <summary>
/// 内置音色表：加载 <c>voice-catalog.json</c>，并提供按名字、别名、id 的解析。
/// </summary>
public static class VoiceCatalog
{
    private static readonly Lazy<IReadOnlyList<VoiceRole>> LazyRoles = new(Load);

    /// <summary>全部角色音色，按元素分组后的固定顺序。</summary>
    public static IReadOnlyList<VoiceRole> Roles => LazyRoles.Value;

    /// <summary>
    /// 音色表缺失时的兜底角色：保证语音功能不会因为资源没复制而直接崩。
    /// </summary>
    private static readonly VoiceRole Fallback = new()
    {
        Id = "dendro_077",
        Name = "绮良良",
        Element = "dendro",
        Badge = "绮",
        EdgeVoice = "zh-CN-shaanxi-XiaoniNeural"
    };

    /// <summary>默认音色：绮良良，和玩具的初始选择保持一致。</summary>
    public static VoiceRole Default => Find("绮良良") ?? (Roles.Count > 0 ? Roles[0] : Fallback);

    /// <summary>
    /// 按用户输入找角色：精确名 → 别名 → id → 包含匹配。
    /// </summary>
    /// <param name="query">用户输入，允许带「用…的声音」这类前后缀。</param>
    /// <returns>找不到时为 null。</returns>
    public static VoiceRole? Find(string? query)
    {
        var key = Normalize(query);
        if (key.Length == 0)
        {
            return null;
        }

        var roles = Roles;
        var exact = roles.FirstOrDefault(r => r.Name == key);
        if (exact is not null)
        {
            return exact;
        }

        var alias = roles.FirstOrDefault(r => r.Aliases.Any(a => a == key));
        if (alias is not null)
        {
            return alias;
        }

        var byId = roles.FirstOrDefault(r => string.Equals(r.Id, key, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
        {
            return byId;
        }

        // 「雷电将军的声音」这类写法：去掉尾巴再试一次
        var trimmed = key.TrimEnd('的', '声', '音', '吧', '呀');
        if (trimmed != key && trimmed.Length > 0)
        {
            return Find(trimmed);
        }

        var contains = roles
            .Where(r => r.Name.Contains(key, StringComparison.Ordinal) || key.Contains(r.Name, StringComparison.Ordinal))
            .OrderByDescending(r => r.Name.Length)
            .FirstOrDefault();
        return contains;
    }

    /// <summary>
    /// 从「语音 绮良良 你好」这类指令里拆出角色名与正文。
    /// <para>
    /// 角色名可能带空格（「神里 绫华」），所以按音色表里最长的匹配优先，而不是简单按空格切。
    /// </para>
    /// </summary>
    /// <param name="rest">去掉指令前缀后的剩余文本。</param>
    /// <param name="role">解析出的角色。</param>
    /// <param name="text">剩余正文。</param>
    /// <returns>是否解析出角色。</returns>
    public static bool TrySplitRole(string rest, out VoiceRole? role, out string text)
    {
        role = null;
        text = string.Empty;
        var trimmed = (rest ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        // 只有不含空格时才整串当角色名，否则「雷电将军 今天辛苦了」会被当成一个名字
        if (!trimmed.Contains(' ', StringComparison.Ordinal))
        {
            var whole = Find(trimmed);
            if (whole is not null)
            {
                role = whole;
                return true;
            }
        }

        // 再按空格从长到短尝试前缀
        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var take = Math.Min(3, parts.Length); take >= 1; take--)
        {
            var candidate = string.Join(' ', parts.Take(take));
            var found = Find(candidate);
            if (found is null)
            {
                continue;
            }

            role = found;
            text = string.Join(' ', parts.Skip(take)).Trim();
            return true;
        }

        // 最后试「绮良良：你好」这种冒号分隔
        var colon = trimmed.IndexOfAny(['：', ':', '，', ',']);
        if (colon > 0)
        {
            var head = trimmed[..colon];
            var found = Find(head);
            if (found is not null)
            {
                role = found;
                text = trimmed[(colon + 1)..].Trim();
                return true;
            }
        }

        text = trimmed;
        return false;
    }

    /// <summary>
    /// 生成给聊天窗口看的音色列表，按元素分组，最多 <paramref name="limit"/> 个。
    /// </summary>
    public static string Describe(int limit = 40)
    {
        var groups = Roles
            .GroupBy(r => r.ElementName)
            .Select(g => $"{g.Key}：{string.Join("、", g.Select(r => r.Name))}");
        var text = string.Join("\n", groups);
        if (Roles.Count > limit)
        {
            text += $"\n\n共 {Roles.Count} 个音色。发送「语音 角色名 要说的话」即可合成。";
        }

        return text;
    }

    private static string Normalize(string? value)
    {
        return (value ?? string.Empty)
            .Replace(" ", string.Empty, StringComparison.Ordinal)
            .Replace("　", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    private static IReadOnlyList<VoiceRole> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Service", "Voice", "voice-catalog.json");
        if (!File.Exists(path))
        {
            // 发布目录结构被改动时退回源码树位置，至少不至于整块功能不可用
            path = Path.Combine(AppContext.BaseDirectory, "voice-catalog.json");
        }

        if (!File.Exists(path))
        {
            return Array.Empty<VoiceRole>();
        }

        try
        {
            var json = File.ReadAllText(path);
            var catalog = JsonSerializer.Deserialize<VoiceCatalogFile>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            return catalog is null ? Array.Empty<VoiceRole>() : catalog.Roles;
        }
        catch (Exception)
        {
            return Array.Empty<VoiceRole>();
        }
    }

    private sealed class VoiceCatalogFile
    {
        [JsonPropertyName("roles")]
        public List<VoiceRole> Roles { get; init; } = [];
    }
}
