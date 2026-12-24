using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Script.Dependence;
using BetterGenshinImpact.Core.Special;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Core.Pathing;

/// <summary>录制时采样到的一个点。坐标是游戏大地图坐标（与路径文件一致），<see cref="Motion"/> 来自画面上的按键图标。</summary>
public sealed record RecordedPoint(double X, double Y, string Motion, int ElapsedMs);

/// <summary>录制时识别到的一个任务追踪节点：左上角任务面板的标题与当前步骤。</summary>
public sealed record RecordedQuest(int AtMs, string Title, string Step);

/// <summary>录制结果。<see cref="Trimmed"/> 是被当作折返圈裁掉的采样点数。</summary>
public sealed record PathRecordResult(string FilePath, int Sampled, int Kept, double TotalMeters,
    string MotionSummary, int Trimmed = 0, string Kind = "", string QuestNode = "", string UploadNote = "");

/// <summary>
/// 路径录制：按固定间隔读小地图坐标，停下来后简化成 BetterGI 能直接跑的路径文件。
/// <para>
/// 只记平面坐标——小地图与大地图配准是二维的，拿不到高度。能读到的是「滑翔 / 攀爬 / 地面」这类状态，
/// 会在 meta 里按段统计，用于后续人工判断哪些段是风之翼。
/// </para>
/// <para>
/// 录制过程中低频 OCR 左上角任务追踪面板，把当前任务节点写进 special_meta.quest：
/// 有任务追踪就是「任务」，没有就是「采集/素材人物」，方便事后辨认这份录制是干什么的。
/// 保存后自动上传到 loghub 录制接口（失败不影响本地文件）。
/// </para>
/// </summary>
public sealed class PathRecorder
{
    private static readonly ILogger Logger = App.GetLogger<PathRecorder>();

    /// <summary>任务面板 OCR 间隔。太频繁会拖慢采样，2.5 秒足够覆盖任务步骤切换。</summary>
    private const int QuestProbeIntervalMs = 2500;

    private readonly object _gate = new();
    private readonly object _questGate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private List<RecordedPoint> _points = [];
    private string _mapName = "Teyvat";
    private string _matchMethod = "TemplateMatch";
    private QuestHost? _questHost;

    private readonly List<RecordedQuest> _questNodes = [];
    private string _lastQuestTitle = "";
    private string _lastQuestStep = "";
    private string _pendingQuestTitle = "";
    private string _pendingQuestStep = "";
    private int _pendingQuestHits;
    private bool _hasQuest;

    public bool IsRecording { get; private set; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _points.Count;
            }
        }
    }

    /// <summary>开始录制。截图器没启动时返回 false。</summary>
    public bool Start(GameRuntime? runtime, string mapName = "Teyvat", string? matchMethod = null, int intervalMs = 200)
    {
        if (runtime == null)
        {
            return false;
        }

        if (IsRecording)
        {
            return true;
        }

        _mapName = string.IsNullOrWhiteSpace(mapName) ? "Teyvat" : mapName;
        _matchMethod = matchMethod ?? ConfigService.Config!.PathingConditionConfig.MapMatchingMethod;
        _points = [];
        ResetQuestState();
        try
        {
            _questHost = new QuestHost(new OcrHost(runtime));
        }
        catch (Exception e)
        {
            _questHost = null;
            Logger.LogDebug(e, "[录制] 任务追踪 OCR 初始化失败，本次录制不做任务节点识别");
        }

        _cts = new CancellationTokenSource();
        IsRecording = true;
        _loop = Task.Run(() => SampleLoopAsync(runtime, Math.Clamp(intervalMs, 100, 1000), _cts.Token));
        Logger.LogInformation("[录制] 开始 · 地图 {Map} · 采样 {Ms}ms · 任务节点识别 {Quest}",
            _mapName, intervalMs, _questHost != null ? "开" : "关");
        return true;
    }

    private void ResetQuestState()
    {
        lock (_questGate)
        {
            _questNodes.Clear();
            _lastQuestTitle = "";
            _lastQuestStep = "";
            _pendingQuestTitle = "";
            _pendingQuestStep = "";
            _pendingQuestHits = 0;
            _hasQuest = false;
        }
    }

    /// <summary>停止并保存，返回文件路径。没有采到点时返回 null。</summary>
    public async Task<PathRecordResult?> StopAsync(string? name = null)
    {
        if (!IsRecording)
        {
            return null;
        }

        _cts?.Cancel();
        if (_loop != null)
        {
            try
            {
                await _loop;
            }
            catch (Exception)
            {
                // 采样线程的异常在循环里已经记过，这里只等它退出
            }
        }

        IsRecording = false;
        _cts?.Dispose();
        _cts = null;
        _loop = null;
        _questHost = null;

        List<RecordedPoint> raw;
        lock (_gate)
        {
            raw = _points.ToList();
        }

        if (raw.Count < 2)
        {
            Logger.LogWarning("[录制] 停止 · 有效点不足（{Count} 个），未保存", raw.Count);
            return null;
        }

        List<RecordedQuest> questNodes;
        string questTitle, questStep;
        bool hasQuest;
        lock (_questGate)
        {
            questNodes = _questNodes.ToList();
            questTitle = _lastQuestTitle;
            questStep = _lastQuestStep;
            hasQuest = _hasQuest;
        }

        var kind = hasQuest ? "任务" : "采集/素材人物";
        var questNode = !hasQuest ? "" : string.IsNullOrEmpty(questStep) ? questTitle : $"{questTitle} · {questStep}";
        var durationMs = raw[^1].ElapsedMs;

        var trimmed = TrimLoops(raw);
        var kept = Simplify(trimmed, 1.2);
        var total = TotalMeters(kept);
        var path = Save(kept, raw.Count, total, name, raw.Count - trimmed.Count,
            durationMs, hasQuest, questTitle, questStep, kind, questNode, questNodes);
        var motions = SummarizeMotions(kept);
        Logger.LogInformation(
            "[录制] 停止 · 采样 {Sampled} → 去折返 {Trimmed} 点 → 保留 {Kept} 点 · {Total:F0}m · {Kind} {Node} · {File}",
            raw.Count, raw.Count - trimmed.Count, kept.Count, total, kind, questNode, path);

        var uploadNote = await UploadAsync(path).ConfigureAwait(false);
        return new PathRecordResult(path, raw.Count, kept.Count, total, motions,
            raw.Count - trimmed.Count, kind, questNode, uploadNote);
    }

    private static async Task<string> UploadAsync(string path)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            var result = await LogUploader.UploadRecordAsync(path, cts.Token).ConfigureAwait(false);
            if (result.Ok)
            {
                var note = result.Id != null ? $"已上传录制 {result.Id}" : "已上传录制";
                Logger.LogInformation("[录制] {Note}", note);
                return note;
            }

            Logger.LogWarning("[录制] 上传失败：{Message}", result.Message);
            return $"上传失败：{result.Message}";
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "[录制] 上传异常");
            return "上传失败：" + e.Message;
        }
    }

    private async Task SampleLoopAsync(GameRuntime runtime, int intervalMs, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var lastQuestProbe = int.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var screen = runtime.CaptureToRectArea();
                var imagePosition = Navigation.GetPosition(screen, _mapName, _matchMethod);
                if (imagePosition.X == 0 && imagePosition.Y == 0)
                {
                    // 地图匹配失败：多半是被 UI 挡住或站在未解锁的黑雾地块上，不记脏点
                    await Task.Delay(intervalMs, ct);
                    continue;
                }

                // 小地图匹配返回的是 1024 级图像坐标，路径文件要的是游戏大地图坐标
                // （PathExecutor / 旧录制器都用这个），不转换存下来的点会整体偏到地图外
                var converted = MapManager.GetMap(_mapName, _matchMethod)
                    .ConvertImageCoordinatesToGenshinMapCoordinates(imagePosition);
                if (converted is not { } position)
                {
                    await Task.Delay(intervalMs, ct);
                    continue;
                }

                var motion = ReadMotion(screen);
                var elapsed = (int)watch.ElapsedMilliseconds;
                lock (_gate)
                {
                    var shouldAdd = true;
                    if (_points.Count > 0)
                    {
                        var last = _points[^1];
                        var step = Math.Sqrt(Math.Pow(position.X - last.X, 2) + Math.Pow(position.Y - last.Y, 2));
                        // 站着不动：不记点，避免一条路径里几百个重复坐标
                        shouldAdd = step >= 0.6;
                    }

                    if (shouldAdd)
                    {
                        _points.Add(new RecordedPoint(position.X, position.Y, motion, elapsed));
                    }
                }

                if (_questHost != null && elapsed - lastQuestProbe >= QuestProbeIntervalMs)
                {
                    lastQuestProbe = elapsed;
                    await ProbeQuestAsync(elapsed, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "[录制] 采样失败，跳过这一帧");
            }

            await Task.Delay(intervalMs, ct);
        }
    }

    /// <summary>
    /// 读一次左上角任务追踪面板。OCR 抖动用「连续两次一致才切节点」压掉，
    /// 第一次识别到任务时立即记下，免得开始录制那几秒的节点丢失。
    /// </summary>
    private async Task ProbeQuestAsync(int atMs, CancellationToken ct)
    {
        if (_questHost == null)
        {
            return;
        }

        try
        {
            var tracker = await Task.Run(() => _questHost.Tracker(), ct).ConfigureAwait(false);
            var title = CleanOcr(tracker.Title);
            var step = CleanOcr(tracker.Step);
            if (title.Length < 2)
            {
                // 左上角没有任务追踪面板（或没认出来）：保持已记录的节点不动
                lock (_questGate)
                {
                    _pendingQuestHits = 0;
                    _pendingQuestTitle = "";
                    _pendingQuestStep = "";
                }

                return;
            }

            lock (_questGate)
            {
                if (title == _lastQuestTitle && step == _lastQuestStep)
                {
                    _pendingQuestHits = 0;
                    return;
                }

                if (title == _pendingQuestTitle && step == _pendingQuestStep)
                {
                    _pendingQuestHits++;
                }
                else
                {
                    _pendingQuestTitle = title;
                    _pendingQuestStep = step;
                    _pendingQuestHits = 1;
                }

                var firstTime = string.IsNullOrEmpty(_lastQuestTitle);
                if (!firstTime && _pendingQuestHits < 2)
                {
                    return;
                }

                _lastQuestTitle = title;
                _lastQuestStep = step;
                _hasQuest = true;
                _questNodes.Add(new RecordedQuest(atMs, title, step));
                _pendingQuestHits = 0;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "[录制] 任务追踪识别失败，跳过本次");
        }
    }

    private static string CleanOcr(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }

        var cleaned = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return cleaned.Length > 80 ? cleaned[..80] : cleaned;
    }

    private static string ReadMotion(BetterGenshinImpact.GameTask.Model.Area.ImageRegion screen)
    {
        try
        {
            return Bv.GetMotionStatus(screen) switch
            {
                MotionStatus.Fly => "fly",
                MotionStatus.Climb => "climb",
                _ => "walk",
            };
        }
        catch (Exception)
        {
            return "walk";
        }
    }

    /// <summary>
    /// 回环裁剪：走错路又走回原地，轨迹里会留下一个「A→…→A」的圈。
    /// <para>
    /// 判据是「同一位置在走出一段距离后又经过」：半径 3 米内重现、且中间绕行超过 15 米，就把中间那段整段丢掉。
    /// 只丢中间、保留回到原位的那一点，避免把两段路接出硬折角。
    /// </para>
    /// </summary>
    private static List<RecordedPoint> TrimLoops(List<RecordedPoint> points, double radius = 3.0, double minDetour = 15.0)
    {
        if (points.Count < 8)
        {
            return points;
        }

        var keep = Enumerable.Repeat(true, points.Count).ToArray();
        var i = 0;
        while (i < points.Count)
        {
            if (!keep[i])
            {
                i++;
                continue;
            }

            var walked = 0d;
            var closed = -1;
            for (var j = i + 4; j < points.Count; j++)
            {
                if (!keep[j])
                {
                    continue;
                }

                walked += Distance(points[j], points[j - 1]);
                if (Distance(points[i], points[j]) <= radius && walked >= minDetour)
                {
                    closed = j;
                    break;
                }

                // 绕出去太远还没回到原位，就不是「原地打转」，别把整条路当成环
                if (walked > minDetour * 6)
                {
                    break;
                }
            }

            if (closed > 0)
            {
                for (var k = i + 1; k < closed; k++)
                {
                    keep[k] = false;
                }

                i = closed;
                continue;
            }

            i++;
        }

        var result = points.Where((_, index) => keep[index]).ToList();
        return result.Count >= 2 ? result : points;
    }

    private static double Distance(RecordedPoint a, RecordedPoint b)
        => Math.Sqrt(Math.Pow(b.X - a.X, 2) + Math.Pow(b.Y - a.Y, 2));

    /// <summary>Douglas-Peucker：把近似直线的采样点压掉，阈值按米算。</summary>
    private static List<RecordedPoint> Simplify(List<RecordedPoint> points, double tolerance)
    {
        if (points.Count < 3)
        {
            return points;
        }

        var keep = new bool[points.Count];
        keep[0] = true;
        keep[^1] = true;
        SimplifySegment(points, 0, points.Count - 1, tolerance, keep);
        return points.Where((_, i) => keep[i]).ToList();
    }

    private static void SimplifySegment(List<RecordedPoint> points, int first, int last, double tolerance, bool[] keep)
    {
        if (last <= first + 1)
        {
            return;
        }

        var maxDistance = 0d;
        var index = -1;
        for (var i = first + 1; i < last; i++)
        {
            var distance = PointToSegment(points[i], points[first], points[last]);
            if (distance > maxDistance)
            {
                maxDistance = distance;
                index = i;
            }
        }

        if (maxDistance <= tolerance || index < 0)
        {
            return;
        }

        keep[index] = true;
        SimplifySegment(points, first, index, tolerance, keep);
        SimplifySegment(points, index, last, tolerance, keep);
    }

    private static double PointToSegment(RecordedPoint p, RecordedPoint a, RecordedPoint b)
    {
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var lengthSquared = dx * dx + dy * dy;
        if (lengthSquared < 1e-9)
        {
            return Math.Sqrt(Math.Pow(p.X - a.X, 2) + Math.Pow(p.Y - a.Y, 2));
        }

        var t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lengthSquared, 0, 1);
        var px = a.X + t * dx;
        var py = a.Y + t * dy;
        return Math.Sqrt(Math.Pow(p.X - px, 2) + Math.Pow(p.Y - py, 2));
    }

    private static double TotalMeters(List<RecordedPoint> points)
    {
        var total = 0d;
        for (var i = 1; i < points.Count; i++)
        {
            total += Math.Sqrt(Math.Pow(points[i].X - points[i - 1].X, 2) + Math.Pow(points[i].Y - points[i - 1].Y, 2));
        }

        return total;
    }

    private static string SummarizeMotions(List<RecordedPoint> points)
    {
        if (points.Count == 0)
        {
            return "无";
        }

        var groups = points.GroupBy(p => p.Motion).OrderByDescending(g => g.Count()).ToList();
        return string.Join(" / ", groups.Select(g => $"{g.Key} {g.Count()}"));
    }

    private string Save(List<RecordedPoint> points, int sampled, double total, string? name, int trimmed = 0,
        int durationMs = 0, bool hasQuest = false, string questTitle = "", string questStep = "",
        string kind = "", string questNode = "", List<RecordedQuest>? questNodes = null)
    {
        var dir = Global.Absolute(Path.Combine("User", "PathRecord"));
        Directory.CreateDirectory(dir);
        var title = string.IsNullOrWhiteSpace(name) ? $"录制-{DateTime.Now:MMdd-HHmmss}" : name.Trim();
        var file = Path.Combine(dir, $"{title}.json");

        var positions = new JsonArray();
        for (var i = 0; i < points.Count; i++)
        {
            positions.Add(new JsonObject
            {
                ["id"] = i + 1,
                ["x"] = Math.Round(points[i].X, 1),
                ["y"] = Math.Round(points[i].Y, 1),
                ["type"] = "path",
                ["move_mode"] = points[i].Motion,
                ["action"] = "",
                ["action_params"] = "",
            });
        }

        var motionCounts = new JsonObject();
        foreach (var group in points.GroupBy(p => p.Motion))
        {
            motionCounts[group.Key] = group.Count();
        }

        var label = hasQuest && !string.IsNullOrEmpty(questNode)
            ? $"任务：{questNode}"
            : (string.IsNullOrEmpty(kind) ? "采集/素材人物" : kind);
        var tags = new JsonArray();
        if (!string.IsNullOrEmpty(kind))
        {
            tags.Add(kind);
        }

        if (hasQuest && !string.IsNullOrEmpty(questNode))
        {
            tags.Add(questNode);
        }

        var questNodeArray = new JsonArray();
        foreach (var node in questNodes ?? [])
        {
            questNodeArray.Add(new JsonObject
            {
                ["at_ms"] = node.AtMs,
                ["title"] = node.Title,
                ["step"] = node.Step,
            });
        }

        var root = new JsonObject
        {
            ["info"] = new JsonObject
            {
                ["name"] = title,
                ["description"] = $"特别版路径录制 · {label} · 未经人工校验，跑之前先看一眼",
                ["author"] = "bgi-special",
                ["version"] = "1.0",
                ["bgi_version"] = Global.Version,
                ["type"] = "collect",
                ["map_name"] = _mapName,
                ["map_match_method"] = _matchMethod,
                ["tags"] = tags,
                ["enable_monster_loot_split"] = false,
            },
            ["positions"] = positions,
            ["special_meta"] = new JsonObject
            {
                ["recorder"] = "bgi-special",
                ["recorded_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                ["duration_ms"] = durationMs,
                ["sampled_points"] = sampled,
                ["kept_points"] = points.Count,
                ["trimmed_loop_points"] = trimmed,
                ["total_meters"] = Math.Round(total, 1),
                ["motion_counts"] = motionCounts,
                ["height"] = "unavailable",
                ["height_note"] = "地图匹配只给平面坐标，路径文件没有 z 字段；fly/climb 来自画面按键图标",
                ["kind"] = kind,
                ["quest"] = new JsonObject
                {
                    ["detected"] = hasQuest,
                    ["title"] = questTitle,
                    ["step"] = questStep,
                    ["node"] = questNode,
                    ["source"] = "QuestHost.Tracker",
                    ["nodes"] = questNodeArray,
                },
            },
        };

        File.WriteAllText(file, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return file;
    }
}
