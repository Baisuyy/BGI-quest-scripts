using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace RouteTpPlugin;

/// <summary>
/// 提瓦特路网：给一个目标坐标，找出"沿路走过去最近"的传送锚点。
/// 数据来自 teyvat-roadnet 的 Teyvat 图，缩编成 xs/ys/es/an 四个数组。
/// </summary>
public sealed class RouteNet
{
    private const double Ox = 11784.0;
    private const double Oy = 9726.0;
    private const double SnapRadius = 90.0;
    private const int CellSize = 60;

    private readonly int[] _xs;
    private readonly int[] _ys;
    private readonly int[] _start;   // CSR 偏移
    private readonly int[] _to;
    private readonly double[] _w;
    private readonly bool[] _isAnchor;
    private readonly int _n;

    private readonly Dictionary<long, List<int>> _grid = new();

    public bool Ready { get; private set; }
    public string Status { get; private set; } = "未加载";
    public int AnchorCount { get; }

    private RouteNet(NetDto d)
    {
        _n = d.xs.Length;
        _xs = d.xs;
        _ys = d.ys;
        _isAnchor = new bool[_n];
        foreach (var a in d.an) if (a >= 0 && a < _n) _isAnchor[a] = true;
        AnchorCount = d.an.Length;

        var m = d.es.Length / 3;
        _start = new int[_n + 1];
        for (var i = 0; i < m; i++)
        {
            _start[d.es[i * 3] + 1]++;
            _start[d.es[i * 3 + 1] + 1]++;
        }
        for (var i = 0; i < _n; i++) _start[i + 1] += _start[i];

        _to = new int[m * 2];
        _w = new double[m * 2];
        var fill = new int[_n];
        Array.Copy(_start, fill, _n);
        for (var i = 0; i < m; i++)
        {
            var a = d.es[i * 3];
            var b = d.es[i * 3 + 1];
            var dx = _xs[a] - _xs[b];
            var dy = _ys[a] - _ys[b];
            var len = Math.Sqrt(dx * dx + dy * dy);
            _to[fill[a]] = b; _w[fill[a]] = len; fill[a]++;
            _to[fill[b]] = a; _w[fill[b]] = len; fill[b]++;
        }

        for (var i = 0; i < _n; i++)
        {
            var key = Key(_xs[i] / CellSize, _ys[i] / CellSize);
            if (!_grid.TryGetValue(key, out var list)) _grid[key] = list = new List<int>(4);
            list.Add(i);
        }

        Ready = true;
        Status = $"{_n} 节点 / {m} 段 / {AnchorCount} 锚点";
    }

    public static RouteNet Load(string path)
    {
        try
        {
            if (!File.Exists(path)) return Failed("缺少 " + Path.GetFileName(path));
            using var fs = File.OpenRead(path);
            var dto = JsonSerializer.Deserialize<NetDto>(fs);
            if (dto is null || dto.xs.Length == 0) return Failed("路网文件为空");
            return new RouteNet(dto);
        }
        catch (Exception e)
        {
            return Failed("读取失败：" + e.Message);
        }
    }

    private static RouteNet Failed(string msg)
    {
        var n = new RouteNet(new NetDto { xs = [], ys = [], es = [], an = [] });
        n.Status = msg;
        n.Ready = false;
        return n;
    }

    private static long Key(int cx, int cy) => ((long)cx << 32) ^ (uint)cy;

    /// <summary>
    /// 返回沿路网走得最近的锚点（世界坐标），找不到时返回 null。
    /// </summary>
    public (double X, double Y)? BestAnchor(double worldX, double worldY)
    {
        if (!Ready) return null;

        var tx = Ox - worldX;
        var ty = Oy - worldY;
        var startNode = NearestNode(tx, ty, SnapRadius);
        if (startNode < 0) return null;

        var anchor = SearchFirstAnchor(startNode, 5000);
        if (anchor < 0) return null;

        return (Ox - _xs[anchor], Oy - _ys[anchor]);
    }

    private int NearestNode(double x, double y, double maxR)
    {
        var cx = (int)Math.Floor(x / CellSize);
        var cy = (int)Math.Floor(y / CellSize);
        var r = (int)Math.Ceiling(maxR / CellSize);
        var best = -1;
        var bestD = maxR * maxR;
        for (var dx = -r; dx <= r; dx++)
        {
            for (var dy = -r; dy <= r; dy++)
            {
                if (!_grid.TryGetValue(Key(cx + dx, cy + dy), out var list)) continue;
                foreach (var id in list)
                {
                    double ddx = _xs[id] - x, ddy = _ys[id] - y;
                    var d2 = ddx * ddx + ddy * ddy;
                    if (d2 < bestD) { bestD = d2; best = id; }
                }
            }
        }
        return best;
    }

    /// <summary>
    /// 从目标节点做 Dijkstra，弹出的第一个锚点就是路径距离最近的，直接返回。
    /// </summary>
    private int SearchFirstAnchor(int src, double maxR)
    {
        var dist = new double[_n];
        var done = new bool[_n];
        Array.Fill(dist, double.PositiveInfinity);

        var heap = new PriorityQueue<int, double>();
        dist[src] = 0;
        heap.Enqueue(src, 0);

        while (heap.TryDequeue(out var u, out var d))
        {
            if (done[u]) continue;
            done[u] = true;
            if (d > maxR) break;
            if (_isAnchor[u]) return u;

            for (var i = _start[u]; i < _start[u + 1]; i++)
            {
                var v = _to[i];
                if (done[v]) continue;
                var nd = d + _w[i];
                if (nd < dist[v])
                {
                    dist[v] = nd;
                    heap.Enqueue(v, nd);
                }
            }
        }
        return -1;
    }

    private sealed class NetDto
    {
        public int[] xs { get; set; } = [];
        public int[] ys { get; set; } = [];
        public int[] es { get; set; } = [];
        public int[] an { get; set; } = [];
    }
}
