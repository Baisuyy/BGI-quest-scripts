using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterGenshinImpact.GameTask.StoryContainer;

public sealed class StoryStep
{
    public string Type { get; set; } = "move";
    public string? Comment { get; set; }
    public bool Optional { get; set; }
    public double? X { get; set; }
    public double? Y { get; set; }
    public double? Radius { get; set; }
    public string? Mode { get; set; }
    public double? TimeoutSec { get; set; }
    public double? WaitSec { get; set; }
    public double? LeadSec { get; set; }
    public string? TaskText { get; set; }
    public string? Option { get; set; }
    public List<string>? Options { get; set; }
    public string? Text { get; set; }
    public bool HasDialog { get; set; }
    public List<string>? DialogTexts { get; set; }
    public string? MoveMode { get; set; }
    /// <summary>主仓库剧情脚本路线段：相对 Assets/StoryContainer/story 的路线 JSON 路径。</summary>
    public string? File { get; set; }
    /// <summary>路线所在地图名（Teyvat / TempleOfSpace 等）。</summary>
    public string? Map { get; set; }
    /// <summary>路线段是否按脚本配置跳过（skipSegs 或只有单点提示）。</summary>
    public bool Skip { get; set; }
    public string? SkipReason { get; set; }
    public string? Class { get; set; }
    public string? Hold { get; set; }
    public bool IsHoldNode { get; set; }

    public static StoryStep Parse(JsonElement e)
    {
        var s = new StoryStep();
        if (e.ValueKind != JsonValueKind.Object) return s;
        if (TryProp(e, "type", out var v) && v.ValueKind == JsonValueKind.String)
            s.Type = v.GetString() ?? "move";
        if (TryProp(e, "comment", out v) && v.ValueKind == JsonValueKind.String) s.Comment = v.GetString();
        if (TryProp(e, "class", out v) && v.ValueKind == JsonValueKind.String) s.Class = v.GetString();
        if (TryProp(e, "hold", out v))
        {
            s.IsHoldNode = v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.Number => v.GetDouble() != 0,
                JsonValueKind.String => v.GetString() is "1" or "true" or "True",
                _ => false
            };
        }
        if (TryProp(e, "optional", out v)) s.Optional = AsBool(v);
        if (TryProp(e, "x", out v) && AsDouble(v, out var d)) s.X = d;
        if (TryProp(e, "y", out v) && AsDouble(v, out d)) s.Y = d;
        if (TryProp(e, "radius", out v) && AsDouble(v, out d)) s.Radius = d;
        if (TryProp(e, "timeout_sec", out v) && AsDouble(v, out d)) s.TimeoutSec = d;
        if (TryProp(e, "wait_sec", out v) && AsDouble(v, out d)) s.WaitSec = d;
        if (TryProp(e, "lead_sec", out v) && AsDouble(v, out d)) s.LeadSec = d;
        if (TryProp(e, "mode", out v) && v.ValueKind == JsonValueKind.String) s.Mode = v.GetString();
        if (TryProp(e, "task_text", out v) && v.ValueKind == JsonValueKind.String) s.TaskText = v.GetString();
        if (TryProp(e, "option", out v) && v.ValueKind == JsonValueKind.String) s.Option = v.GetString();
        if (TryProp(e, "text", out v) && v.ValueKind == JsonValueKind.String) s.Text = v.GetString();
        if (TryProp(e, "move_mode", out v) && v.ValueKind == JsonValueKind.String) s.MoveMode = v.GetString();
        if (TryProp(e, "file", out v) && v.ValueKind == JsonValueKind.String) s.File = v.GetString();
        if (TryProp(e, "map", out v) && v.ValueKind == JsonValueKind.String) s.Map = v.GetString();
        if (TryProp(e, "skip", out v)) s.Skip = AsBool(v);
        if (TryProp(e, "skip_reason", out v) && v.ValueKind == JsonValueKind.String) s.SkipReason = v.GetString();
        if (TryProp(e, "options", out v) && v.ValueKind == JsonValueKind.Array)
        {
            s.Options = [];
            foreach (var item in v.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String) s.Options.Add(item.GetString() ?? "");
        }
        if (TryProp(e, "dialog", out v) && v.ValueKind == JsonValueKind.Array)
        {
            s.HasDialog = true;
            s.DialogTexts = [];
            int count = 0;
            foreach (var item in v.EnumerateArray())
            {
                if (count++ >= 8) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (TryProp(item, "text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    var text = t.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) s.DialogTexts.Add(text!);
                }
                else if (TryProp(item, "Text", out t) && t.ValueKind == JsonValueKind.String)
                {
                    var text = t.GetString();
                    if (!string.IsNullOrWhiteSpace(text)) s.DialogTexts.Add(text!);
                }
            }
        }
        return s;
    }

    public static bool TryProp(JsonElement e, string name, out JsonElement value)
    {
        if (e.TryGetProperty(name, out value)) return true;
        foreach (var p in e.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    public static bool AsBool(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.Number => v.GetDouble() != 0,
        JsonValueKind.String => v.GetString() is "1" or "true" or "True" or "yes",
        _ => false
    };

    public static bool AsDouble(JsonElement v, out double d)
    {
        if (v.ValueKind == JsonValueKind.Number) { d = v.GetDouble(); return true; }
        if (v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out d)) return true;
        d = 0;
        return false;
    }
}

public sealed class StoryDocument
{
    public string? Id { get; set; }
    public string? Name { get; set; }
    public string? Desc { get; set; }
    public List<StoryStep> Steps { get; set; } = [];

    public static StoryDocument Parse(string json, string? fallbackId = null)
    {
        var doc = new StoryDocument { Id = fallbackId };
        using var jd = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        var root = jd.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return doc;

        if (StoryStep.TryProp(root, "name", out var v) && v.ValueKind == JsonValueKind.String) doc.Name = v.GetString();
        if (StoryStep.TryProp(root, "desc", out v) && v.ValueKind == JsonValueKind.String) doc.Desc = v.GetString();
        if (StoryStep.TryProp(root, "id", out v) && v.ValueKind == JsonValueKind.String) doc.Id ??= v.GetString();
        if (StoryStep.TryProp(root, "info", out v) && v.ValueKind == JsonValueKind.Object)
        {
            if (StoryStep.TryProp(v, "name", out var n) && n.ValueKind == JsonValueKind.String && doc.Name is null)
                doc.Name = n.GetString();
            if (StoryStep.TryProp(v, "desc", out n) && n.ValueKind == JsonValueKind.String && doc.Desc is null)
                doc.Desc = n.GetString();
        }
        if (StoryStep.TryProp(root, "steps", out v) && v.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in v.EnumerateArray()) doc.Steps.Add(StoryStep.Parse(e));
        }
        else if (StoryStep.TryProp(root, "positions", out v) && v.ValueKind == JsonValueKind.Array)
        {
            // 兼容纯坐标剧本
            foreach (var e in v.EnumerateArray())
            {
                var s = StoryStep.Parse(e);
                s.Type = "move";
                doc.Steps.Add(s);
            }
        }
        return doc;
    }

    public static StoryDocument? Load(string relative)
    {
        var text = StoryContainerPaths.ReadText(relative);
        if (text is null) return null;
        try { return Parse(text); }
        catch { return null; }
    }
}

public sealed class StoryIndexEntry
{
    public string Id { get; set; } = "";
    public string File { get; set; } = "";
    public string Name { get; set; } = "";
    public string Desc { get; set; } = "";
    public int NodeCount { get; set; }
}

public static class StoryContainerCatalog
{
    public static Dictionary<string, StoryIndexEntry> ReadIndex()
    {
        var map = new Dictionary<string, StoryIndexEntry>(StringComparer.OrdinalIgnoreCase);
        var text = StoryContainerPaths.ReadText("story/index.json");
        if (text is not null)
        {
            try
            {
                using var jd = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                if (StoryStep.TryProp(jd.RootElement, "stories", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var e in arr.EnumerateArray())
                    {
                        if (e.ValueKind != JsonValueKind.Object) continue;
                        var id = GetString(e, "id");
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        var entry = new StoryIndexEntry
                        {
                            Id = id!,
                            File = GetString(e, "file") ?? (id + ".json"),
                            Name = GetString(e, "name") ?? id!,
                            Desc = GetString(e, "desc") ?? GetString(e, "description") ?? ""
                        };
                        map[id!] = entry;
                    }
                }
            }
            catch { }
        }
        return map;
    }

    /// <summary>扫描内置和用户 story 目录，补上 index.json 里没有的剧本。</summary>
    public static List<StoryIndexEntry> ListClassicStories()
    {
        var map = ReadIndex();
        foreach (var root in new[] { StoryContainerPaths.AssetRoot, StoryContainerPaths.UserRoot })
        {
            var dir = Path.Combine(root, "story");
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (string.Equals(name, "index.json", StringComparison.OrdinalIgnoreCase)) continue;
                var id = Path.GetFileNameWithoutExtension(name);
                if (map.ContainsKey(id)) continue;
                map[id] = new StoryIndexEntry { Id = id, File = name, Name = id };
            }
        }
        foreach (var entry in map.Values)
        {
            var doc = StoryDocument.Load("story/" + entry.File);
            if (doc is null) continue;
            entry.NodeCount = doc.Steps.Count;
            if (!string.IsNullOrWhiteSpace(doc.Name)) entry.Name = doc.Name!;
            if (!string.IsNullOrWhiteSpace(doc.Desc)) entry.Desc = doc.Desc!;
        }
        return map.Values.OrderBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static List<ActCatalogEntry> ListActs()
    {
        var list = new List<ActCatalogEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { StoryContainerPaths.AssetRoot, StoryContainerPaths.UserRoot })
        {
            var dir = Path.Combine(root, "story", "amber");
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.json", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith("_", StringComparison.Ordinal)) continue;
                var id = Path.GetFileNameWithoutExtension(name);
                if (!seen.Add(id)) continue;
                var act = ActFile.Load("story/amber/" + name, id);
                if (act is null) continue;
                list.Add(new ActCatalogEntry
                {
                    Id = id,
                    Quest = act.Quest ?? "",
                    QuestId = act.QuestId ?? 0,
                    Act = act.Act ?? 0,
                    Name = act.Name ?? id,
                    NodeCount = act.Steps.Count,
                    Holds = act.Steps.Count(s => s.IsHoldNode || s.Class is "fight" or "puzzle")
                });
            }
        }
        return list.OrderBy(a => a.QuestId).ThenBy(a => a.Act).ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string? GetString(JsonElement e, string name)
        => StoryStep.TryProp(e, name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

public sealed class ActCatalogEntry
{
    public string Id { get; set; } = "";
    public string Quest { get; set; } = "";
    public int QuestId { get; set; }
    public int Act { get; set; }
    public string Name { get; set; } = "";
    public int NodeCount { get; set; }
    public int Holds { get; set; }
    public string Display => $"{Id} · {Name}";
    public string Summary => $"{Quest} 第 {Act} 幕 · {NodeCount} 节点" + (Holds > 0 ? $"（{Holds} 个战斗/解密挂起）" : "");
}

public sealed class ActFile
{
    public string? Id { get; set; }
    public string? Quest { get; set; }
    public int? QuestId { get; set; }
    public int? Act { get; set; }
    public string? Name { get; set; }
    public List<StoryStep> Steps { get; set; } = [];

    public static ActFile? Load(string relative, string? fallbackId = null)
    {
        var text = StoryContainerPaths.ReadText(relative);
        if (text is null) return null;
        try
        {
            var act = new ActFile { Id = fallbackId };
            using var jd = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            var root = jd.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return act;
            if (StoryStep.TryProp(root, "id", out var v) && v.ValueKind == JsonValueKind.String) act.Id = v.GetString();
            if (StoryStep.TryProp(root, "quest", out v) && v.ValueKind == JsonValueKind.String) act.Quest = v.GetString();
            if (StoryStep.TryProp(root, "name", out v) && v.ValueKind == JsonValueKind.String) act.Name = v.GetString();
            if (StoryStep.TryProp(root, "quest_id", out v) && v.ValueKind == JsonValueKind.Number) act.QuestId = v.GetInt32();
            if (StoryStep.TryProp(root, "act", out v) && v.ValueKind == JsonValueKind.Number) act.Act = v.GetInt32();
            if (StoryStep.TryProp(root, "steps", out v) && v.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in v.EnumerateArray()) act.Steps.Add(StoryStep.Parse(e));
            }
            return act;
        }
        catch { return null; }
    }
}

public sealed class AmberProgress
{
    [JsonPropertyName("done")] public List<string> Done { get; set; } = [];
    [JsonPropertyName("current")] public string? Current { get; set; }
    [JsonPropertyName("node")] public int Node { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "running";
    [JsonPropertyName("resume_after_hold")] public string? ResumeAfterHold { get; set; }
    [JsonPropertyName("last_error")] public string? LastError { get; set; }
    [JsonPropertyName("updated")] public long Updated { get; set; }

    public static AmberProgress Load()
    {
        try
        {
            if (File.Exists(StoryContainerPaths.ProgressFile))
            {
                var p = JsonSerializer.Deserialize<AmberProgress>(File.ReadAllText(StoryContainerPaths.ProgressFile));
                if (p is not null) return p;
            }
        }
        catch { }
        return new AmberProgress();
    }

    public void Save()
    {
        try
        {
            StoryContainerPaths.EnsureUserDir();
            Updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            File.WriteAllText(StoryContainerPaths.ProgressFile,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static void Reset()
    {
        var p = new AmberProgress();
        p.Save();
    }
}

/// <summary>节点模式（章 → 脚本 → 步骤）的挂起/恢复状态。</summary>
public sealed class StoryNodeProgress
{
    [JsonPropertyName("story")] public string? Story { get; set; }
    [JsonPropertyName("next_step")] public int NextStep { get; set; }
    [JsonPropertyName("end_step")] public int EndStep { get; set; } = -1;
    [JsonPropertyName("status")] public string Status { get; set; } = "idle";
    [JsonPropertyName("label")] public string? Label { get; set; }
    [JsonPropertyName("reason")] public string? Reason { get; set; }
    [JsonPropertyName("updated")] public long Updated { get; set; }

    public static StoryNodeProgress Load()
    {
        try
        {
            if (File.Exists(StoryContainerPaths.NodeProgressFile))
            {
                var p = JsonSerializer.Deserialize<StoryNodeProgress>(
                    File.ReadAllText(StoryContainerPaths.NodeProgressFile));
                if (p is not null) return p;
            }
        }
        catch { }
        return new StoryNodeProgress();
    }

    public void Save()
    {
        try
        {
            StoryContainerPaths.EnsureUserDir();
            Updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            File.WriteAllText(StoryContainerPaths.NodeProgressFile,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    public static void Clear()
    {
        try
        {
            if (File.Exists(StoryContainerPaths.NodeProgressFile))
                File.Delete(StoryContainerPaths.NodeProgressFile);
        }
        catch { }
    }
}

/// <summary>剧情步骤类型工具：引擎与窗口共用同一套「手动节点」判定。</summary>
public static class StoryStepClassifier
{
    public static string ClassOf(StoryStep s)
        => !string.IsNullOrEmpty(s.Class) ? s.Class!
            : (!string.IsNullOrEmpty(s.Type) ? s.Type! : "note");

    public static string CommentOf(StoryStep s)
        => !string.IsNullOrWhiteSpace(s.Comment) ? s.Comment!
            : (!string.IsNullOrWhiteSpace(s.Text) ? s.Text! : ClassOf(s));

    /// <summary>必须由玩家手动完成的节点：战斗、解谜、收集、未知类型或显式 hold。</summary>
    public static bool IsAlwaysManual(StoryStep s)
    {
        if (s.IsHoldNode) return true;
        var cls = ClassOf(s);
        return cls is "fight" or "puzzle" or "collect"
               || cls is not ("move" or "talk" or "wait" or "route" or "note" or "teleport");
    }

    public static string TypeLabel(StoryStep s)
    {
        var cls = ClassOf(s);
        if (cls == "route" && s.Skip) return "跳过路线";
        return cls switch
        {
            "route" => "路线段",
            "move" => double.IsFinite(s.X ?? double.NaN) && double.IsFinite(s.Y ?? double.NaN)
                ? "移动到点" : "跟随黄标",
            "talk" => "对话",
            "wait" => "等待",
            "fight" => "战斗·手动",
            "puzzle" => "解谜·手动",
            "collect" => "收集·手动",
            "note" => "提示",
            "teleport" => "传送",
            _ => cls + "·手动"
        };
    }
}

public sealed class StuckPoint
{
    [JsonPropertyName("x")] public double X { get; set; }
    [JsonPropertyName("y")] public double Y { get; set; }
    [JsonPropertyName("r")] public double R { get; set; } = 10;
    [JsonPropertyName("count")] public int Count { get; set; } = 1;
    [JsonPropertyName("updated")] public long Updated { get; set; }
}

public sealed class StuckPointFile
{
    [JsonPropertyName("points")] public List<StuckPoint> Points { get; set; } = [];
}
