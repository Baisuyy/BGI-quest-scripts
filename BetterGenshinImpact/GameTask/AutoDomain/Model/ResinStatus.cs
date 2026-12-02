using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OCR;
using BetterGenshinImpact.GameTask.Model;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Helpers;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using BetterGenshinImpact.GameTask.AutoPick;

namespace BetterGenshinImpact.GameTask.AutoDomain.Model;

public class ResinStatus
{
    /// <summary>
    /// 原粹树脂（1自回体）
    /// </summary>
    public int OriginalResinCount { get; set; } = 0;

    /// <summary>
    /// 浓缩树脂（60）
    /// </summary>
    public int CondensedResinCount { get; set; } = 0;

    public static ResinStatus RecogniseFromRegion(ImageRegion region, ISystemInfo systemInfo, IOcrService ocrService)
    {
        var status = new ResinStatus();

        // 1. 原粹树脂
        var assetScale = systemInfo.AssetScale;
        var originalResinTopIconRa = new RecognitionObject
        {
            Name = "OriginalResinTopIcon",
            RecognitionType = RecognitionTypes.TemplateMatch,
            TemplateImageMat = GameTaskManager.LoadAssetImage("AutoFight", "original_resin_top_icon.png", systemInfo),
            DrawOnWindow = false
        }.InitTemplate();

        // 顶栏树脂在右上角。老代码按 1920 基准写死 1300px 起，窗口模式、2K、UI 缩放偏一点就整个落空，
        // 所以先按原位找，找不到再扫一遍整条顶栏。
        var originalResinIcon = FindIcon(region, originalResinTopIconRa,
                                    new Rect((int)(1300 * assetScale), (int)(25 * assetScale), (int)(160 * assetScale), (int)(50 * assetScale)))
                                ?? FindIcon(region, originalResinTopIconRa, TopBarSearchRect(region));
        if (originalResinIcon is null)
        {
            throw new Exception("顶栏没有原粹树脂图标，请先进入游戏主界面再读（登录、加载、对话界面读不到）");
        }

        var iconRect = originalResinIcon.Value;
        var originalResinCountRect = new Rect(
            iconRect.Right + (int)(25 * assetScale),
            iconRect.Y + (int)(12 * assetScale),
            (int)(96 * assetScale), /* 考虑最长的“200/200” */
            (int)(24 * assetScale));
        using (ImageRegion originalResinCountRegion = region.DeriveCrop(originalResinCountRect))
        {
            string cnt1 = ocrService.OcrWithoutDetector(originalResinCountRegion.SrcMat);
            var match = System.Text.RegularExpressions.Regex.Match(cnt1, @"(\d+)\s*[/17]\s*(2|20|200)");
            if (match.Success)
            {
                var numericPart = match.Groups[1].Value;
                status.OriginalResinCount = StringUtils.TryExtractPositiveInt(numericPart, 0);
            }
        }

        // 2. 浓缩树脂：在原粹图标的左边一段
        int startX = Math.Max(0, iconRect.Left - (int)(180 * assetScale));
        var condensedResinTopIconRa = new RecognitionObject
        {
            Name = "CondensedResinTopIcon",
            RecognitionType = RecognitionTypes.TemplateMatch,
            TemplateImageMat = GameTaskManager.LoadAssetImage("AutoFight", "condensed_resin_top_icon.png", systemInfo),
            DrawOnWindow = false
        }.InitTemplate();
        var condensedSearchRect = new Rect(startX, Math.Max(0, iconRect.Y - (int)(10 * assetScale)),
            Math.Min((int)(90 * assetScale), iconRect.Left - startX), (int)(50 * assetScale));
        if (condensedSearchRect.Width > 10 && condensedSearchRect.Height > 10)
        {
            using ImageRegion crop2 = region.DeriveCrop(condensedSearchRect);
            var condensedResinRes = crop2.Find(condensedResinTopIconRa);
            if (condensedResinRes.IsExist())
            {
                // 找出 icon 的位置 + 20 ~ icon 的位置+50 就是浓缩树脂的数字
                var condensedResinCountRect = new Rect(crop2.X + condensedResinRes.Right + (int)(20 * assetScale), crop2.Y + condensedResinRes.Y,
                    (int)(30 * assetScale), condensedResinRes.Height);
                using ImageRegion countRegion = region.DeriveCrop(condensedResinCountRect);
                using Mat threshold = countRegion.CacheGreyMat.Threshold(180, 255, ThresholdTypes.Binary);
                using Mat bitwiseNot = new Mat();
                Cv2.BitwiseNot(threshold, bitwiseNot);
                string cnt40 = ocrService.OcrWithoutDetector(bitwiseNot);
                status.CondensedResinCount = StringUtils.TryExtractPositiveInt(cnt40, 0);
            }
        }

        return status;
    }

    /// <summary>在指定区域里找图标，返回<b>整图坐标</b>的矩形；找不到返回 null。</summary>
    private static Rect? FindIcon(ImageRegion region, RecognitionObject ra, Rect searchRect)
    {
        if (searchRect.Width <= 0 || searchRect.Height <= 0) return null;
        using var crop = region.DeriveCrop(searchRect);
        var res = crop.Find(ra);
        if (!res.IsExist()) return null;

        // res 的 X/Y 是相对 crop 的，这里换回整图坐标，后面算数字区域方便
        return new Rect(crop.X + res.X, crop.Y + res.Y, res.Width, res.Height);
    }

    /// <summary>顶栏右侧一整条，作为固定坐标失配后的兜底搜索范围。</summary>
    private static Rect TopBarSearchRect(ImageRegion region)
        => new(
            (int)(region.Width * 0.60),
            0,
            Math.Max(1, region.Width - (int)(region.Width * 0.60)),
            Math.Max(1, (int)(region.Height * 0.14)));

    public void Print(ILogger logger)
    {
        // 顶栏只识别原粹、浓缩；须臾和脆弱没有可在这里读取的库存。
        logger.LogInformation("原粹树脂：{Cnt1}，浓缩树脂：{Cnt2}",
            OriginalResinCount, CondensedResinCount);
    }
}
