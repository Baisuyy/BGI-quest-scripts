using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.Core.Script.Dependence;
using GenshinHost = BetterGenshinImpact.Core.Script.Dependence.Genshin;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoSkip;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.GameTask.SoloTask;
using BetterGenshinImpact.GameTask.StoryContainer;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.StoryContainer;

/// <summary>
/// 剧情容器原生执行引擎（由 v1.4 JS 容器移植）：经典脚本 + 主线幕，包含防摔死/防卡死/防溺水策略。
/// </summary>
public sealed class StoryContainerEngine
{
    /// <summary>运行日志流，供「剧情容器」页面实时显示。</summary>
    public static event Action<string>? LogEmitted;

    private readonly GameRuntime _runtime;
    private readonly AllConfig _config;
    private readonly StoryContainerParam _p;
    private readonly CancellationToken _ct;
    private readonly StoryRoutePlanner _planner;
    private readonly GenshinHost _genshin;
    private readonly OcrHost? _ocr;
    private readonly QuestHost? _quest;
    private readonly ChooseTalkOptionTask _talkTask;

    private (double X, double Y)? _lastPos;
    private long _posCacheTicks;
    private int _statTp, _statWalk;
    private double _statDist;
    private static readonly Regex TalkStripRegex = new(
        "[#＃\\s「」『』“”\"'‘’，。！？、：；,.!?:;()（）\\[\\]【】<>《》·…—\\-]", RegexOptions.Compiled);

    public StoryContainerEngine(GameRuntime runtime, AllConfig config, StoryContainerParam param, CancellationToken ct)
    {
        _runtime = runtime;
        _config = config;
        _p = param;
        _ct = ct;
        _planner = new StoryRoutePlanner(param);
        _genshin = new GenshinHost(runtime, config, ct);
        _talkTask = new ChooseTalkOptionTask(runtime);
        try { _ocr = new OcrHost(runtime); _quest = new QuestHost(_ocr); }
        catch { _ocr = null; _quest = null; }
    }

    private void Info(string msg)
    {
        TaskControl.Logger.LogInformation("[剧情] {Message}", msg);
        LogEmitted?.Invoke(msg);
    }

    private void Warn(string msg)
    {
        TaskControl.Logger.LogWarning("[剧情] {Message}", msg);
        LogEmitted?.Invoke("! " + msg);
    }

    private void Error(string msg)
    {
        TaskControl.Logger.LogError("[剧情] {Message}", msg);
        LogEmitted?.Invoke("✗ " + msg);
    }

    private async Task Delay(int ms)
    {
        if (ms <= 0) return;
        await _runtime.Delay(ms, _ct);
    }

    private static double Euclid(double ax, double ay, double bx, double by)
        => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));

    private static double R2(double v) => Math.Round(v * 100) / 100;

    // ───────── 当前位置 ─────────
    private (double X, double Y)? ReadPos(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && _lastPos is not null && now - _posCacheTicks < 250) return _lastPos;
        try
        {
            var p = _genshin.GetPositionFromMap();
            if (p is null) return null;
            double x = p.Value.X, y = p.Value.Y;
            if (!double.IsFinite(x) || !double.IsFinite(y)) return null;
            if (x == 0 && y == 0) return null;
            _lastPos = (x, y);
            _posCacheTicks = now;
            return _lastPos;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(double X, double Y)?> ReadPosConfirmed(int waitMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(waitMs);
        bool first = true;
        while (true)
        {
            var p = ReadPos(true);
            if (p is not null) return p;
            if (DateTime.UtcNow >= deadline) return null;
            await Delay(first ? 350 : 500);
            first = false;
        }
    }

    private QuestTracker? ReadTracker()
    {
        if (_quest is null) return null;
        try { return _quest.Tracker(); }
        catch { return null; }
    }

    private static string TrackerKey(QuestTracker? t)
    {
        if (t is null) return "";
        var raw = string.IsNullOrEmpty(t.RawText) ? t.Title + " " + t.Step : t.RawText;
        return Regex.Replace(raw, "\\s+", "");
    }

    private static string NormText(string? s)
        => TalkStripRegex.Replace(s ?? "", "");

    private static List<string> TalkCandidates(StoryStep step)
    {
        var list = new List<string>();
        void Add(string? v)
        {
            var n = NormText(v);
            if (n.Length >= 4 && !list.Contains(n)) list.Add(n);
        }
        if (step.DialogTexts is not null)
        {
            for (int i = 0; i < step.DialogTexts.Count && i < 8; i++) Add(step.DialogTexts[i]);
        }
        if (!string.IsNullOrEmpty(step.Text)) Add(step.Text);
        return list;
    }

    /// <summary>
    /// 识别剧情对话界面：与「自动剧情」共用左上角自动对话图标模板
    /// （AutoSkip/DisabledUiButton，即 Bv.IsInTalkUi）。返回 null 表示本帧识别异常、无法判断。
    /// </summary>
    private bool? TryProbeTalkIcon()
    {
        _ct.ThrowIfCancellationRequested();
        try
        {
            using var ra = _runtime.CaptureToRectArea();
            return Bv.IsInTalkUi(ra);
        }
        catch (OperationCanceledException) { throw; }
        catch (NormalEndException) { throw; }
        catch
        {
            return null;
        }
    }

    /// <summary>等待自动对话图标出现（剧情对话开始）。</summary>
    private async Task<bool> WaitForTalkIcon(int timeoutMs)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            if (TryProbeTalkIcon() == true) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Delay(300);
        }
    }

    private sealed class TalkTextProbe
    {
        public bool TextMatched { get; set; }
        public bool IconSeen { get; set; }
        public bool IconEnded { get; set; }
    }

    /// <summary>
    /// 等对白出现：OCR 核对候选对白的同时识别自动对话图标。
    /// 识别到图标说明当前确实在剧情对话里；图标出现后又持续消失说明对话已结束，提前停止等待。
    /// </summary>
    private async Task<TalkTextProbe> WaitForTalkText(List<string> cands, int timeoutMs)
    {
        var probe = new TalkTextProbe();
        if (_ocr is null) return probe;
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        var lastIconSeenAt = DateTime.MinValue;
        while (true)
        {
            var icon = TryProbeTalkIcon();
            if (icon == true)
            {
                if (!probe.IconSeen) Info("· 已识别到自动对话图标（剧情对话进行中）");
                probe.IconSeen = true;
                lastIconSeenAt = DateTime.UtcNow;
            }
            else if (icon == false && probe.IconSeen &&
                     (DateTime.UtcNow - lastIconSeenAt).TotalMilliseconds >= 2500)
            {
                probe.IconEnded = true;
                return probe;
            }

            string screen = "";
            try { screen = _ocr.ReadRegion(200, 540, 1000, 440); } catch { }
            var ns = NormText(screen);
            if (ns.Length > 0)
            {
                foreach (var c in cands)
                {
                    var snippet = c.Length > 12 ? c[..12] : c;
                    if (ns.Contains(snippet, StringComparison.Ordinal))
                    {
                        probe.TextMatched = true;
                        return probe;
                    }
                }
            }
            if (DateTime.UtcNow >= deadline) return probe;
            await Delay(500);
        }
    }

    private string? LooksDeadByOcr()
    {
        if (_ocr is null) return null;
        string text;
        try { text = _ocr.ReadRegion(200, 540, 1000, 440); }
        catch { return null; }
        if (string.IsNullOrEmpty(text)) return null;
        string[] keys = ["角色已倒下", "全部角色已倒下", "队伍全灭", "挑战失败", "重新挑战", "角色倒下"];
        foreach (var k in keys) if (text.Contains(k, StringComparison.Ordinal)) return k;
        return null;
    }

    // ───────── 路径 JSON ─────────
    private sealed class WorldPoint
    {
        public double X { get; set; }
        public double Y { get; set; }
        public byte Mode { get; set; }
    }

    private List<WorldPoint> BuildPathPositions(MovePlan plan, double tx, double ty)
    {
        var pts = plan.Path.Select(p => new WorldPoint
        {
            X = R2(StoryRoutePlanner.OX - p.X),
            Y = R2(StoryRoutePlanner.OY - p.Y),
            Mode = p.Mode
        }).ToList();
        if (pts.Count > 0)
        {
            var last = pts[^1];
            if (double.IsFinite(tx) && double.IsFinite(ty))
            {
                double tail = Euclid(last.X, last.Y, tx, ty);
                if (tail > 3 && tail <= Math.Max(0, _p.OffNetTail)) pts.Add(new WorldPoint { X = R2(tx), Y = R2(ty) });
            }
        }
        else if (double.IsFinite(tx) && double.IsFinite(ty))
        {
            pts.Add(new WorldPoint { X = R2(tx), Y = R2(ty) });
        }
        return pts;
    }

    private static string PointMoveMode(WorldPoint p, string fallback)
    {
        return p.Mode switch
        {
            StoryRoutePlanner.ModeJump => "jump",
            StoryRoutePlanner.ModeClimb => "climb",
            StoryRoutePlanner.ModeFly => "fly",
            StoryRoutePlanner.ModeSwim => "swim",
            _ => fallback
        };
    }

    private static string BuildLegJson(List<WorldPoint> points, int fromIdx, int toIdx, string moveMode, string name)
    {
        var positions = new JArray();
        for (int i = fromIdx; i < toIdx; i++)
        {
            var p = points[i];
            positions.Add(new JObject
            {
                ["x"] = p.X,
                ["y"] = p.Y,
                ["type"] = i == toIdx - 1 ? "target" : "path",
                ["move_mode"] = PointMoveMode(p, moveMode)
            });
        }
        var root = new JObject
        {
            ["info"] = new JObject
            {
                ["name"] = string.IsNullOrEmpty(name) ? "剧情容器路径" : name,
                ["type"] = "pathing",
                ["map_name"] = "Teyvat"
            },
            ["positions"] = positions
        };
        return root.ToString(Newtonsoft.Json.Formatting.None);
    }

    private static List<(int Start, int End, double Dist)> SplitLegs(List<WorldPoint> points, int maxMeters)
    {
        var legs = new List<(int Start, int End, double Dist)>();
        if (points.Count == 0) return legs;
        if (points.Count == 1) { legs.Add((0, 1, 0)); return legs; }
        int start = 0;
        maxMeters = Math.Max(20, maxMeters);
        while (start < points.Count - 1)
        {
            int end = start + 1;
            double dist = 0;
            while (end < points.Count)
            {
                double dd = Euclid(points[end - 1].X, points[end - 1].Y, points[end].X, points[end].Y);
                if (dist + dd > maxMeters) break;
                dist += dd;
                end++;
            }
            if (end == start + 1) end = start + 2;
            if (end > points.Count) end = points.Count;
            legs.Add((start, end, dist));
            start = end - 1;
        }
        return legs;
    }

    private async Task<(bool Ok, string? Error)> RunPathingJson(string json)
    {
        try
        {
            var task = PathingTask.BuildFromJson(json);
            var result = await new PathExecutor(_runtime, _config, _ct).Pathing(task);
            return (result.IsSuccess, result.ErrorMessage);
        }
        catch (OperationCanceledException) { throw; }
        catch (NormalEndException) { throw; }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    // ───────── 脱困 / 执行路径 ─────────
    private sealed class ExecResult
    {
        public bool Ok { get; set; } = true;
        public string Reason { get; set; } = "";
        public bool Fatal { get; set; }
        public bool Death { get; set; }
        public bool Stuck { get; set; }

        public static ExecResult Success() => new();
        public static ExecResult Fail(string reason, bool fatal = false, bool death = false, bool stuck = false)
            => new() { Ok = false, Reason = reason, Fatal = fatal, Death = death, Stuck = stuck };
    }

    private async Task<bool> TryDetour(double fromX, double fromY, double tx, double ty, int attempt)
    {
        try { _planner.Load(); } catch { return false; }
        double dx = tx - fromX, dy = ty - fromY;
        double d = Euclid(fromX, fromY, tx, ty);
        double ux = d > 0.5 ? dx / d : 0, uy = d > 0.5 ? dy / d : 0;
        int back = attempt > 2 ? 5 : 3;
        int side = attempt % 2 == 1 ? 1 : -1;
        var cands = new List<(double X, double Y, string Text)>();
        if (d >= 2) cands.Add((fromX - ux * back, fromY - uy * back, $"沿来路后退 {back} 米"));
        cands.Add((fromX + (-uy) * 4 * side, fromY + ux * 4 * side, $"向{(side > 0 ? "左" : "右")}侧移 4 米"));
        cands.Add((fromX - (-uy) * 4 * side, fromY - ux * 4 * side, $"向{(side > 0 ? "右" : "左")}侧移 4 米"));

        (double X, double Y, string Text)? pick = null;
        foreach (var c in cands)
        {
            int nn = _planner.NearestNode(StoryRoutePlanner.OX - c.X, StoryRoutePlanner.OY - c.Y, 20);
            if (nn < 0) continue;
            if (_planner.IsWaterNode(nn)) continue;
            pick = c;
            break;
        }
        if (pick is null)
        {
            Warn("· 尝试脱困：周围没有安全的落脚点（不在路网或靠水），不盲目移动");
            return false;
        }
        Info($"· 尝试脱困：{pick.Value.Text}");
        var json = new JObject
        {
            ["info"] = new JObject { ["name"] = "剧情容器脱困", ["type"] = "pathing", ["map_name"] = "Teyvat" },
            ["positions"] = new JArray(new JObject
            {
                ["x"] = R2(pick.Value.X), ["y"] = R2(pick.Value.Y),
                ["type"] = "target", ["move_mode"] = _p.MoveMode
            })
        }.ToString(Newtonsoft.Json.Formatting.None);
        try { await RunPathingJson(json); }
        catch (OperationCanceledException) { throw; }
        catch (NormalEndException) { throw; }
        catch (Exception e) { Warn("脱困路径执行异常：" + e.Message); }
        var p = await ReadPosConfirmed(2500);
        if (p is not null && Euclid(p.Value.X, p.Value.Y, fromX, fromY) >= 2)
        {
            Info($"· 脱困移动成功，离开原位 {Math.Round(Euclid(p.Value.X, p.Value.Y, fromX, fromY))} 米");
            return true;
        }
        Warn("脱困没有产生有效位移");
        return false;
    }

    private async Task<ExecResult> ExecPlan(MovePlan plan, double tx, double ty, string label)
    {
        if (plan.Degraded)
        {
            Warn(plan.Reason ?? "路网降级");
            if (_p.DryRun) return ExecResult.Success();
            if (!_p.AllowTeleport)
                return ExecResult.Fail("不传送模式且没有可用路径（" + (plan.Reason ?? "") + "）");
            try { await _genshin.Tp(R2(tx), R2(ty)); _statTp++; }
            catch (OperationCanceledException) { throw; }
            catch (NormalEndException) { throw; }
            catch (Exception e) { return ExecResult.Fail("传送失败：" + e.Message); }
            return ExecResult.Success();
        }

        string head = plan.Mode == "teleport"
            ? $"锚点 ({Math.Round(plan.AnchorX)}, {Math.Round(plan.AnchorY)})，"
            : plan.Near ? "直接步行（不传送），"
            : plan.Approximate ? "步行（从最近锚点起算），" : "步行，";
        Info($"· {head}剩余 {(plan.WalkDist / 1000):F2} km，{plan.Path.Count} 个路点" +
             (plan.OffNet > 3 ? $"，目标离路网 {Math.Round(plan.OffNet)} 米" : ""));

        if (_p.DryRun)
        {
            Info("· [试算] 不传送、不跑图");
            return ExecResult.Success();
        }

        if (plan.Mode == "teleport")
        {
            try { await _genshin.Tp(R2(plan.AnchorX), R2(plan.AnchorY)); _statTp++; }
            catch (OperationCanceledException) { throw; }
            catch (NormalEndException) { throw; }
            catch (Exception e) { return ExecResult.Fail("传送失败：" + e.Message); }
            if (plan.WalkDist < 40 || plan.Path.Count <= 1)
            {
                Info($"· 已传送，目标在锚点旁 {Math.Round(plan.WalkDist)} 米内");
                return ExecResult.Success();
            }
            Info($"· 已传送到锚点，开始步行 {plan.WalkDist:F0} 米");
        }

        if (plan.Path.Count <= 1)
        {
            Info("· 已经在目标点上");
            return ExecResult.Success();
        }

        if (plan.Path.Count > 0)
        {
            var last = plan.Path[^1];
            double tailDist = Euclid(StoryRoutePlanner.OX - last.X, StoryRoutePlanner.OY - last.Y, tx, ty);
            if (double.IsFinite(tailDist) && tailDist > Math.Max(0, _p.OffNetTail) + 2)
                Warn($"目标离路网终点 {Math.Round(tailDist)} 米，超过安全尾段 {Math.Max(0, _p.OffNetTail)} 米，只走到路网终点，不直线抄近道");
        }

        var points = BuildPathPositions(plan, tx, ty);
        if (points.Count == 0) return ExecResult.Fail("没有可执行的路径点");
        string mm = string.IsNullOrWhiteSpace(plan.MoveModeOverride) ? _p.MoveMode : plan.MoveModeOverride!;
        if (string.IsNullOrWhiteSpace(mm)) mm = "run";
        var legs = SplitLegs(points, _p.LegMeters);
        _statWalk++;
        var planT0 = DateTime.UtcNow;

        for (int li = 0; li < legs.Count; li++)
        {
            var leg = legs[li];
            if ((DateTime.UtcNow - planT0).TotalSeconds > Math.Max(30, _p.MoveTimeoutSec))
                return ExecResult.Fail($"跑图超时（超过 {Math.Max(30, _p.MoveTimeoutSec)} 秒），可能卡住了", stuck: true);

            var before = await ReadPosConfirmed(1200);
            if (before is not null) _lastPos = before;
            var json = BuildLegJson(points, leg.Start, leg.End, mm, label);
            var (ok, pathErr) = await RunPathingJson(json);
            if (!ok)
            {
                var dead1 = LooksDeadByOcr();
                if (dead1 is not null)
                    return ExecResult.Fail($"画面出现「{dead1}」，疑似摔落/溺水/阵亡", fatal: true, death: true);
                var afterFail = await ReadPosConfirmed(1500);
                if (before is not null && afterFail is not null)
                {
                    double jumped = Euclid(before.Value.X, before.Value.Y, afterFail.Value.X, afterFail.Value.Y);
                    if (jumped > 180)
                        return ExecResult.Fail($"第 {li + 1} 段执行失败且位置跨越大段跳变 {Math.Round(jumped)} 米（疑似摔落/溺亡后被送回复活点）",
                            fatal: true, death: true);
                    return ExecResult.Fail($"路径执行失败（第 {li + 1}/{legs.Count} 段，可能被障碍物挡住或超时）" +
                                           (string.IsNullOrEmpty(pathErr) ? "" : "：" + pathErr), stuck: jumped < 2);
                }
                return ExecResult.Fail($"路径执行失败（第 {li + 1}/{legs.Count} 段，可能被障碍物挡住或超时）" +
                                       (string.IsNullOrEmpty(pathErr) ? "" : "：" + pathErr));
            }

            var after = await ReadPosConfirmed(3000);
            if (after is null)
            {
                var dead2 = LooksDeadByOcr();
                if (dead2 is not null)
                    return ExecResult.Fail($"第 {li + 1} 段后读不到位置，画面出现「{dead2}」，疑似阵亡/倒地", fatal: true, death: true);
                return ExecResult.Fail($"第 {li + 1} 段结束后读不到角色位置，无法确认是否跟上路径");
            }
            _lastPos = after;
            if (before is not null)
            {
                double moved = Euclid(before.Value.X, before.Value.Y, after.Value.X, after.Value.Y);
                if (moved > Math.Max(180, leg.Dist * 4 + 120))
                    return ExecResult.Fail($"第 {li + 1} 段位置异常跳变 {Math.Round(moved)} 米（疑似摔落/溺亡后被送回复活点）",
                        fatal: true, death: true);
                if (li < legs.Count - 1 && leg.Dist > 15 && moved < Math.Min(5, leg.Dist * 0.2))
                    return ExecResult.Fail($"第 {li + 1} 段位置几乎没有变化（可能被障碍物挡住）", stuck: true);
                var legEnd = points[leg.End - 1];
                double off = Euclid(after.Value.X, after.Value.Y, legEnd.X, legEnd.Y);
                if (off > Math.Max(80, leg.Dist * 2 + 40))
                    return ExecResult.Fail($"第 {li + 1} 段偏离路径终点 {Math.Round(off)} 米");
            }
        }

        _statDist += plan.WalkDist;
        return ExecResult.Success();
    }

    // ───────── 步骤执行 ─────────
    private sealed class StepResult
    {
        public bool Ok { get; set; } = true;
        public bool Verified { get; set; } = true;
        public string Reason { get; set; } = "";
        public bool Fatal { get; set; }
        public bool Death { get; set; }
        public bool Stuck { get; set; }

        public static StepResult Success() => new();
        public static StepResult Unverified(string reason) => new() { Ok = true, Verified = false, Reason = reason };
        public static StepResult Fail(string reason) => new() { Ok = false, Reason = reason, Verified = false };
    }

    private async Task<StepResult> RunMove(StoryStep step, string label)
    {
        double tx = step.X ?? double.NaN, ty = step.Y ?? double.NaN;
        if (!double.IsFinite(tx) || !double.IsFinite(ty))
        {
            Error($"{label} 没有有效坐标");
            return StepResult.Fail("坐标无效");
        }

        int tries = Math.Max(0, _p.Retry) + 1;
        string? mm = string.IsNullOrWhiteSpace(step.MoveMode) ? null : step.MoveMode;
        double radius = step.Radius > 0 ? step.Radius.Value : Math.Max(1, _p.ArriveRadius);
        string lastReason = "";
        (double X, double Y)? lastStart = null;
        int sameSpot = 0;

        for (int attempt = 1; attempt <= tries; attempt++)
        {
            var from = await ReadPosConfirmed(1500);
            from ??= _lastPos;

            if (attempt > 1)
            {
                if (lastStart is not null && from is not null &&
                    Euclid(from.Value.X, from.Value.Y, lastStart.Value.X, lastStart.Value.Y) < 2.5)
                {
                    sameSpot++;
                    if (sameSpot >= 1)
                    {
                        var msg = _planner.AddStuckPoint(from.Value.X, from.Value.Y, "多次尝试仍无法离开当前位置");
                        if (msg is not null) Warn(msg);
                        Error($"彻底卡在 ({Math.Round(from.Value.X)}, {Math.Round(from.Value.Y)}) 附近，重试也无法离开，已停下（不继续盲目重试）");
                        return StepResult.Fail("彻底卡死（连续无法离开当前位置）");
                    }
                }
                else
                {
                    sameSpot = 0;
                }
                Info($"· 第 {attempt} 次尝试，从当前 (" +
                     $"{Math.Round(from?.X ?? tx)}, {Math.Round(from?.Y ?? ty)}) 重新规划");
            }

            var startPos = from;
            if (from is not null) _lastPos = from;

            var plan = _planner.PlanMove(tx, ty, from?.X ?? double.NaN, from?.Y ?? double.NaN);
            if (_planner.LastStuckMaskCount > 0 && plan.Ok)
                Info($"· 已绕开 {_planner.LastStuckMaskCount} 个卡死点周边路网节点");
            if (!plan.Ok)
            {
                Error(plan.Reason ?? "规划失败");
                return StepResult.Fail(plan.Reason ?? "规划失败");
            }
            if (!string.IsNullOrWhiteSpace(plan.Warning) && !plan.Degraded) Warn(plan.Warning!);
            plan.MoveModeOverride = mm;

            var res = await ExecPlan(plan, tx, ty, label);
            if (!res.Ok)
            {
                lastReason = res.Reason;
                Warn(lastReason);
                if (res.Fatal)
                {
                    Error(lastReason + "，已停止该节点（不再重试）");
                    return new StepResult { Ok = false, Reason = lastReason, Fatal = true, Death = res.Death };
                }
                if (res.Stuck && from is not null)
                {
                    var msg = _planner.AddStuckPoint(from.Value.X, from.Value.Y, "路径执行时位置没有变化");
                    if (msg is not null) Warn(msg);
                }
            }
            else if (_p.DryRun)
            {
                return StepResult.Success();
            }
            else
            {
                await Delay(200);
                var p = await ReadPosConfirmed(4000);
                if (p is null)
                {
                    lastReason = "读不到角色位置，无法确认是否到位";
                    Warn(lastReason);
                }
                else
                {
                    double gap = Euclid(p.Value.X, p.Value.Y, tx, ty);
                    if (gap <= radius)
                    {
                        if (gap > 12) Info($"· 已到位，误差 {Math.Round(gap)} 米");
                        return StepResult.Success();
                    }
                    if (startPos is not null &&
                        Euclid(p.Value.X, p.Value.Y, startPos.Value.X, startPos.Value.Y) < 2.5)
                    {
                        lastReason = "位置几乎没有变化（可能被挡住或卡住）";
                        if (from is not null)
                        {
                            var msg = _planner.AddStuckPoint(from.Value.X, from.Value.Y, "走完路径后仍在原地");
                            if (msg is not null) Warn(msg);
                        }
                    }
                    else
                    {
                        lastReason = $"离目标还有 {Math.Round(gap)} 米";
                    }
                    Warn(lastReason + (attempt < tries ? "，重新规划" : ""));
                }
            }

            if (attempt < tries)
            {
                var cur = await ReadPosConfirmed(1200);
                if (cur is not null) await TryDetour(cur.Value.X, cur.Value.Y, tx, ty, attempt);
            }
        }

        if (_p.StrictArrive)
        {
            Error($"重试 {Math.Max(0, _p.Retry)} 次仍未到达目标：{lastReason}");
            return StepResult.Fail(lastReason.Length > 0 ? lastReason : "未到达目标");
        }
        Warn($"没有精确到位（{lastReason}），按配置继续往下走");
        return StepResult.Unverified(lastReason.Length > 0 ? lastReason : "未精确到位");
    }

    private async Task<StepResult> RunWait(StoryStep step, string label)
    {
        string mode = string.IsNullOrEmpty(step.Mode) ? "task" : step.Mode!;
        int limitMs = (int)Math.Round((step.TimeoutSec ?? 90) * 1000);

        if (mode == "sec")
        {
            double sec = step.WaitSec ?? step.TimeoutSec ?? 3;
            sec = Math.Min(Math.Max(sec, 0.2), 600);
            Info($"· 固定等待 {sec} 秒");
            if (_p.DryRun) return StepResult.Success();
            await Delay((int)Math.Round(sec * 1000));
            return StepResult.Success();
        }

        if (mode == "pos")
        {
            if (!double.IsFinite(step.X ?? double.NaN) || !double.IsFinite(step.Y ?? double.NaN))
            {
                Error("位置等待缺少坐标");
                return StepResult.Fail("位置等待缺少坐标");
            }
            double px = step.X!.Value, py = step.Y!.Value;
            double rad = step.Radius ?? 30;
            Info($"· 等待靠近 ({Math.Round(px)}, {Math.Round(py)}) {rad} 米内");
            if (_p.DryRun) return StepResult.Success();
            var t0 = DateTime.UtcNow;
            while ((DateTime.UtcNow - t0).TotalMilliseconds < limitMs)
            {
                var pp = ReadPos(true);
                if (pp is not null && Euclid(pp.Value.X, pp.Value.Y, px, py) <= rad)
                {
                    Info("· ✓ 已靠近");
                    return StepResult.Success();
                }
                await Delay(700);
            }
            Warn("超时，仍未靠近目标位置");
            return StepResult.Fail("等待靠近超时");
        }

        string text = step.TaskText ?? "";
        if (string.IsNullOrEmpty(text))
        {
            Info($"{label} 没有指定任务文字，按固定秒数等待");
            if (!_p.DryRun) await Delay(Math.Min(limitMs, 5000));
            return StepResult.Success();
        }
        if (_quest is null)
        {
            Warn("宿主没有任务追踪，无法等待「" + text + "」");
            return StepResult.Fail("宿主没有任务追踪");
        }
        Info($"· 等待任务面板出现「{text}」");
        if (_p.DryRun) return StepResult.Success();
        var start = DateTime.UtcNow;
        while ((DateTime.UtcNow - start).TotalMilliseconds < limitMs)
        {
            var tr = ReadTracker();
            var body = tr is null ? "" : $"{tr.Title} {tr.Step} {tr.RawText}";
            if (body.Contains(text, StringComparison.Ordinal))
            {
                Info("· ✓ 已出现");
                return StepResult.Success();
            }
            await Delay(1000);
        }
        Warn("超时未出现：" + text);
        return StepResult.Fail("任务追踪未出现：" + text);
    }

    private async Task<StepResult> RunTalk(StoryStep step, string label)
    {
        var opts = new List<string>();
        if (step.Options is { Count: > 0 }) opts.AddRange(step.Options.Where(o => !string.IsNullOrWhiteSpace(o)));
        else if (!string.IsNullOrWhiteSpace(step.Option)) opts.Add(step.Option!);

        Info("· 对话段" + (opts.Count > 0
            ? "，优先选项「" + string.Join("」/「", opts) + "」"
            : "，交给自动剧情"));

        if (_p.DryRun)
        {
            Info("· [试算] 不点选项、不等待");
            return StepResult.Success();
        }

        double lead = step.LeadSec ?? 1.2;
        if (!double.IsFinite(lead)) lead = 1.2;
        await Delay((int)Math.Round(Math.Min(Math.Max(lead, 0), 10) * 1000));

        if (opts.Count > 0)
        {
            bool clicked = false;
            string lastErr = "";
            var deadline = DateTime.UtcNow.AddSeconds(Math.Max(5, step.TimeoutSec ?? 15));
            while (true)
            {
                for (int i = 0; i < opts.Count && !clicked; i++)
                {
                    try
                    {
                        var r = await _talkTask.SingleSelectText(opts[i], _ct, 5);
                        if (r == TalkOptionRes.FoundAndClick)
                        {
                            clicked = true;
                            Info($"· 已选选项「{opts[i]}」");
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (NormalEndException) { throw; }
                    catch (Exception e) { lastErr = e.Message; }
                }
                if (clicked || DateTime.UtcNow >= deadline) break;
                await Delay(700);
            }
            if (!clicked)
            {
                Error("对话选项未出现或点击失败" + (lastErr.Length > 0 ? "：" + lastErr : ""));
                return StepResult.Fail("对话选项点击失败");
            }
        }

        var cands = TalkCandidates(step);
        bool verified = true;
        string vreason = "";
        bool iconSeen = false;
        if (cands.Count > 0)
        {
            if (_ocr is null)
            {
                verified = false;
                vreason = "宿主不支持 OCR，未校验对白";
            }
            else
            {
                int waitMs = (int)Math.Min(6000, Math.Max(1500, (step.TimeoutSec ?? 8) * 1000));
                var probe = await WaitForTalkText(cands, waitMs);
                iconSeen = probe.IconSeen;
                if (probe.TextMatched)
                {
                    verified = true;
                    if (!iconSeen && opts.Count == 0)
                        Warn("识别到对白文本，但未识别到自动对话图标（可能不在剧情对话界面）");
                }
                else if (iconSeen)
                {
                    // 没核对到对白文本，但自动对话图标说明确实在剧情对话里，按识别到对话处理
                    verified = true;
                    Info("· 未核对到候选对白，但已识别到自动对话图标，确认处于剧情对话" +
                         (probe.IconEnded ? "（随后图标消失，对话已结束）" : ""));
                }
                else
                {
                    verified = false;
                    vreason = "画面中未识别到该段对白，也未识别到自动对话图标（可能不在剧情对话中）";
                }
            }
        }
        else if (opts.Count > 0)
        {
            // SingleSelectText 通过 Bv.WaitAndSkipForTalkUi 识别自动对话图标后才点选项，
            // 能点中说明已确认在剧情对话界面。
            iconSeen = true;
            verified = true;
        }
        else
        {
            // 没有候选对白时不再盲等固定秒数：先等自动对话图标出现，确认确实在剧情对话里
            iconSeen = await WaitForTalkIcon(3000);
            if (iconSeen)
            {
                Info("· 已识别到自动对话图标（剧情对话进行中）");
                verified = true;
            }
            else
            {
                verified = false;
                vreason = "未识别到自动对话图标（画面不在剧情对话中）";
            }
        }

        double waitSec = step.WaitSec ?? (step.HasDialog && verified ? 1 : 3);
        int waitMs2 = (int)Math.Round(Math.Max(0, waitSec) * 1000);
        if (iconSeen && verified && waitMs2 > 0)
        {
            // 等待期间继续盯自动对话图标：图标持续消失说明本段对话已结束，提前结束等待
            var waitDeadline = DateTime.UtcNow.AddMilliseconds(waitMs2);
            var lastIconAt = DateTime.UtcNow;
            while (DateTime.UtcNow < waitDeadline)
            {
                await Delay(300);
                if (TryProbeTalkIcon() == true)
                {
                    lastIconAt = DateTime.UtcNow;
                }
                else if ((DateTime.UtcNow - lastIconAt).TotalMilliseconds >= 2500)
                {
                    Info("· 自动对话图标已消失，本段对话结束");
                    break;
                }
            }
        }
        else
        {
            await Delay(waitMs2);
        }
        if (!verified) Warn("对话未验证：" + vreason);
        return verified ? StepResult.Success() : StepResult.Unverified(vreason);
    }

    /// <summary>执行主仓库剧情脚本的一段已录路线：传送到首点 → 沿路线 JSON 跑图；单点/配置跳过的段直接略过。</summary>
    private async Task<StepResult> RunRoute(StoryStep step, string label)
    {
        if (step.Skip)
        {
            Info("· 跳过本段：" + (string.IsNullOrWhiteSpace(step.Comment) ? label : step.Comment) +
                 (string.IsNullOrWhiteSpace(step.SkipReason) ? "" : "（" + step.SkipReason + "）"));
            return StepResult.Success();
        }
        if (string.IsNullOrWhiteSpace(step.File))
        {
            Error("路线步骤缺少 file");
            return StepResult.Fail("路线步骤缺少 file");
        }
        var rel = ("story/" + step.File).Replace('\\', '/');
        var json = StoryContainerPaths.ReadText(rel);
        if (json is null)
        {
            Error("路线文件不存在：" + rel);
            return StepResult.Fail("路线文件不存在：" + rel);
        }
        JObject jo;
        try { jo = JObject.Parse(json); }
        catch (Exception e) { return StepResult.Fail("路线 JSON 解析失败：" + e.Message); }
        var positions = jo["positions"] as JArray;
        if (positions is null || positions.Count < 2)
        {
            Warn("路线不足 2 个点（任务提示点而非路线），跳过：" + rel);
            return StepResult.Success();
        }
        string map = !string.IsNullOrWhiteSpace(step.Map) ? step.Map!
            : (jo["info"]?["map_name"]?.ToString() ?? "Teyvat");
        double px = positions[0]["x"]?.Value<double>() ?? 0;
        double py = positions[0]["y"]?.Value<double>() ?? 0;
        Info($"· 路线段「{(string.IsNullOrWhiteSpace(step.Comment) ? label : step.Comment)}」 {positions.Count} 个点，地图 {map}");
        if (_p.DryRun)
        {
            Info("· [试算] 不传送、不跑图");
            return StepResult.Success();
        }
        if (_p.AllowTeleport)
        {
            try
            {
                if (string.Equals(map, "Teyvat", StringComparison.OrdinalIgnoreCase))
                    await _genshin.Tp(R2(px), R2(py));
                else
                    await _genshin.Tp(R2(px), R2(py), map, false);
                _statTp++;
            }
            catch (OperationCanceledException) { throw; }
            catch (NormalEndException) { throw; }
            catch (Exception e)
            {
                return StepResult.Fail("传送失败：" + e.Message);
            }
            Info($"· 已传送至路线首点 ({Math.Round(px)}, {Math.Round(py)})");
            await Delay(2500);
        }
        var (ok, pathErr) = await RunPathingJson(json);
        await Delay(600);
        if (!ok)
            return StepResult.Fail("路线未走完：" + (string.IsNullOrEmpty(pathErr) ? "可能卡住或超时" : pathErr));
        _statWalk++;
        return StepResult.Success();
    }

    private StepResult RunNote(StoryStep step, string label)
    {
        Info("· " + (string.IsNullOrWhiteSpace(step.Comment) ? label : step.Comment));
        return StepResult.Success();
    }

    // ───────── 任务黄标指引跟随 ─────────

    private enum QuestGuideResult
    {
        Arrived,
        Dialogue,
        NoMarker,
        Stuck,
        Timeout
    }

    /// <summary>任务追踪面板里显示的距离（米），读不到返回 null。</summary>
    private static int? ParseQuestDistance(QuestTracker? tracker)
    {
        if (tracker is null) return null;
        var text = (tracker.RawText ?? "") + "\n" + (tracker.Step ?? "");
        var m = Regex.Match(text, @"(\d{1,4})\s*(?:m(?![a-zA-Z])|米)", RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var d)) return d;
        return null;
    }

    /// <summary>任务追踪文本键（去掉距离数字，避免边走距离变化被误判成目标变化）。</summary>
    private static string TrackerTitleStep(QuestTracker? t)
    {
        if (t is null) return "";
        var s = (t.Title ?? "") + "|" + (t.Step ?? "");
        s = Regex.Replace(s, @"\d{1,4}\s*(?:m(?![a-zA-Z])|米)", "", RegexOptions.IgnoreCase);
        return Regex.Replace(s, "\\s+", "");
    }

    /// <summary>识别屏幕上的任务追踪标：黄色优先，兼容蓝色导航点（与原版自动追踪同一组模板）。</summary>
    private static bool TryFindQuestMarker(ImageRegion ra, out int cx, out int cy)
    {
        using var yellow = ra.Find(ElementRecognition.Get("YellowTrackPoint", ra));
        if (yellow.IsExist())
        {
            cx = yellow.X + yellow.Width / 2;
            cy = yellow.Y + yellow.Height / 2;
            return true;
        }
        using var blue = ra.Find(ElementRecognition.Get("BlueTrackPoint", ra));
        if (blue.IsExist())
        {
            cx = blue.X + blue.Width / 2;
            cy = blue.Y + blue.Height / 2;
            return true;
        }
        cx = 0;
        cy = 0;
        return false;
    }

    private static void SetMoveForward(bool down)
    {
        try { InputHub.Foreground.SimulateAction(GIActions.MoveForward, down ? KeyType.KeyDown : KeyType.KeyUp); }
        catch { }
    }

    /// <summary>
    /// 跟随游戏里的任务黄标指引走到任务点：
    /// 按 V 让视角朝向当前追踪任务 → 识别屏幕上的黄色任务追踪标 → 转视角对准后按住 W 前进。
    /// 到达判定：任务面板距离 ≤ 4m / 触发剧情对话 / 出现 F 交互 / 任务追踪目标变化。
    /// </summary>
    private async Task<(QuestGuideResult Result, string Message)> FollowQuestMarkerAsync(string label, int timeoutMs)
    {
        bool wDown = false;
        try
        {
            try { if (!_runtime.Window.IsForeground) _runtime.Window.Activate(); } catch { }

            var uiDeadline = DateTime.UtcNow.AddSeconds(6);
            while (true)
            {
                using var probe = _runtime.CaptureToRectArea();
                if (Bv.IsInTalkUi(probe)) return (QuestGuideResult.Dialogue, "已进入剧情对话");
                if (Bv.IsInMainUi(probe)) break;
                if (DateTime.UtcNow >= uiDeadline)
                    return (QuestGuideResult.NoMarker, "当前不在大世界主界面");
                await Delay(300);
            }

            string startTracker = TrackerTitleStep(ReadTracker());
            Info($"· 跟随任务黄标：{label}（按 V 导航）");
            InputHub.Foreground.SimulateAction(GIActions.QuestNavigation);
            await Delay(800);

            var start = DateTime.UtcNow;
            var deadline = start.AddMilliseconds(Math.Max(30000, timeoutMs));
            var lastNavAt = start;
            var lastSeenAt = DateTime.MinValue;
            var lastTrackerAt = DateTime.MinValue;
            var lastDangerAt = DateTime.MinValue;
            var lastStuckCheckAt = DateTime.UtcNow;
            double? lastProbeX = null, lastProbeY = null;
            bool everSeen = false;
            int stuckCount = 0;
            int? lastDistance = null;

            while (DateTime.UtcNow < deadline)
            {
                _ct.ThrowIfCancellationRequested();

                using var ra = _runtime.CaptureToRectArea();
                if (Bv.IsInTalkUi(ra))
                {
                    if (wDown) { SetMoveForward(false); wDown = false; }
                    Info("· 跟随任务黄标：已到达并触发剧情对话");
                    return (QuestGuideResult.Dialogue, "已触发剧情对话");
                }

                // F 交互提示：只在已经离目标很近时才算到达，避免路过可拾取物误判
                if (everSeen && lastDistance is not null && lastDistance <= 15 && Bv.FindF(ra))
                {
                    if (wDown) { SetMoveForward(false); wDown = false; }
                    Info("· 跟随任务黄标：附近出现交互提示，已到任务点");
                    return (QuestGuideResult.Arrived, "附近出现交互提示");
                }

                // 任务追踪距离/目标变化 + 倒地检测（低频）
                if ((DateTime.UtcNow - lastTrackerAt).TotalMilliseconds >= 700)
                {
                    lastTrackerAt = DateTime.UtcNow;
                    var tracker = ReadTracker();
                    var dist = ParseQuestDistance(tracker);
                    if (dist is not null)
                    {
                        lastDistance = dist;
                        if (dist <= 4)
                        {
                            if (wDown) { SetMoveForward(false); wDown = false; }
                            Info($"· 跟随任务黄标：任务距离 {dist} 米，已到任务点");
                            return (QuestGuideResult.Arrived, $"任务距离 {dist} 米");
                        }
                    }
                    var curKey = TrackerTitleStep(tracker);
                    if (!string.IsNullOrEmpty(startTracker) && !string.IsNullOrEmpty(curKey) &&
                        !string.Equals(startTracker, curKey, StringComparison.Ordinal))
                    {
                        if (wDown) { SetMoveForward(false); wDown = false; }
                        Info("· 跟随任务黄标：任务追踪目标已变化，视为到达");
                        return (QuestGuideResult.Arrived, "任务追踪目标已变化");
                    }
                }
                if ((DateTime.UtcNow - lastDangerAt).TotalMilliseconds >= 1500)
                {
                    lastDangerAt = DateTime.UtcNow;
                    var dead = LooksDeadByOcr();
                    if (dead is not null)
                    {
                        if (wDown) { SetMoveForward(false); wDown = false; }
                        return (QuestGuideResult.Stuck, $"跟随任务黄标时出现「{dead}」");
                    }
                }

                bool hasMarker = TryFindQuestMarker(ra, out int mx, out int my);
                if (hasMarker)
                {
                    everSeen = true;
                    lastSeenAt = DateTime.UtcNow;

                    int screenW = ra.Width, screenH = ra.Height;
                    int centerX = screenW / 2, centerY = screenH / 2;
                    int xOffset = mx - centerX;
                    int yOffset = my - centerY;

                    // 水平转向：任务标在右 → 鼠标右移；在左 → 鼠标左移
                    int moveX = Math.Clamp(xOffset / 8, -350, 350);
                    if (Math.Abs(xOffset) <= 40) moveX = 0;
                    if (moveX != 0) InputHub.Foreground.Mouse.MoveMouseBy(moveX, 0);

                    if (yOffset > 60)
                    {
                        // 任务标在屏幕下半：低头把它抬到屏幕上半，方便边跑边看（按偏移比例，避免转过头）
                        int moveY = Math.Clamp(yOffset / 6, 40, 300);
                        InputHub.Foreground.Mouse.MoveMouseBy(0, moveY);
                        if (wDown) { SetMoveForward(false); wDown = false; }
                    }
                    else if (Math.Abs(xOffset) <= 60)
                    {
                        if (!wDown) { SetMoveForward(true); wDown = true; }
                    }
                    else
                    {
                        if (wDown) { SetMoveForward(false); wDown = false; }
                    }
                }
                else
                {
                    if (wDown) { SetMoveForward(false); wDown = false; }
                    if (everSeen)
                    {
                        var missingMs = (DateTime.UtcNow - lastSeenAt).TotalMilliseconds;
                        if (missingMs > 1800 && (DateTime.UtcNow - lastNavAt).TotalMilliseconds > 2200)
                        {
                            // 走过头/被地形挡住/镜头偏了：重新按 V 把镜头转回任务方向
                            InputHub.Foreground.SimulateAction(GIActions.QuestNavigation);
                            lastNavAt = DateTime.UtcNow;
                        }
                        if (missingMs > 8000)
                            return (QuestGuideResult.NoMarker, "任务黄标消失超过 8 秒");
                    }
                    else if ((DateTime.UtcNow - start).TotalMilliseconds > 8000)
                    {
                        return (QuestGuideResult.NoMarker, "未识别到任务黄标指引（请确认游戏里已追踪对应任务）");
                    }
                }

                // 走路卡住检测：连续 3 次（约 9 秒）位置几乎没变，跳一下还不动就判卡住
                if ((DateTime.UtcNow - lastStuckCheckAt).TotalMilliseconds >= 3000)
                {
                    lastStuckCheckAt = DateTime.UtcNow;
                    var p = ReadPos(true);
                    if (p is not null)
                    {
                        if (wDown && lastProbeX is not null && lastProbeY is not null &&
                            Euclid(p.Value.X, p.Value.Y, lastProbeX.Value, lastProbeY.Value) < 1.5)
                        {
                            stuckCount++;
                            if (stuckCount >= 3)
                            {
                                if (wDown) { SetMoveForward(false); wDown = false; }
                                return (QuestGuideResult.Stuck, "跟随任务黄标时位置长时间没有变化（可能被挡住）");
                            }
                            try { InputHub.Foreground.SimulateAction(GIActions.Jump); } catch { }
                        }
                        else if (wDown)
                        {
                            stuckCount = 0;
                        }
                        lastProbeX = p.Value.X;
                        lastProbeY = p.Value.Y;
                    }
                }

                await Delay(120);
            }

            if (wDown) { SetMoveForward(false); wDown = false; }
            var tail = lastDistance is not null ? $"（最后读到距离 {lastDistance} 米）" : "";
            return (QuestGuideResult.Timeout, "跟随任务黄标超时" + tail);
        }
        finally
        {
            if (wDown) SetMoveForward(false);
        }
    }

    // ───────── 预检 ─────────
    private void Preflight(List<ClassicJob> jobs)
    {
        if (!_planner.IsLoaded)
        {
            try { _planner.Load(); }
            catch (Exception e) { Error("预检跳过：" + e.Message); return; }
        }
        bool verbose = _p.PreflightOnly || _p.DryRun;
        int total = 0, good = 0, bad = 0;
        double sumM = 0;
        var badList = new List<string>();
        Info("");
        Info("──── 预检：每个移动点能不能走 ────");
        foreach (var job in jobs)
        {
            bool printed = false;
            foreach (var js in job.Steps)
            {
                var st = js.Step;
                var t = string.IsNullOrEmpty(st.Type) ? "move" : st.Type;
                if (t != "move" && t != "teleport") continue;
                total++;
                double tx = st.X ?? double.NaN, ty = st.Y ?? double.NaN;
                if (!double.IsFinite(tx) || !double.IsFinite(ty))
                {
                    bad++;
                    var m0 = $"[{js.No}] 坐标无效";
                    Error($"{job.Name} {m0}");
                    badList.Add(job.Name + " " + m0);
                    continue;
                }
                var (reachable, anchorDist, msg) = _planner.PreflightPoint(tx, ty);
                if (!reachable)
                {
                    bad++;
                    Error($"{job.Name} [{js.No}] {msg}");
                    badList.Add($"{job.Name} [{js.No}] {msg}");
                    continue;
                }
                good++;
                sumM += anchorDist;
                if (msg.Contains("附近没有锚点", StringComparison.Ordinal))
                    Warn($"{job.Name} [{js.No}] {msg}");
                int node = _planner.NearestNode(StoryRoutePlanner.OX - tx, StoryRoutePlanner.OY - ty, StoryRoutePlanner.SnapR);
                if (node >= 0)
                {
                    double offD = Euclid(_planner.NodeWorldX(node), _planner.NodeWorldY(node), tx, ty);
                    if (offD > Math.Max(0, _p.OffNetTail) + 2)
                        Warn($"{job.Name} [{js.No}] 目标离路网 {Math.Round(offD)} 米，超过安全尾段 {Math.Max(0, _p.OffNetTail)} 米；运行时只走到路网节点，不直线抄近道");
                }
                if (verbose)
                {
                    if (!printed) { Info("  " + job.Name); printed = true; }
                    Info($"    · [{js.No}] ({Math.Round(tx)},{Math.Round(ty)}) 锚点 {Math.Round(anchorDist)} 米");
                }
            }
        }
        if (total == 0) { Info("  没有移动点，不用预检"); return; }
        var finalMsg = $"预检结果：{total} 个移动点，{good} 可达 / {bad} 不可达，" +
                       (_p.AllowTeleport ? "传送到锚点后共需步行 " : "锚点侧步行 ") +
                       $"{(sumM / 1000):F2} km";
        if (bad > 0) Warn(finalMsg); else Info(finalMsg);
        foreach (var b in badList) Error("  ✗ " + b);
    }

    // ───────── 经典模式 ─────────
    private sealed class JobStep
    {
        public StoryStep Step { get; set; } = new();
        public int No { get; set; }
    }

    private sealed class ClassicJob
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public List<JobStep> Steps { get; set; } = [];
        public int Total { get; set; }
        public int Skipped { get; set; }
    }

    private (List<ClassicJob> Jobs, string? Error) BuildJobs()
    {
        var jobs = new List<ClassicJob>();
        if (_p.PlanOn.Count == 0)
        {
            var doc = StoryDocument.Load(string.IsNullOrWhiteSpace(_p.StoryFile) ? "story.json" : _p.StoryFile);
            if (doc is null) return (jobs, "没有勾选任何剧情，也没有可用的 " + _p.StoryFile);
            if (doc.Steps.Count == 0) return (jobs, _p.StoryFile + " 里没有 steps / positions");
            jobs.Add(new ClassicJob
            {
                Id = "(单剧本)",
                Name = string.IsNullOrWhiteSpace(doc.Name) ? _p.StoryFile : doc.Name!,
                Steps = doc.Steps.Select((s, i) => new JobStep { Step = s, No = i + 1 }).ToList(),
                Total = doc.Steps.Count
            });
            return (jobs, null);
        }

        var catalog = StoryContainerCatalog.ListClassicStories()
            .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var id in _p.PlanOn)
        {
            if (!catalog.TryGetValue(id, out var meta))
            {
                Error($"剧情 {id} 不在清单里（story/index.json）");
                continue;
            }
            var doc = StoryDocument.Load("story/" + meta.File);
            if (doc is null)
            {
                Error($"剧情 {id} 读取失败：story/{meta.File}");
                continue;
            }
            if (doc.Steps.Count == 0)
            {
                Warn($"剧情 {id} 没有节点，跳过");
                continue;
            }
            var dropped = new HashSet<int>();
            if (_p.PlanSkip.TryGetValue(id, out var skipList) && skipList is not null)
                foreach (var k in skipList) dropped.Add(k);
            var picked = new List<JobStep>();
            for (int n = 0; n < doc.Steps.Count; n++)
            {
                if (dropped.Contains(n)) continue;
                picked.Add(new JobStep { Step = doc.Steps[n], No = n + 1 });
            }
            if (picked.Count == 0)
            {
                Warn($"剧情 {id} 的节点全被取消，跳过");
                continue;
            }
            jobs.Add(new ClassicJob
            {
                Id = id,
                Name = !string.IsNullOrWhiteSpace(doc.Name) ? doc.Name! : meta.Name,
                Steps = picked,
                Total = doc.Steps.Count,
                Skipped = doc.Steps.Count - picked.Count
            });
        }
        return (jobs, null);
    }

    private async Task<SoloTaskResult<NoData>> RunClassicMode()
    {
        var (jobs, err) = BuildJobs();
        if (jobs.Count == 0)
        {
            Error(err ?? "没有可执行的剧情");
            return SoloTaskResult.Failed("story_invalid", err ?? "没有可执行的剧情");
        }
        int totalNodes = jobs.Sum(j => j.Steps.Count);
        int totalSkipped = jobs.Sum(j => j.Skipped);
        if (_p.MaxSteps > 0) Info($"总步数上限 {_p.MaxSteps}（设置里可改）");
        Info($"执行计划：{jobs.Count} 条剧情 / {totalNodes} 个节点" +
             (totalSkipped > 0 ? $"（已跳过 {totalSkipped}）" : ""));
        Info($"参数：位移 {_p.MoveMode}，传送 {(_p.AllowTeleport ? "开" : "关")}，" +
             $"到位半径 {_p.ArriveRadius} 米，重试 {_p.Retry} 次" + (_p.DryRun ? "，仅试算" : ""));

        Preflight(jobs);
        if (_p.PreflightOnly)
        {
            Info("");
            Info("===== 只预检，未执行 =====");
            return SoloTaskResult.Success("仅预检完成");
        }

        int doneJobs = 0, doneSteps = 0, failedSteps = 0;
        bool limited = _p.MaxSteps > 0;
        int quota = _p.MaxSteps;
        var runStart = DateTime.UtcNow;
        bool stopAll = false;
        for (int j = 0; j < jobs.Count && !stopAll; j++)
        {
            var job = jobs[j];
            Info("");
            Info($"──── {j + 1}/{jobs.Count}  {job.Name}（{job.Total} 节点" +
                 (job.Skipped > 0 ? $"，跳过 {job.Skipped}" : "") +
                 $" → 执行 {job.Steps.Count}）────");
            int jobFail = 0, jobUnverified = 0;
            for (int k = 0; k < job.Steps.Count; k++)
            {
                if (limited && quota <= 0) { Warn("已达到总步数上限，停止"); stopAll = true; break; }
                if (limited) quota--;
                var item = job.Steps[k];
                var step = item.Step;
                var type = string.IsNullOrEmpty(step.Type) ? "move" : step.Type!;
                var label = $"[{item.No}] {(string.IsNullOrWhiteSpace(step.Comment) ? type + " 节点" : step.Comment)}";
                Info("▸ " + $"{k + 1}/{job.Steps.Count} " + label);
                StepResult res;
                try
                {
                    res = type switch
                    {
                        "move" or "teleport" => await RunMove(step, label),
                        "wait" => await RunWait(step, label),
                        "talk" => await RunTalk(step, label),
                        "route" => await RunRoute(step, label),
                        "note" => RunNote(step, label),
                        _ => UnknownStepType(type)
                    };
                }
                catch (OperationCanceledException) { throw; }
                catch (NormalEndException) { throw; }
                catch (Exception e)
                {
                    Error("执行异常：" + e.Message);
                    res = StepResult.Fail("执行异常");
                }
                if (res.Ok)
                {
                    doneSteps++;
                    if (!res.Verified)
                    {
                        jobUnverified++;
                        Warn("· 该节点未能在游戏内校验：" + (string.IsNullOrEmpty(res.Reason) ? "未知" : res.Reason));
                    }
                }
                else
                {
                    failedSteps++; jobFail++;
                    if (step.Optional)
                    {
                        Warn("· 该节点标记为可选，继续：" + res.Reason);
                    }
                    else if (_p.StopOnError)
                    {
                        Error("该节点失败且非可选，停止这条剧情：" + res.Reason);
                        break;
                    }
                    else
                    {
                        Warn("· 该节点失败，按设置继续往下跑：" + res.Reason);
                    }
                }
                await Delay(200);
            }
            if (jobFail == 0 && jobUnverified == 0) doneJobs++;
            Info($"    本条完成：{job.Steps.Count - jobFail}/{job.Steps.Count} 节点" +
                 (jobUnverified > 0 ? $"，其中 {jobUnverified} 个未校验" : ""));
        }

        var sec = (int)Math.Round((DateTime.UtcNow - runStart).TotalSeconds);
        Info("");
        Info($"===== 结束：{doneJobs} 条全通 / {jobs.Count} 条，{doneSteps} 步成功，{failedSteps} 步失败 =====");
        Info($"===== 传送 {_statTp} 次，跑图 {_statWalk} 次，步行 {(_statDist / 1000):F2} km，耗时 " +
             (sec >= 60 ? $"{(sec / 60.0):F1} 分" : sec + " 秒") + " =====");

        if (failedSteps > 0 || doneJobs < jobs.Count)
            return SoloTaskResult.Failed("story_failed", $"{doneJobs}/{jobs.Count} 条剧情全通，{failedSteps} 步失败");
        return SoloTaskResult.Success($"{doneJobs}/{jobs.Count} 条剧情全通");
    }

    private StepResult UnknownStepType(string type)
    {
        Warn("· 未知类型 " + type + "，按失败处理");
        return StepResult.Fail("未知类型");
    }

    // ───────── 主线幕模式 ─────────
    private async Task<StepResult> RunAmberNodeAsync(StoryStep node, string label)
    {
        var cls = !string.IsNullOrEmpty(node.Class) ? node.Class! :
            (!string.IsNullOrEmpty(node.Type) ? node.Type! : "note");
        var comment = !string.IsNullOrWhiteSpace(node.Comment) ? node.Comment! :
            (!string.IsNullOrWhiteSpace(node.Text) ? node.Text! : label);
        if (cls == "talk") return await RunTalk(node, label);
        if (cls == "move" || cls == "teleport")
        {
            bool hasCoord = double.IsFinite(node.X ?? double.NaN) && double.IsFinite(node.Y ?? double.NaN);
            if (!_p.ActRunMove)
            {
                Info("· [目标] " + comment + "（未开启主线幕按坐标跑图）");
                return StepResult.Unverified("未开启按坐标跑图");
            }
            if (hasCoord) return await RunMove(node, label);
            if (!_p.FollowQuestMarker)
            {
                Info("· [目标] " + comment + "（安柏数据无坐标，未执行，需手动完成或补坐标）");
                return StepResult.Unverified("无坐标未跑图");
            }
            if (_p.DryRun)
            {
                Info("· [目标] " + comment + "（缺坐标，试算：将跟随任务黄标指引走过去）");
                return StepResult.Success();
            }
            Info("· [目标] " + comment + " —— 安柏数据缺坐标，跟随任务黄标指引走");
            int timeoutMs = (int)Math.Min(600, Math.Max(30, node.TimeoutSec ?? 120)) * 1000;
            var (guide, guideMsg) = await FollowQuestMarkerAsync(comment, timeoutMs);
            if (guide is QuestGuideResult.Arrived or QuestGuideResult.Dialogue)
            {
                Info("· 跟随任务黄标完成：" + guideMsg);
                return StepResult.Success();
            }
            Error("跟随任务黄标未到达：" + guideMsg);
            return StepResult.Fail("跟随任务黄标未到达：" + guideMsg);
        }
        if (cls == "wait") return await RunWait(node, label);
        if (cls == "fight" || cls == "puzzle")
        {
            Info($"· [{(cls == "fight" ? "战斗" : "解密")}] {comment} → 需你手动处理");
            return StepResult.Unverified("需手动处理");
        }
        Info($"· [{cls}] {comment}");
        return StepResult.Unverified("手动节点");
    }

    // ───────── 单节点模式（独立窗口：章 → 脚本 → 步骤，点哪个跑哪个） ─────────

    private Task<StepResult> RunClassicStepAsync(StoryStep step, string label)
    {
        var type = string.IsNullOrEmpty(step.Type) ? "move" : step.Type!;
        return type switch
        {
            "move" or "teleport" => RunMove(step, label),
            "wait" => RunWait(step, label),
            "talk" => RunTalk(step, label),
            "route" => RunRoute(step, label),
            "note" => Task.FromResult(RunNote(step, label)),
            _ => Task.FromResult(UnknownStepType(type))
        };
    }

    private static void SaveManualWait(string id, int nextStep, int endStep, string label, string reason)
    {
        new StoryNodeProgress
        {
            Story = id, NextStep = nextStep, EndStep = endStep,
            Status = "wait_manual", Label = label, Reason = reason
        }.Save();
    }

    private static void SaveNodeError(string id, int step, int endStep, string label, string reason)
    {
        new StoryNodeProgress
        {
            Story = id, NextStep = step, EndStep = endStep,
            Status = "error", Label = label, Reason = reason
        }.Save();
    }

    private async Task<SoloTaskResult<NoData>> RunNodeMode()
    {
        Info("===== 剧情容器 · 节点执行 =====");
        var id = (_p.NodeId ?? "").Trim();
        if (id.Length == 0)
        {
            return SoloTaskResult.Failed("story_invalid", "没有指定要执行的脚本或节点");
        }

        List<StoryStep>? steps = null;
        var amber = false;
        var title = id;
        var index = StoryContainerCatalog.ReadIndex();
        if (index.TryGetValue(id, out var entry))
        {
            var doc = StoryDocument.Load("story/" + entry.File);
            if (doc is not null)
            {
                steps = doc.Steps;
                title = string.IsNullOrWhiteSpace(doc.Name) ? entry.Name : doc.Name!;
            }
        }

        if (steps is null)
        {
            var act = ActFile.Load("story/amber/" + id + ".json", id);
            if (act is not null)
            {
                steps = act.Steps;
                amber = true;
                title = string.IsNullOrWhiteSpace(act.Name) ? id : act.Name!;
            }
        }

        if (steps is null || steps.Count == 0)
        {
            return SoloTaskResult.Failed("story_invalid", "找不到脚本或没有可执行节点：" + id);
        }

        var start = Math.Max(0, _p.NodeStart);
        var end = _p.NodeEnd >= 0 ? Math.Min(_p.NodeEnd, steps.Count - 1) : steps.Count - 1;
        if (start >= steps.Count || start > end)
        {
            Info("该节点已手动完成，没有后续节点");
            StoryNodeProgress.Clear();
            return SoloTaskResult.Success("节点已完成");
        }

        Info($"目标：{title}（{id}）· 节点 {start + 1}–{end + 1}/{steps.Count} · {(amber ? "安柏主线" : "剧情脚本")}");
        var done = 0;
        var total = end - start + 1;

        for (var i = start; i <= end; i++)
        {
            var node = steps[i];
            var cls = StoryStepClassifier.ClassOf(node);
            var comment = StoryStepClassifier.CommentOf(node);
            var label = $"[{i + 1}/{steps.Count}] {comment}";
            var typeLabel = StoryStepClassifier.TypeLabel(node);
            var isMove = cls is "move" or "teleport";

            if (amber && isMove && !_p.ActRunMove)
            {
                Info($"⏸ {label} —— 未开启「主线按坐标跑图」，请手动完成后点「我已完成，继续」");
                SaveManualWait(id, i + 1, end, label, "未开启主线按坐标跑图");
                return SoloTaskResult.Unverified("等待手动完成：" + comment);
            }

            if (amber && isMove && !(double.IsFinite(node.X ?? double.NaN) && double.IsFinite(node.Y ?? double.NaN))
                && !_p.FollowQuestMarker)
            {
                Info($"⏸ {label} —— 缺坐标且未开启跟随任务黄标，请手动完成后点「我已完成，继续」");
                SaveManualWait(id, i + 1, end, label, "缺坐标且未开启跟随黄标");
                return SoloTaskResult.Unverified("等待手动完成：" + comment);
            }

            if (StoryStepClassifier.IsAlwaysManual(node))
            {
                Info($"⏸ {label} [{typeLabel}] —— 请在游戏里手动完成，完成后点「我已完成，继续」");
                SaveManualWait(id, i + 1, end, label, typeLabel);
                return SoloTaskResult.Unverified("等待手动完成：" + comment);
            }

            Info("▸ " + label + $" [{typeLabel}]");
            StepResult res;
            try
            {
                res = amber ? await RunAmberNodeAsync(node, label) : await RunClassicStepAsync(node, label);
            }
            catch (OperationCanceledException) { throw; }
            catch (NormalEndException) { throw; }
            catch (Exception e)
            {
                Error("节点异常：" + e.Message);
                res = StepResult.Fail("节点异常：" + e.Message);
            }

            if (!res.Ok)
            {
                // 安柏缺坐标的移动节点跟随黄标未到达：按现有主线幕的语义挂起等用户手动完成
                if (amber && isMove)
                {
                    Info($"⏸ {label} —— {res.Reason}，请手动完成后点「我已完成，继续」");
                    SaveManualWait(id, i + 1, end, label, res.Reason);
                    return SoloTaskResult.Unverified("等待手动完成：" + comment);
                }

                if (node.Optional)
                {
                    Warn("· 该节点标记为可选，跳过失败：" + res.Reason);
                    continue;
                }

                SaveNodeError(id, i, end, label, res.Reason);
                Error($"✗ 节点失败：{comment} —— {res.Reason}");
                return SoloTaskResult.Failed("story_failed", $"{comment} 执行失败：{res.Reason}");
            }

            if (!res.Verified)
            {
                Warn("· 节点已执行但未能在游戏内校验：" +
                     (string.IsNullOrEmpty(res.Reason) ? "未验证" : res.Reason));
            }

            done++;
            await Delay(200);
        }

        StoryNodeProgress.Clear();
        Info($"===== 节点执行结束：{done}/{total} 完成 =====");
        return done == total
            ? SoloTaskResult.Success($"节点完成：{title}")
            : SoloTaskResult.Unverified($"部分完成：{done}/{total}");
    }

    private sealed class ActRunResult
    {
        public string Status { get; set; } = "error";
        public int NextNode { get; set; }
    }

    private async Task<ActRunResult> RunOneAct(string actId, int startNode, AmberProgress progress)
    {
        var story = ActFile.Load("story/amber/" + actId + ".json", actId);
        if (story is null)
        {
            Error("幕文件读取失败：story/amber/" + actId + ".json");
            return new ActRunResult { Status = "error", NextNode = startNode };
        }
        var steps = story.Steps;
        Info($"──── 幕 {actId} · {story.Name ?? ""}（{steps.Count} 节点）────");
        string trackerBefore = TrackerKey(ReadTracker());
        var unverified = new List<string>();

        for (int i = startNode; i < steps.Count; i++)
        {
            var node = steps[i];
            var label = $"[{i + 1}/{steps.Count}] {(!string.IsNullOrWhiteSpace(node.Comment) ? node.Comment : (node.Class ?? "节点"))}";
            bool isHold = node.IsHoldNode || node.Class is "fight" or "puzzle";
            if (isHold)
            {
                Info("▸ " + label + " —— 检测到" + (node.Class == "fight" ? "战斗" : "解密") + "环节，挂起");
                Info("  ⏸ 请手动完成，然后回页面点「继续下一幕」，再运行");
                progress.Current = actId;
                progress.Node = i;
                progress.Status = "suspend";
                progress.Save();
                return new ActRunResult { Status = "suspend", NextNode = i };
            }
            Info("▸ " + label);
            // 安柏数据缺坐标 / 没开按坐标跑图：不能假装跳过「前往某处」继续跑后面的节点，
            // 当成手动挂起点，等玩家自己走过去后点「继续下一幕」。避免整幕瞬间结束。
            var nodeCls = !string.IsNullOrEmpty(node.Class) ? node.Class!
                : (!string.IsNullOrEmpty(node.Type) ? node.Type! : "note");
            bool nodeMissingCoordMove = false;
            string nodeComment = "";
            if (nodeCls is "move" or "teleport")
            {
                bool hasCoord = double.IsFinite(node.X ?? double.NaN) && double.IsFinite(node.Y ?? double.NaN);
                nodeComment = !string.IsNullOrWhiteSpace(node.Comment) ? node.Comment!
                    : (!string.IsNullOrWhiteSpace(node.Text) ? node.Text! : label);
                if (!_p.ActRunMove)
                {
                    Info($"⏸ {nodeComment} —— 未开启主线幕按坐标跑图，挂起等你手动完成后点「继续下一幕」");
                    progress.Current = actId;
                    progress.Node = i;
                    progress.Status = "suspend";
                    progress.Save();
                    return new ActRunResult { Status = "suspend", NextNode = i };
                }
                if (!hasCoord)
                {
                    if (!_p.FollowQuestMarker)
                    {
                        Info($"⏸ {nodeComment} —— 安柏数据缺该步坐标，且未开启跟随任务黄标指引，挂起等你手动完成后点「继续下一幕」");
                        progress.Current = actId;
                        progress.Node = i;
                        progress.Status = "suspend";
                        progress.Save();
                        return new ActRunResult { Status = "suspend", NextNode = i };
                    }
                    nodeMissingCoordMove = true;
                }
            }
            StepResult res;
            try { res = await RunAmberNodeAsync(node, label); }
            catch (OperationCanceledException) { throw; }
            catch (NormalEndException) { throw; }
            catch (Exception e)
            {
                Error("节点异常：" + e.Message);
                res = StepResult.Fail("节点异常");
            }
            if (!res.Ok)
            {
                if (nodeMissingCoordMove)
                {
                    var failMsg = string.IsNullOrEmpty(res.Reason) ? "未知原因" : res.Reason;
                    Info($"⏸ {nodeComment} —— {failMsg}，挂起等你手动完成后点「继续下一幕」");
                    progress.Current = actId;
                    progress.Node = i;
                    progress.Status = "suspend";
                    progress.LastError = failMsg;
                    progress.Save();
                    return new ActRunResult { Status = "suspend", NextNode = i };
                }
                if (!node.Optional)
                {
                    Error("节点失败，本幕暂停（可回页面重试）：" + (string.IsNullOrEmpty(res.Reason) ? "未知原因" : res.Reason));
                    progress.Current = actId;
                    progress.Node = i;
                    progress.Status = "error";
                    progress.LastError = string.IsNullOrEmpty(res.Reason) ? "未知原因" : res.Reason;
                    progress.Save();
                    return new ActRunResult { Status = "error", NextNode = i };
                }
                Warn("· 该节点标记为可选，跳过");
            }
            else if (!res.Verified)
            {
                unverified.Add(label + "：" + (string.IsNullOrEmpty(res.Reason) ? "未验证" : res.Reason));
            }
            else
            {
                progress.LastError = null;
            }
            await Delay(200);
        }

        if (unverified.Count > 0)
        {
            Info($"! 本幕节点已走完，但有 {unverified.Count} 个节点未能在游戏内验证：");
            for (int u = 0; u < unverified.Count && u < 5; u++) Info("    · " + unverified[u]);
            if (unverified.Count > 5) Info($"    · 其余 {unverified.Count - 5} 个略");
            Info("  ⏸ 先别切下一幕：请确认游戏内当前幕已完成，再回页面点「继续下一幕」");
            progress.Current = actId;
            progress.Node = steps.Count;
            progress.Status = "verify";
            progress.Save();
            return new ActRunResult { Status = "verify", NextNode = steps.Count };
        }

        string trackerAfter = TrackerKey(ReadTracker());
        if (trackerBefore.Length > 0 && trackerAfter.Length > 0 && trackerBefore == trackerAfter)
        {
            Warn($"所有节点已执行，但任务追踪文本与开始前相同：「{(trackerAfter.Length > 40 ? trackerAfter[..40] : trackerAfter)}」");
            Info("  ⏸ 可能剧情仍未推进，停在当前幕等待确认");
            progress.Current = actId;
            progress.Node = steps.Count;
            progress.Status = "verify";
            progress.Save();
            return new ActRunResult { Status = "verify", NextNode = steps.Count };
        }

        Info($"  ✓ 幕 {actId} 完成（节点与任务追踪校验通过）");
        return new ActRunResult { Status = "act_done", NextNode = steps.Count };
    }

    private async Task<SoloTaskResult<NoData>> RunActMode()
    {
        Info("===== 主线幕模式 =====");
        var plan = _p.ActPlan.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
        if (plan.Count == 0)
        {
            Error("act_plan 是空的：先在页面勾选要跑的「任务 → 幕」");
            return SoloTaskResult.Failed("story_invalid", "没有勾选任何主线幕");
        }
        var progress = AmberProgress.Load();
        if (_p.ActReset)
        {
            Info("act_reset=1，清空进度，从头开始");
            progress = new AmberProgress();
        }

        // 未勾选进本次计划的旧挂起/待确认幕不要挡住「开始运行」；按本次勾选重新开始
        if (!_p.ActContinue && !string.IsNullOrEmpty(progress.Current) && !progress.Done.Contains(progress.Current) &&
            progress.Status is "suspend" or "verify" or "error" && !plan.Contains(progress.Current))
        {
            Info($"上一幕 {progress.Current}（{progress.Status}）不在本次勾选的幕里，忽略它，从本次勾选的幕开始");
            progress.Current = null;
            progress.Node = 0;
            progress.Status = "running";
            progress.ResumeAfterHold = null;
            progress.Save();
        }

        if (!_p.ActContinue && !string.IsNullOrEmpty(progress.Current) && !progress.Done.Contains(progress.Current) &&
            progress.Status is "suspend" or "verify" or "error" && plan.Contains(progress.Current))
        {
            if (progress.Status == "suspend")
                Info("上一幕 " + progress.Current + " 仍在挂起等待手动完成，请完成后点「继续下一幕」");
            else if (progress.Status == "verify")
                Info("上一幕 " + progress.Current + " 等待确认完成：确认游戏内剧情已结束后点「继续下一幕」");
            else
                Info("上一幕 " + progress.Current + " 上一次执行失败，请处理后点「继续下一幕」重试");
            return SoloTaskResult.Unverified("主线幕等待继续");
        }

        if (_p.ActContinue && progress.Status == "verify")
        {
            Info("收到「继续」信号，确认 " + progress.Current + " 已完成，记为完成并进入下一幕");
            if (!string.IsNullOrEmpty(progress.Current) && !progress.Done.Contains(progress.Current))
                progress.Done.Add(progress.Current);
            progress.Current = null;
            progress.Node = 0;
            progress.Status = "running";
            progress.ResumeAfterHold = null;
            progress.Save();
        }
        if (_p.ActContinue && progress.Status == "suspend")
        {
            Info("收到「继续」信号，从挂起点之后接着跑");
            progress.Status = "running";
            progress.ResumeAfterHold = progress.Current;
        }
        else if (_p.ActContinue && progress.Status == "error")
        {
            Info("收到「继续」信号，从失败节点重新尝试");
            progress.Status = "running";
        }

        int runs = 0;
        bool anyError = false;
        while (runs++ < 50)
        {
            string? actId = null;
            if (progress.Status == "running" && !string.IsNullOrEmpty(progress.Current) &&
                plan.Contains(progress.Current) && !progress.Done.Contains(progress.Current))
                actId = progress.Current;
            if (actId is null)
            {
                foreach (var id in plan)
                {
                    if (!progress.Done.Contains(id)) { actId = id; break; }
                }
            }
            if (actId is null)
            {
                int skippedDone = plan.Count(id => progress.Done.Contains(id));
                if (skippedDone > 0)
                    Info($"勾选的幕都在进度里已标记完成（{skippedDone}/{plan.Count}）；要重跑请先点「清空主线进度」");
                Info("===== act_plan 里所有幕都跑完了 =====");
                progress.Status = "done";
                progress.Current = null;
                progress.Save();
                break;
            }
            int startNode = progress.Current == actId && progress.Status == "running" ? progress.Node : 0;
            if (progress.ResumeAfterHold == actId)
            {
                startNode = progress.Node + 1;
                progress.ResumeAfterHold = null;
            }
            var res = await RunOneAct(actId, startNode, progress);
            if (res.Status == "act_done")
            {
                if (!progress.Done.Contains(actId)) progress.Done.Add(actId);
                progress.Current = null;
                progress.Node = 0;
                progress.Status = "running";
                progress.Save();
                continue;
            }
            if (res.Status == "suspend")
            {
                Info($"⏸ 已挂起于 {actId} 第 {res.NextNode + 1} 节点。进度已保存。");
                break;
            }
            if (res.Status == "verify")
            {
                Info($"⏸ {actId} 停在待确认状态，未记为完成。完成后点「继续下一幕」。");
                break;
            }
            anyError = true;
            Info("■ 本幕出错停下。进度已保存。");
            break;
        }
        Info($"本次运行结束：已完成 {progress.Done.Count}/{plan.Count} 幕");
        if (anyError)
            return SoloTaskResult.Failed("story_failed", $"主线幕 {progress.Current} 执行失败：{progress.LastError ?? "未知原因"}");
        if (progress.Status == "done") return SoloTaskResult.Success("主线幕全部完成");
        if (progress.Status == "suspend") return SoloTaskResult.Unverified("已挂起，等待手动完成战斗/解密后点继续下一幕");
        if (progress.Status == "verify") return SoloTaskResult.Unverified("待在页面确认本幕完成并点继续下一幕");
        return SoloTaskResult.Unverified("本次运行结束");
    }

    /// <summary>任务模式下实时触发器默认关闭，对话不会自己推进；运行期间临时租用自动剧情（跳对话+优先第一个选项）。</summary>
    private IDisposable? EnableAutoSkip()
    {
        if (_p.DryRun) return null;
        try
        {
            var cfg = new AutoSkipConfig
            {
                Enabled = true,
                QuicklySkipConversationsEnabled = true,
                ClickChatOption = "优先选择第一个选项",
                AutoGetDailyRewardsEnabled = false,
                AutoReExploreEnabled = false
            };
            var lease = TaskTriggerDispatcher.Instance().AddTrigger("AutoSkip", cfg);
            if (lease is null) Warn("自动剧情触发器不可用，对话不会自动跳过");
            return lease;
        }
        catch (Exception e)
        {
            Warn("启用自动剧情失败：" + e.Message);
            return null;
        }
    }

    public async Task<SoloTaskResult<NoData>> RunAsync()
    {
        Info("===== 剧情容器启动 =====");
        Info($"宿主能力：传送 ✓ / 跑图 ✓ / 定位 ✓ / OCR {(_ocr is not null ? "✓" : "✗")} / 任务追踪 {(_quest is not null ? "✓" : "✗")}");
        using var autoSkipLease = EnableAutoSkip();
        try
        {
            if (string.Equals(_p.Mode, "node", StringComparison.OrdinalIgnoreCase))
                return await RunNodeMode();
            if (string.Equals(_p.Mode, "act", StringComparison.OrdinalIgnoreCase))
                return await RunActMode();
            return await RunClassicMode();
        }
        catch (OperationCanceledException) { throw; }
        catch (NormalEndException) { throw; }
        catch (Exception e)
        {
            Error("运行异常：" + e.Message);
            return SoloTaskResult.Failed("story_error", e.Message);
        }
    }
}
