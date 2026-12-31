using OpenCvSharp;
using System;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// BGRA/BGR 帧到 NV12 的转换（BT.601 limited range），纯托管实现，便于跨平台测试。
/// </summary>
public static class BgraToNv12Converter
{
    /// <summary>
    /// 把一帧 BGRA(4通道) 或 BGR(3通道) Mat 转成 NV12 Mat（高度为 1.5 倍，Y 平面 + 交错 UV 平面）。
    /// 输入尺寸必须为偶数；调用方负责缩放后传入。
    /// </summary>
    /// <param name="frame">输入帧，方法内不修改、不接管所有权。</param>
    /// <returns>新分配的 NV12 Mat，由调用方 Dispose。</returns>
    public static Mat Convert(Mat frame)
    {
        if (frame.Empty())
        {
            throw new ArgumentException("输入帧为空");
        }

        if (frame.Width % 2 != 0 || frame.Height % 2 != 0)
        {
            throw new ArgumentException($"输入尺寸必须为偶数：{frame.Width}x{frame.Height}");
        }

        int width = frame.Width;
        int height = frame.Height;
        var nv12 = new Mat(height * 3 / 2, width, MatType.CV_8UC1);

        unsafe
        {
            byte* src = (byte*)frame.DataPointer;
            int srcStride = (int)frame.Step();
            byte* dst = (byte*)nv12.DataPointer;
            int dstStride = (int)nv12.Step();
            int channels = frame.Channels();

            ConvertInternal(src, srcStride, dst, dstStride, width, height, channels);
        }

        return nv12;
    }

    /// <summary>
    /// 指针版核心转换，独立出来便于测试。
    /// </summary>
    public static unsafe void ConvertInternal(byte* src, int srcStride, byte* dst, int dstStride,
        int width, int height, int channels)
    {
        if (channels != 3 && channels != 4)
        {
            throw new ArgumentException($"不支持的通道数：{channels}");
        }

        // Y 平面
        for (int y = 0; y < height; y++)
        {
            byte* srcRow = src + y * srcStride;
            byte* dstRow = dst + y * dstStride;
            for (int x = 0; x < width; x++)
            {
                byte b = srcRow[x * channels];
                byte g = srcRow[x * channels + 1];
                byte r = srcRow[x * channels + 2];
                dstRow[x] = Clamp((66 * r + 129 * g + 25 * b + 128) >> 8);
            }
        }

        // UV 平面：NV12 交错（每两行两列一个 U 后跟一个 V）
        byte* uvBase = dst + height * dstStride;
        int uvStride = dstStride;
        int uvHeight = height / 2;
        for (int cy = 0; cy < uvHeight; cy++)
        {
            byte* srcRow0 = src + (cy * 2) * srcStride;
            byte* srcRow1 = src + (cy * 2 + 1) * srcStride;
            byte* dstRow = uvBase + cy * uvStride;
            for (int cx = 0; cx < width / 2; cx++)
            {
                int x0 = cx * 2;
                int x1 = x0 + 1;

                // 2x2 块四像素 BGR 均值
                int b = srcRow0[x0 * channels] + srcRow0[x1 * channels]
                      + srcRow1[x0 * channels] + srcRow1[x1 * channels] + 2 >> 2;
                int g = srcRow0[x0 * channels + 1] + srcRow0[x1 * channels + 1]
                      + srcRow1[x0 * channels + 1] + srcRow1[x1 * channels + 1] + 2 >> 2;
                int r = srcRow0[x0 * channels + 2] + srcRow0[x1 * channels + 2]
                      + srcRow1[x0 * channels + 2] + srcRow1[x1 * channels + 2] + 2 >> 2;

                dstRow[cx * 2] = Clamp((-38 * r - 74 * g + 112 * b + 128 >> 8) + 128);
                dstRow[cx * 2 + 1] = Clamp((112 * r - 94 * g - 18 * b + 128 >> 8) + 128);
            }
        }
    }

    private static byte Clamp(int value)
    {
        if (value < 0) return 0;
        if (value > 255) return 255;
        return (byte)value;
    }
}
