using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Plugins;
using System.Collections.Generic;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace RouteTpPlugin;

/// <summary>
/// 路网传送：接管传送能力，把"传送到离目标直线最近的锚点"换成"传送到沿路走过去最近的锚点"。
/// </summary>
[PluggableImpl("route_net", "路网传送", Description = "按提瓦特路网的通行代价挑锚点，而不是按直线距离")]
public sealed class RouteTpFactory : ITpTaskFactory
{
    private readonly RouteNet _net;
    private readonly IPluginContext _context;

    public RouteTpFactory(IPluginContext context)
    {
        _context = context;
        _net = RouteNet.Load(Path.Combine(context.PluginDirectory, "routenet.json"));
        if (_net.Ready)
            context.Logger.LogInformation("路网传送就绪：{Status}，锚点 {Anchors} 个", _net.Status, _net.AnchorCount);
        else
            context.Logger.LogWarning("路网传送未就绪（{Status}），传送将退回内置的直线最近逻辑", _net.Status);
    }

    public ITpTask Create(GameRuntime runtime, AllConfig config, CancellationToken ct)
        => new RouteTpTask(runtime, config, ct, _net, _context);
}

/// <summary>
/// 只改 <see cref="Tp"/>，其余方法原样转给内置传送实现。
/// </summary>
public sealed class RouteTpTask : ITpTask
{
    private readonly ITpTask _inner;
    private readonly RouteNet _net;
    private readonly IPluginContext? _context;

    public RouteTpTask(GameRuntime runtime, AllConfig config, CancellationToken ct, RouteNet net, IPluginContext? context)
    {
        _inner = new BuiltinTpTaskFactory().Create(runtime, config, ct);
        _net = net;
        _context = context;
    }

    public Task TpToStatueOfTheSeven() => _inner.TpToStatueOfTheSeven();

    public Task OpenBigMapUi(int retryCount = 3, string? mapName = null) => _inner.OpenBigMapUi(retryCount, mapName);

    public Task CheckInBigMapUi(string? mapName = null) => _inner.CheckInBigMapUi(mapName);

    private int _notReadyWarned;

    public Task<(double, double)> Tp(double tpX, double tpY, string mapName = "Teyvat", bool force = false)
    {
        if (!_net.Ready && Interlocked.Exchange(ref _notReadyWarned, 1) == 0)
            _context?.Logger.LogWarning("路网未就绪，本次传送按内置逻辑执行（只提醒一次）");

        // 只接管提瓦特主图的"就近传送"；强制点选、其它地图一律原样透传
        if (!force && mapName == "Teyvat" && _net.Ready)
        {
            var anchor = _net.BestAnchor(tpX, tpY);
            if (anchor is { } a)
            {
                var dx = a.X - tpX;
                var dy = a.Y - tpY;
                var moved = System.Math.Sqrt(dx * dx + dy * dy);
                _context?.Logger.LogInformation(
                    "路网选锚点：目标 ({X:F0}, {Y:F0}) → 锚点 ({AX:F0}, {AY:F0})，直线 {D:F0} m",
                    tpX, tpY, a.X, a.Y, moved);
                // force 必须为 false：true 会让内置实现放弃吸附，直接拿传入坐标去点地图，
                // 路网锚点和 tp.json 的真实点位有几十米偏差时就会点到空地、面板不弹。
                return _inner.Tp(a.X, a.Y, mapName, false);
            }
        }

        return _inner.Tp(tpX, tpY, mapName, force);
    }

    public Task MoveMapTo(double x, double y, string mapName, double finalZoomLevel = 2)
        => _inner.MoveMapTo(x, y, mapName, finalZoomLevel);

    public Task ClickMapPoint(double x, double y, string mapName) => _inner.ClickMapPoint(x, y, mapName);

    public Task MouseClickAndMove(int x1, int y1, int x2, int y2) => _inner.MouseClickAndMove(x1, y1, x2, y2);

    public Task AdjustMapZoomLevel(double zoomLevel, double targetZoomLevel)
        => _inner.AdjustMapZoomLevel(zoomLevel, targetZoomLevel);

    public Task<bool> SwitchRecentlyCountryMap(double x, double y, string? forceCountry = null)
        => _inner.SwitchRecentlyCountryMap(x, y, forceCountry);

    public Task SwitchArea(string areaName) => _inner.SwitchArea(areaName);

    public Point2f GetPositionFromBigMap(string mapName) => _inner.GetPositionFromBigMap(mapName);

    public Point2f? GetPositionFromBigMapNullable(string mapName) => _inner.GetPositionFromBigMapNullable(mapName);

    public Rect GetBigMapRect(string mapName) => _inner.GetBigMapRect(mapName);

    public Point2f GetBigMapCenterPoint(string mapName) => _inner.GetBigMapCenterPoint(mapName);

    public List<GiTpPosition> GetNearestNTpPoints(double x, double y, string mapName, int n = 1)
        => _inner.GetNearestNTpPoints(x, y, mapName, n);

    public double GetBigMapZoomLevel(ImageRegion region) => _inner.GetBigMapZoomLevel(region);
}
