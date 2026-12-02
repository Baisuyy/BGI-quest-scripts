using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Plugins;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Runtime;
using BetterGenshinImpact.Service;
using Serilog;

namespace BetterGenshinImpact.Core.ResinBoard;

/// <summary>一次树脂读数。</summary>
/// <param name="Original">当前原粹树脂。</param>
/// <param name="Max">原粹树脂上限。</param>
/// <param name="Condensed">浓缩树脂数量；图标在但数量没认出来时为 null。</param>
public sealed record ResinSnapshot(int Original, int Max, int? Condensed);

/// <summary>
///     从大地图读树脂。
///     <para>
///         游戏不在主界面时也能读：树脂挂在<b>大地图</b>顶栏，主界面顶栏只是同一组元素。
///         流程是「回主界面 → 按 M 开图 → 等界面稳定 → 截一张 → 认顶栏 → 关图」，
///         与 <c>ResinPlanTask</c>、<c>AutoBossTask</c> 读树脂的方式一致，
///         避免在窗口化、2K、UI 缩放时依赖主界面固定坐标。
///     </para>
/// </summary>
public static class BigMapResinReader
{
    /// <summary>
    ///     打开大地图读一次树脂，结束后回到主界面。
    /// </summary>
    /// <param name="runtime">本次运行环境。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>读数；顶栏没找到树脂图标或过程抛错时返回 null，并在日志里写明原因。</returns>
    public static async Task<ResinSnapshot?> ReadAsync(GameRuntime runtime, CancellationToken ct)
    {
        try
        {
            await new ReturnMainUiTask(runtime).Start(ct);
            await Pluggable.Get<ITpTaskFactory>().Create(runtime, ConfigService.Config!, ct).OpenBigMapUi();

            // 刚打开时还是切换动画，直接截会拿到旧帧
            await runtime.Delay(300, ct);

            using var capture = runtime.CaptureToRectArea();
            if (ResinRecognition.RecognizeInBigMapTopBar(capture) is not { } resin)
            {
                Log.Warning("大地图树脂识别失败：顶栏没有匹配到原粹树脂图标（截图 {Width}x{Height}）",
                    capture.Width, capture.Height);
                return null;
            }

            Log.Information("大地图树脂：原粹 {Current}/{Max}，浓缩 {Condensed}",
                resin.Current, resin.Max, resin.Condensed?.ToString() ?? "未识别");

            return new ResinSnapshot(resin.Current, resin.Max, resin.Condensed);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Warning(e, "读取树脂失败");
            return null;
        }
        finally
        {
            // 无论成败都退图，别把用户留在全屏地图里
            try
            {
                await new ReturnMainUiTask(runtime).Start(CancellationToken.None);
            }
            catch (Exception e)
            {
                Log.Debug(e, "读取树脂后返回主界面失败");
            }
        }
    }
}
