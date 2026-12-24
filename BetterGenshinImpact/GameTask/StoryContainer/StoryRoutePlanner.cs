using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BetterGenshinImpact.GameTask.StoryContainer;

/// <summary>规划输出的路网点（路网坐标，世界坐标 = OX - X, OY - Y）。</summary>
public sealed class RoutePoint
{
    public double X { get; set; }
    public double Y { get; set; }
    public byte Mode { get; set; }
}

public sealed class MovePlan
{
    public bool Ok { get; set; }
    public string? Reason { get; set; }
    public string? Warning { get; set; }
    public string Mode { get; set; } = "walk";
    public double AnchorX { get; set; }
    public double AnchorY { get; set; }
    public int AnchorNode { get; set; } = -1;
    public int TargetNode { get; set; } = -1;
    public bool Degraded { get; set; }
    public bool Near { get; set; }
    public bool Approximate { get; set; }
    public double WalkDist { get; set; }
    public double OffNet { get; set; }
    public List<RoutePoint> Path { get; set; } = [];
    public string? MoveModeOverride { get; set; }
}

internal sealed class RouteSearchResult
{
    public bool Ok { get; set; }
    public int Found { get; set; } = -1;
    public double Cost { get; set; } = double.PositiveInfinity;
    public int[] Prev { get; set; } = [];
    public byte[] PrevMode { get; set; } = [];
}

internal sealed class RouteOptions
{
    public bool AllowSwim { get; init; }
    public bool AllowFly { get; init; }
    public bool AllowClimb { get; init; }
    public double MaxWalkEdge { get; init; } = 100;
    public byte[]? StuckMask { get; init; }
    public bool AllowBlocked { get; init; }
}

/// <summary>
/// 提瓦特路网与安全规划器（由剧情容器 JS 版 v1.4 移植为原生实现）。
/// 边类型：0 walk / 1 run / 2 dash / 3 jump / 4 climb / 5 fly / 6 swim / 7 teleport_walk。
/// </summary>
public sealed class StoryRoutePlanner
{
    public const double OX = 11784.0;
    public const double OY = 9726.0;
    public const double SnapR = 80;
    public const double MaxAnchorR = 5000;
    public const double MaxWalkR = 3500;
    private const double NearWalkR = 400;
    private const double CellSize = 50;

    public const byte ModeWalk = 0;
    public const byte ModeRun = 1;
    public const byte ModeDash = 2;
    public const byte ModeJump = 3;
    public const byte ModeClimb = 4;
    public const byte ModeFly = 5;
    public const byte ModeSwim = 6;
    public const byte ModeTeleportWalk = 7;

    private int _n;
    private double[] _xs = [];
    private double[] _ys = [];
    private int[] _start = [];
    private int[] _to = [];
    private float[] _w = [];
    private byte[] _md = [];
    private bool[] _isAnchor = [];
    private bool[] _waterNode = [];
    private readonly Dictionary<long, List<int>> _grid = [];
    private readonly StoryContainerParam _param;
    private readonly List<StuckPoint> _stuck = [];
    private readonly bool _rememberStuck;
    private bool _loaded;

    public int LastStuckMaskCount { get; private set; }

    public StoryRoutePlanner(StoryContainerParam param)
    {
        _param = param;
        _rememberStuck = param.RememberStuck;
        LoadStuck();
    }

    public bool IsLoaded => _loaded;

    public void Load()
    {
        if (_loaded) return;
        var text = StoryContainerPaths.ReadText("routenet.json");
        if (text is null) throw new InvalidOperationException("找不到 Assets/StoryContainer/routenet.json");
        using var jd = JsonDocument.Parse(text, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        });
        var root = jd.RootElement;
        var xsEl = root.GetProperty("xs");
        var ysEl = root.GetProperty("ys");
        var esEl = root.GetProperty("es");
        int n = xsEl.GetArrayLength();
        int m = esEl.GetArrayLength() / 3;
        _n = n;
        _xs = new double[n];
        _ys = new double[n];
        int i = 0;
        foreach (var v in xsEl.EnumerateArray()) _xs[i++] = v.GetDouble();
        i = 0;
        foreach (var v in ysEl.EnumerateArray()) _ys[i++] = v.GetDouble();

        int[] edgesA = new int[m];
        int[] edgesB = new int[m];
        byte[] edgesMode = new byte[m];
        _start = new int[n + 1];
        int k = 0;
        foreach (var v in esEl.EnumerateArray())
        {
            int idx = k / 3;
            if (k % 3 == 0) edgesA[idx] = v.GetInt32();
            else if (k % 3 == 1) edgesB[idx] = v.GetInt32();
            else edgesMode[idx] = (byte)v.GetInt32();
            k++;
        }
        for (int e = 0; e < m; e++)
        {
            _start[edgesA[e] + 1]++;
            _start[edgesB[e] + 1]++;
        }
        for (int q = 0; q < n; q++) _start[q + 1] += _start[q];
        int total = _start[n];
        _to = new int[total];
        _w = new float[total];
        _md = new byte[total];
        int[] fill = new int[n];
        for (int q = 0; q < n; q++) fill[q] = _start[q];
        for (int e = 0; e < m; e++)
        {
            int a = edgesA[e], b = edgesB[e];
            double d = Math.Sqrt(Math.Pow(_xs[a] - _xs[b], 2) + Math.Pow(_ys[a] - _ys[b], 2));
            int p1 = fill[a]++; _to[p1] = b; _w[p1] = (float)d; _md[p1] = edgesMode[e];
            int p2 = fill[b]++; _to[p2] = a; _w[p2] = (float)d; _md[p2] = edgesMode[e];
        }

        _isAnchor = new bool[n];
        if (root.TryGetProperty("an", out var anEl) && anEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var v in anEl.EnumerateArray())
            {
                int id = v.GetInt32();
                if (id >= 0 && id < n) _isAnchor[id] = true;
            }
        }
        _waterNode = new bool[n];
        for (int e = 0; e < m; e++)
        {
            if (edgesMode[e] == ModeSwim)
            {
                _waterNode[edgesA[e]] = true;
                _waterNode[edgesB[e]] = true;
            }
        }
        for (int q = 0; q < n; q++)
        {
            int cx = (int)(_xs[q] / CellSize), cy = (int)(_ys[q] / CellSize);
            long key = GridKey(cx, cy);
            if (!_grid.TryGetValue(key, out var list)) { list = []; _grid[key] = list; }
            list.Add(q);
        }
        _loaded = true;
    }

    private static long GridKey(int cx, int cy) => ((long)cx << 32) ^ (uint)cy;

    public double NetX(double worldX) => OX - worldX;
    public double NetY(double worldY) => OY - worldY;
    public double WorldX(double netX) => OX - netX;
    public double WorldY(double netY) => OY - netY;
    public double NodeWorldX(int node) => node >= 0 && node < _n ? OX - _xs[node] : 0;
    public double NodeWorldY(int node) => node >= 0 && node < _n ? OY - _ys[node] : 0;

    public int NearestNode(double netX, double netY, double maxR)
    {
        if (!_loaded) return -1;
        int cx = (int)(netX / CellSize), cy = (int)(netY / CellSize);
        int r = (int)Math.Ceiling(maxR / CellSize);
        double bestD = maxR * maxR;
        int best = -1;
        for (int dx = -r; dx <= r; dx++)
        {
            for (int dy = -r; dy <= r; dy++)
            {
                if (!_grid.TryGetValue(GridKey(cx + dx, cy + dy), out var list)) continue;
                foreach (int id in list)
                {
                    double ddx = _xs[id] - netX, ddy = _ys[id] - netY;
                    double d2 = ddx * ddx + ddy * ddy;
                    if (d2 < bestD) { bestD = d2; best = id; }
                }
            }
        }
        return best;
    }

    public bool IsWaterNode(int node) => node >= 0 && node < _n && _waterNode[node];

    private bool IsModeBlocked(byte mode)
    {
        if (mode == ModeSwim && !_param.AllowSwim) return true;
        if (mode == ModeFly && !_param.AllowFly) return true;
        if (mode == ModeClimb && !_param.AllowClimb) return true;
        return false;
    }

    private string DescribeBlockedModes(IEnumerable<byte> modes)
    {
        var seen = new HashSet<string>();
        var names = new List<string>();
        foreach (var m in modes)
        {
            if (!IsModeBlocked(m)) continue;
            var name = m == ModeSwim ? "游泳" : m == ModeFly ? "飞行" : m == ModeClimb ? "攀爬" : m.ToString();
            if (seen.Add(name)) names.Add(name);
        }
        return string.Join("/", names);
    }

    // ───────── 卡死点记忆 ─────────
    private void LoadStuck()
    {
        try
        {
            if (!File.Exists(StoryContainerPaths.StuckFile)) return;
            var file = JsonSerializer.Deserialize<StuckPointFile>(File.ReadAllText(StoryContainerPaths.StuckFile));
            if (file?.Points is null) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var p in file.Points)
            {
                if (_stuck.Count >= 100) break;
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Y)) continue;
                if (p.Updated > 0 && now - p.Updated > 30L * 24 * 3600 * 1000) continue;
                if (p.R < 4) p.R = Math.Max(4, _param.StuckRadius);
                if (p.Count <= 0) p.Count = 1;
                _stuck.Add(p);
            }
        }
        catch { }
    }

    private void SaveStuck()
    {
        if (!_rememberStuck) return;
        try
        {
            StoryContainerPaths.EnsureUserDir();
            var file = new StuckPointFile { Points = _stuck };
            File.WriteAllText(StoryContainerPaths.StuckFile, JsonSerializer.Serialize(file,
                new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    /// <summary>记录一个卡死点；返回给日志用的提示，未记录时返回 null。</summary>
    public string? AddStuckPoint(double x, double y, string reason)
    {
        if (!_rememberStuck || !double.IsFinite(x) || !double.IsFinite(y)) return null;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var sp in _stuck)
        {
            double dx = sp.X - x, dy = sp.Y - y;
            if (Math.Sqrt(dx * dx + dy * dy) <= 12)
            {
                sp.X = Math.Round(x, 2);
                sp.Y = Math.Round(y, 2);
                sp.Count++;
                sp.Updated = now;
                SaveStuck();
                return $"卡死点 ({Math.Round(x)}, {Math.Round(y)}) 已记录（第 {sp.Count} 次" +
                       (string.IsNullOrEmpty(reason) ? "" : "，" + reason) + "），后续规划会绕开";
            }
        }
        _stuck.Add(new StuckPoint
        {
            X = Math.Round(x, 2),
            Y = Math.Round(y, 2),
            R = Math.Max(4, _param.StuckRadius),
            Count = 1,
            Updated = now
        });
        if (_stuck.Count > 100) _stuck.RemoveAt(0);
        SaveStuck();
        return $"已记录卡死点 ({Math.Round(x)}, {Math.Round(y)})" +
               (string.IsNullOrEmpty(reason) ? "" : "：" + reason) + "，后续规划会尽量绕开";
    }

    private byte[]? BuildStuckMask(double tx, double ty)
    {
        LastStuckMaskCount = 0;
        if (!_rememberStuck || !_loaded || _stuck.Count == 0) return null;
        var mask = new byte[_n];
        int cnt = 0;
        foreach (var sp in _stuck)
        {
            double r = sp.R > 0 ? sp.R : Math.Max(4, _param.StuckRadius);
            if (double.IsFinite(tx) && double.IsFinite(ty))
            {
                double ddx = sp.X - tx, ddy = sp.Y - ty;
                if (Math.Sqrt(ddx * ddx + ddy * ddy) <= r + 30) continue;
            }
            double nx = NetX(sp.X), ny = NetY(sp.Y);
            int cx = (int)(nx / CellSize), cy = (int)(ny / CellSize);
            int rr = (int)Math.Ceiling(r / CellSize) + 1;
            for (int dx = -rr; dx <= rr; dx++)
            {
                for (int dy = -rr; dy <= rr; dy++)
                {
                    if (!_grid.TryGetValue(GridKey(cx + dx, cy + dy), out var list)) continue;
                    foreach (int id in list)
                    {
                        if (mask[id] != 0) continue;
                        double ddx = WorldX(_xs[id]) - sp.X, ddy = WorldY(_ys[id]) - sp.Y;
                        if (Math.Sqrt(ddx * ddx + ddy * ddy) <= r) { mask[id] = 1; cnt++; }
                    }
                }
            }
        }
        LastStuckMaskCount = cnt;
        return cnt > 0 ? mask : null;
    }

    // ───────── Dijkstra ─────────
    private RouteSearchResult SearchNearestAnchor(int target, double maxR, RouteOptions o)
    {
        var dist = new double[_n];
        Array.Fill(dist, double.PositiveInfinity);
        var prev = new int[_n];
        Array.Fill(prev, -1);
        var pm = new byte[_n];
        var done = new bool[_n];
        var pq = new PriorityQueue<int, double>();
        dist[target] = 0;
        pq.Enqueue(target, 0);
        int found = -1;
        while (pq.TryDequeue(out int u, out double d))
        {
            if (done[u]) continue;
            done[u] = true;
            if (d > maxR) break;
            if (_isAnchor[u] && !(o.StuckMask is not null && o.StuckMask[u] != 0 && u != target))
            {
                found = u;
                break;
            }
            for (int i = _start[u]; i < _start[u + 1]; i++)
            {
                int v = _to[i];
                if (done[v]) continue;
                float ew = _w[i];
                byte m = _md[i];
                if (ew > o.MaxWalkEdge) continue;
                if (!o.AllowBlocked && IsModeBlocked(m)) continue;
                if (o.StuckMask is not null && o.StuckMask[v] != 0 && v != target) continue;
                double nd = d + ew;
                if (nd < dist[v]) { dist[v] = nd; prev[v] = u; pm[v] = m; pq.Enqueue(v, nd); }
            }
        }
        return new RouteSearchResult
        {
            Ok = found >= 0,
            Found = found,
            Cost = found >= 0 ? dist[found] : double.PositiveInfinity,
            Prev = prev,
            PrevMode = pm
        };
    }

    private RouteSearchResult SearchPath(int fromNode, int toNode, double maxR, RouteOptions o)
    {
        var dist = new double[_n];
        Array.Fill(dist, double.PositiveInfinity);
        var prev = new int[_n];
        Array.Fill(prev, -1);
        var pm = new byte[_n];
        var done = new bool[_n];
        var pq = new PriorityQueue<int, double>();
        dist[fromNode] = 0;
        pq.Enqueue(fromNode, 0);
        while (pq.TryDequeue(out int u, out double d))
        {
            if (done[u]) continue;
            done[u] = true;
            if (u == toNode)
                return new RouteSearchResult { Ok = true, Cost = d, Prev = prev, PrevMode = pm };
            if (d > maxR) break;
            for (int i = _start[u]; i < _start[u + 1]; i++)
            {
                int v = _to[i];
                if (done[v]) continue;
                float ew = _w[i];
                byte m = _md[i];
                if (ew > o.MaxWalkEdge) continue;
                if (!o.AllowBlocked && IsModeBlocked(m)) continue;
                if (o.StuckMask is not null && o.StuckMask[v] != 0 && v != toNode) continue;
                double nd = d + ew;
                if (nd < dist[v]) { dist[v] = nd; prev[v] = u; pm[v] = m; pq.Enqueue(v, nd); }
            }
        }
        return new RouteSearchResult { Ok = false, Prev = prev, PrevMode = pm };
    }

    private List<int> WalkToTarget(int start, int target, int[] prev)
    {
        var pts = new List<int>();
        int cur = start, guard = 0;
        while (cur != -1 && guard++ < 300000)
        {
            pts.Add(cur);
            if (cur == target) break;
            cur = prev[cur];
        }
        return pts;
    }

    private static List<int> TraceBack(int from, int to, int[] prev)
    {
        var pts = new List<int>();
        int cur = to, guard = 0;
        while (cur != -1 && guard++ < 300000)
        {
            pts.Add(cur);
            if (cur == from) break;
            cur = prev[cur];
        }
        pts.Reverse();
        return pts;
    }

    private static List<byte> ModesAlongTrace(int from, int to, int[] prev, byte[] pm)
    {
        var modes = new List<byte>();
        int cur = to, guard = 0;
        while (cur != -1 && cur != from && guard++ < 300000)
        {
            modes.Add(pm[cur]);
            cur = prev[cur];
        }
        modes.Reverse();
        return modes;
    }

    private static List<byte> ModesAlongWalk(IReadOnlyList<int> ids, byte[] pm)
    {
        var modes = new List<byte>();
        for (int i = 0; i < ids.Count - 1; i++) modes.Add(pm[ids[i]]);
        return modes;
    }

    private sealed class PathSafeResult
    {
        public bool Ok { get; set; }
        public string? Reason { get; set; }
        public double Cost { get; set; }
        public List<int> Ids { get; set; } = [];
        public List<byte> Modes { get; set; } = [];
    }

    private PathSafeResult SearchPathSafe(int fromNode, int toNode, double maxR, byte[]? stuckMask)
    {
        var r = SearchPath(fromNode, toNode, maxR, new RouteOptions
        {
            AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
            MaxWalkEdge = _param.MaxWalkEdge, StuckMask = stuckMask
        });
        bool warnedFallback = false;
        if (!r.Ok && stuckMask is not null)
        {
            r = SearchPath(fromNode, toNode, maxR, new RouteOptions
            {
                AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                MaxWalkEdge = _param.MaxWalkEdge
            });
            warnedFallback = r.Ok;
        }
        if (!r.Ok)
        {
            var diag = SearchPath(fromNode, toNode, maxR, new RouteOptions
            {
                AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                MaxWalkEdge = _param.MaxWalkEdge, AllowBlocked = true
            });
            if (diag.Ok)
            {
                var bn = DescribeBlockedModes(ModesAlongTrace(fromNode, toNode, diag.Prev, diag.PrevMode));
                if (bn.Length > 0)
                {
                    return new PathSafeResult
                    {
                        Ok = false,
                        Reason = $"到目标必须经过禁止的{bn}路段（安全策略已拦截，可在运行选项里放行）"
                    };
                }
            }
            return new PathSafeResult { Ok = false, Reason = "路网里当前位置到目标不连通（或超过步行上限）" };
        }
        return new PathSafeResult
        {
            Ok = true,
            Cost = r.Cost,
            Ids = TraceBack(fromNode, toNode, r.Prev),
            Modes = ModesAlongTrace(fromNode, toNode, r.Prev, r.PrevMode),
            Reason = warnedFallback ? "避开卡死点后没有别的路，只能穿过卡死点区域" : null
        };
    }

    // 保留原始路网节点、按最大间距补点，不做 RDP 抽稀（避免直线弦跨崖/过水）。
    private List<RoutePoint> PreparePath(IReadOnlyList<int> ids, IReadOnlyList<byte> modes)
    {
        var output = new List<RoutePoint>();
        if (ids.Count == 0) return output;
        output.Add(new RoutePoint { X = _xs[ids[0]], Y = _ys[ids[0]], Mode = modes.Count > 0 ? modes[0] : (byte)0 });
        for (int k = 0; k < ids.Count - 1; k++)
        {
            int a = ids[k], b = ids[k + 1];
            byte m = k < modes.Count ? modes[k] : (byte)0;
            double ax = _xs[a], ay = _ys[a], bx = _xs[b], by = _ys[b];
            double d = Math.Sqrt(Math.Pow(ax - bx, 2) + Math.Pow(ay - by, 2));
            if (d < 0.01) continue;
            if (m == ModeJump)
            {
                var last = output[^1];
                if (Math.Sqrt(Math.Pow(last.X - bx, 2) + Math.Pow(last.Y - by, 2)) > 0.5)
                    output.Add(new RoutePoint { X = bx, Y = by, Mode = ModeJump });
                continue;
            }
            double gap = Math.Max(4, _param.PathGap);
            int steps = Math.Max(1, (int)Math.Ceiling(d / gap));
            for (int s = 1; s < steps; s++)
            {
                double t = (double)s / steps;
                output.Add(new RoutePoint { X = ax + (bx - ax) * t, Y = ay + (by - ay) * t, Mode = m });
            }
            output.Add(new RoutePoint { X = bx, Y = by, Mode = m });
        }
        return output;
    }

    public MovePlan PlanMove(double tx, double ty, double fromX, double fromY)
    {
        try { Load(); }
        catch (Exception e)
        {
            return new MovePlan { Ok = false, Reason = "路网加载失败：" + e.Message };
        }
        int targetNode = NearestNode(NetX(tx), NetY(ty), SnapR);
        if (targetNode < 0)
        {
            return new MovePlan
            {
                Ok = false,
                Reason = $"目标点 ({Math.Round(tx)},{Math.Round(ty)}) 周围 {SnapR} 米内没有路网节点"
            };
        }
        var stuckMask = BuildStuckMask(tx, ty);
        double nodeWorldX = WorldX(_xs[targetNode]), nodeWorldY = WorldY(_ys[targetNode]);
        double offNet = Math.Sqrt(Math.Pow(nodeWorldX - tx, 2) + Math.Pow(nodeWorldY - ty, 2));

        if (_param.AllowTeleport && double.IsFinite(fromX) && double.IsFinite(fromY))
        {
            int nearFrom = NearestNode(NetX(fromX), NetY(fromY), 200);
            if (nearFrom >= 0 && nearFrom != targetNode)
            {
                var nearWalk = SearchPathSafe(nearFrom, targetNode, NearWalkR, stuckMask);
                if (nearWalk.Ok)
                {
                    return new MovePlan
                    {
                        Ok = true, Mode = "walk", Near = true, WalkDist = nearWalk.Cost, OffNet = offNet,
                        Warning = nearWalk.Reason,
                        Path = PreparePath(nearWalk.Ids, nearWalk.Modes)
                    };
                }
            }
        }

        if (!_param.AllowTeleport)
        {
            int fromNode = double.IsFinite(fromX) && double.IsFinite(fromY)
                ? NearestNode(NetX(fromX), NetY(fromY), Math.Max(SnapR, 200))
                : -1;
            if (fromNode >= 0 && fromNode != targetNode)
            {
                var walk = SearchPathSafe(fromNode, targetNode, MaxWalkR, stuckMask);
                var walkReason = walk.Reason;
                if (walk.Ok)
                {
                    return new MovePlan
                    {
                        Ok = true, Mode = "walk", WalkDist = walk.Cost, OffNet = offNet,
                        Path = PreparePath(walk.Ids, walk.Modes)
                    };
                }
                var wa0 = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
                {
                    AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                    MaxWalkEdge = _param.MaxWalkEdge, StuckMask = stuckMask
                });
                if (!wa0.Ok && stuckMask is not null)
                {
                    wa0 = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
                    {
                        AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                        MaxWalkEdge = _param.MaxWalkEdge
                    });
                }
                if (!wa0.Ok)
                {
                    var diagA = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
                    {
                        AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                        MaxWalkEdge = _param.MaxWalkEdge, AllowBlocked = true
                    });
                    var hint = "";
                    if (diagA.Ok)
                    {
                        var idsD = WalkToTarget(diagA.Found, targetNode, diagA.Prev);
                        var ba = DescribeBlockedModes(ModesAlongWalk(idsD, diagA.PrevMode));
                        if (ba.Length > 0) hint = $"；只能经{ba}路段到达（安全策略已拦截）";
                    }
                    if (hint.Length == 0 && !string.IsNullOrEmpty(walkReason)) hint = "：" + walkReason;
                    return new MovePlan
                    {
                        Ok = true, Mode = "walk", Degraded = true, WalkDist = 0, OffNet = offNet,
                        Path = [],
                        Warning = "路网在目标附近不连通，没有可用路径" + hint,
                        Reason = "路网在目标附近不连通，没有可用路径" + hint
                    };
                }
                var ids = WalkToTarget(wa0.Found, targetNode, wa0.Prev);
                var modes = ModesAlongWalk(ids, wa0.PrevMode);
                return new MovePlan
                {
                    Ok = true, Mode = "walk", Approximate = true, WalkDist = wa0.Cost, OffNet = offNet,
                    Path = PreparePath(ids, modes),
                    Warning = walk.Reason
                };
            }

            var wa = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
            {
                AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                MaxWalkEdge = _param.MaxWalkEdge, StuckMask = stuckMask
            });
            if (!wa.Ok && stuckMask is not null)
            {
                wa = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
                {
                    AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                    MaxWalkEdge = _param.MaxWalkEdge
                });
            }
            if (!wa.Ok)
            {
                var diag = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
                {
                    AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                    MaxWalkEdge = _param.MaxWalkEdge, AllowBlocked = true
                });
                var hint = "";
                if (diag.Ok)
                {
                    var idsD = WalkToTarget(diag.Found, targetNode, diag.Prev);
                    var ba = DescribeBlockedModes(ModesAlongWalk(idsD, diag.PrevMode));
                    if (ba.Length > 0) hint = $"；只能经{ba}路段到达（安全策略已拦截）";
                }
                var reason = "路网在目标附近不连通，没有可用路径" + hint;
                return new MovePlan
                {
                    Ok = true, Mode = "walk", Degraded = true, WalkDist = 0, OffNet = offNet,
                    Path = [], Warning = reason, Reason = reason
                };
            }
            var ids2 = WalkToTarget(wa.Found, targetNode, wa.Prev);
            var modes2 = ModesAlongWalk(ids2, wa.PrevMode);
            return new MovePlan
            {
                Ok = true, Mode = "walk", Approximate = true, WalkDist = wa.Cost, OffNet = offNet,
                Path = PreparePath(ids2, modes2)
            };
        }

        // 传送模式：选路网距离最近的锚点
        var res = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
        {
            AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
            MaxWalkEdge = _param.MaxWalkEdge, StuckMask = stuckMask
        });
        if (!res.Ok && stuckMask is not null)
        {
            res = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
            {
                AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                MaxWalkEdge = _param.MaxWalkEdge
            });
        }
        if (!res.Ok)
        {
            return new MovePlan
            {
                Ok = true, Mode = "teleport", Degraded = true, WalkDist = 0, OffNet = offNet,
                Path = [], AnchorNode = -1, TargetNode = targetNode,
                Reason = "目标所在连通块内没有锚点，直接传送到目标坐标"
            };
        }
        int found = res.Found;
        var ws = WalkToTarget(found, targetNode, res.Prev);
        var wmodes = ModesAlongWalk(ws, res.PrevMode);
        return new MovePlan
        {
            Ok = true, Mode = "teleport",
            AnchorNode = found, TargetNode = targetNode,
            AnchorX = WorldX(_xs[found]), AnchorY = WorldY(_ys[found]),
            WalkDist = res.Cost, OffNet = offNet,
            Path = PreparePath(ws, wmodes)
        };
    }

    private string? NearestAnchorDiagnostic(int targetNode)
    {
        // 诊断用：不加任何限制能否到锚点，用于错误提示（实际不执行）
        var diag = SearchNearestAnchor(targetNode, MaxAnchorR, new RouteOptions
        {
            AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
            MaxWalkEdge = _param.MaxWalkEdge, AllowBlocked = true
        });
        if (!diag.Ok) return null;
        var ids = WalkToTarget(diag.Found, targetNode, diag.Prev);
        return DescribeBlockedModes(ModesAlongWalk(ids, diag.PrevMode));
    }

    /// <summary>按当前目标预检：能否吸附、锚点距离；给页面/日志使用。</summary>
    public (bool Reachable, double AnchorDistance, string Message) PreflightPoint(double tx, double ty)
    {
        try { Load(); }
        catch (Exception e) { return (false, 0, "路网加载失败：" + e.Message); }
        int node = NearestNode(NetX(tx), NetY(ty), SnapR);
        if (node < 0)
            return (false, 0, $"({Math.Round(tx)},{Math.Round(ty)}) 周围 {SnapR} 米内没有路网节点");
        var mask = BuildStuckMask(tx, ty);
        var res = SearchNearestAnchor(node, MaxAnchorR, new RouteOptions
        {
            AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
            MaxWalkEdge = _param.MaxWalkEdge, StuckMask = mask
        });
        if (!res.Ok && mask is not null)
        {
            res = SearchNearestAnchor(node, MaxAnchorR, new RouteOptions
            {
                AllowSwim = _param.AllowSwim, AllowFly = _param.AllowFly, AllowClimb = _param.AllowClimb,
                MaxWalkEdge = _param.MaxWalkEdge
            });
        }
        if (!res.Ok)
        {
            var hint = NearestAnchorDiagnostic(node);
            if (!string.IsNullOrEmpty(hint))
                return (false, 0, $"({Math.Round(tx)},{Math.Round(ty)}) 只能经{hint}路段到达（安全策略禁止）");
            if (_param.AllowTeleport)
                return (true, 0, $"({Math.Round(tx)},{Math.Round(ty)}) 附近没有锚点，运行时直接传送到坐标");
            return (false, 0, $"({Math.Round(tx)},{Math.Round(ty)}) 连通块内没有安全可达的锚点，步行到不了");
        }
        return (true, res.Cost, $"({Math.Round(tx)},{Math.Round(ty)}) 锚点 {Math.Round(res.Cost)} 米");
    }
}
