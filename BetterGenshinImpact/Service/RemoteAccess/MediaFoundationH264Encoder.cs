using System;
using System.Runtime.InteropServices;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// H.264 编码器抽象：输入一帧 NV12，输出 Annex-B NAL 数据。
/// Windows 上由 Media Foundation 硬编码器实现。
/// </summary>
public interface IH264VideoEncoder : IDisposable
{
    /// <summary>
    /// 配置编码器（分辨率、帧率、码率）。
    /// </summary>
    void Configure(int width, int height, int fps, int bitrateKbps);

    /// <summary>
    /// 编码一帧 NV12 数据，返回本帧的 Annex-B 字节（可能为空：编码器缓冲）。
    /// </summary>
    /// <param name="nv12Data">NV12 帧数据指针，大小为 width * height * 3 / 2。</param>
    /// <param name="nv12Size">数据大小。</param>
    /// <param name="timestamp100ns">时间戳（100 纳秒单位）。</param>
    byte[]? EncodeFrame(IntPtr nv12Data, int nv12Size, long timestamp100ns);

    /// <summary>
    /// 请求下一帧为关键帧。
    /// </summary>
    void ForceKeyFrame();
}

/// <summary>
/// H.264 编码器工厂：Windows 走 Media Foundation，其他平台返回 null（远程回传仅支持 Windows）。
/// </summary>
public static class H264EncoderFactory
{
    public static IH264VideoEncoder? Create()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            return new MediaFoundationH264Encoder();
        }
        catch (Exception)
        {
            return null;
        }
    }
}

/// <summary>
/// Media Foundation H.264 编码互操作。
/// 通过 MFTEnumEx 枚举同步模式视频编码器（系统内置 CMSH264EncoderMFT 或硬件编码器），
/// NV12 输入，输出 Annex-B；低延迟配置：CBR、B 帧 0、GOP 1 秒。
/// 接口 GUID 与 vtable 顺序均取自公开头文件（mfobjects.h / mftransform.h / strmif.h）。
/// </summary>
public sealed unsafe class MediaFoundationH264Encoder : IH264VideoEncoder
{
    // ---- 接口 IID ----
    private static readonly Guid IidIMFTransform = new("bf94c121-5b05-4e6f-8000-ba598961414d");

    // ---- MF 常量 ----
    private const uint MfVersion = 0x00020070;
    private const uint MfStartupLite = 1;
    private const uint MftEnumFlagSyncMft = 0x00000001;
    private const int MfETransformNeedMoreInput = unchecked((int)0xC00D6D72);
    private const int MfETransformStreamChange = unchecked((int)0xC00D6D61);
    private const uint MftOutputStreamProvidesSamples = 0x100;
    private const uint MftOutputDataBufferFormatChange = 0x100;
    private const int MfMessageNotifyBeginStreaming = 0x10000000;
    private const int MfMessageNotifyEndStreaming = 0x10000001;
    private const int MfMessageNotifyStartOfStream = 0x10000003;
    private const uint MfMtInterlaceProgressive = 2;

    // ---- 分类 GUID ----
    private static readonly Guid MftCategoryVideoEncoder = new("f79eac7d-e545-4387-bdee-d647d7bde42a");

    // ---- CODECAPI 属性 GUID ----
    private static readonly Guid CodecAveNCCommonRateControlMode = new("1c0608e9-370c-4710-8a58-cb6181c42423");
    private static readonly Guid CodecAveNCCommonLowLatency = new("9d3ecd55-89e8-490a-970a-0c9548d5a56e");
    private static readonly Guid CodecAveNCCommonMeanBitRate = new("f7222374-2144-4815-b550-a37f8e12ee52");
    private static readonly Guid CodecAveNcVideoForceKeyFrame = new("398c1b98-8353-475a-9ef2-8f265d260345");
    private static readonly Guid CodecAveNMpvGopSize = new("95f31b26-95a4-41aa-9303-246a7fc6eef1");
    private static readonly Guid CodecAveNMpvDefaultBPictureCount = new("8d390aac-dc5c-4200-b57f-814d04babab2");

    // ---- 媒体类型 GUID ----
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatNV12 = new("3231564e-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00aa00389b71");
    private static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MfMtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MfMtFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MfMtInterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MfMtAvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MfMtAllSamplesIndependent = new("c9173739-5e56-461c-b713-46fb995cb95f");
    private static readonly Guid MfMtFixedSizeSamples = new("b8ebefaf-b718-4e04-b0a9-116775e3321b");
    private static readonly Guid MfMtSampleSize = new("dad3ab78-1990-408b-bce2-eba673dacc10");

    private readonly IMFTransform _mft;
    private readonly ICodecAPI _codecApi;
    private MFT_OUTPUT_STREAM_INFO _outputInfo;
    private long _sampleDuration100ns = 66_666; // 15fps 默认

    private bool _mfStarted;
    private bool _disposed;

    public MediaFoundationH264Encoder()
    {
        HResult.Check(MFStartup(MfVersion, MfStartupLite), "MFStartup");
        _mfStarted = true;

        try
        {
            _mft = EnumerateEncoder();
            _codecApi = (ICodecAPI)_mft;
            HResult.Check(_mft.GetOutputStreamInfo(0, out _outputInfo), "GetOutputStreamInfo");
        }
        catch
        {
            Marshal.ReleaseComObject(_mft);
            MFShutdown();
            _mfStarted = false;
            throw;
        }
    }

    public void Configure(int width, int height, int fps, int bitrateKbps)
    {
        _sampleDuration100ns = 10_000_000L / Math.Max(1, fps);
        var bitsPerSecond = Math.Clamp(bitrateKbps, 200, 20000) * 1000;

        // 低延迟编解码配置（允许个别属性不被支持）
        SetCodec(CodecAveNCCommonLowLatency, VARIANT.FromBool(true));
        SetCodec(CodecAveNCCommonRateControlMode, VARIANT.FromUInt32(0)); // CBR
        SetCodec(CodecAveNCCommonMeanBitRate, VARIANT.FromUInt32((uint)bitsPerSecond));
        SetCodec(CodecAveNMpvGopSize, VARIANT.FromUInt32((uint)Math.Max(1, fps))); // 1 秒一个关键帧
        SetCodec(CodecAveNMpvDefaultBPictureCount, VARIANT.FromUInt32(0)); // 无 B 帧

        // 输入类型 NV12
        var inputType = CreateMediaType();
        try
        {
            inputType.SetGUID(MfMtMajorType, MfMediaTypeVideo);
            inputType.SetGUID(MfMtSubtype, MfVideoFormatNV12);
            inputType.SetUINT32(MfMtInterlaceMode, MfMtInterlaceProgressive);
            inputType.SetUINT64(MfMtFrameSize, Pack64(width, height));
            inputType.SetUINT64(MfMtFrameRate, Pack64(fps, 1));
            inputType.SetUINT32(MfMtAllSamplesIndependent, 1);
            inputType.SetUINT32(MfMtFixedSizeSamples, 1);
            inputType.SetUINT32(MfMtSampleSize, (uint)(width * height * 3 / 2));
            HResult.Check(_mft.SetInputType(0, inputType, 0), "SetInputType");
        }
        finally
        {
            Marshal.ReleaseComObject(inputType);
        }

        // 输出类型 H264（先试直配，失败则遍历可用类型协商）
        int hr;
        var outputType = CreateMediaType();
        try
        {
            outputType.SetGUID(MfMtMajorType, MfMediaTypeVideo);
            outputType.SetGUID(MfMtSubtype, MfVideoFormatH264);
            outputType.SetUINT32(MfMtInterlaceMode, MfMtInterlaceProgressive);
            outputType.SetUINT64(MfMtFrameSize, Pack64(width, height));
            outputType.SetUINT64(MfMtFrameRate, Pack64(fps, 1));
            outputType.SetUINT32(MfMtAvgBitrate, (uint)bitsPerSecond);
            hr = _mft.SetOutputType(0, outputType, 0);
        }
        finally
        {
            Marshal.ReleaseComObject(outputType);
        }

        if (hr < 0)
        {
            NegotiateOutputType(width, height, fps, bitsPerSecond);
        }

        HResult.Check(_mft.GetOutputStreamInfo(0, out _outputInfo), "GetOutputStreamInfo");
        HResult.Check(_mft.ProcessMessage(MfMessageNotifyBeginStreaming, IntPtr.Zero), "BeginStreaming");
        HResult.Check(_mft.ProcessMessage(MfMessageNotifyStartOfStream, IntPtr.Zero), "StartOfStream");
    }

    private void NegotiateOutputType(int width, int height, int fps, int bitsPerSecond)
    {
        for (uint i = 0; ; i++)
        {
            var hr = _mft.GetOutputAvailableType(0, i, out var available);
            if (hr < 0)
            {
                break;
            }

            try
            {

                available.SetUINT32(MfMtInterlaceMode, MfMtInterlaceProgressive);
                available.SetUINT64(MfMtFrameSize, Pack64(width, height));
                available.SetUINT64(MfMtFrameRate, Pack64(fps, 1));
                available.SetUINT32(MfMtAvgBitrate, (uint)bitsPerSecond);
                HResult.Check(_mft.SetOutputType(0, available, 0), "SetOutputType(available)");
                return;
            }
            finally
            {
                Marshal.ReleaseComObject(available);
            }
        }

        throw new InvalidOperationException("H.264 编码器不支持的输出配置");
    }

    public byte[]? EncodeFrame(IntPtr nv12Data, int nv12Size, long timestamp100ns)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var sample = CreateSample(nv12Data, nv12Size, timestamp100ns, _sampleDuration100ns);
        try
        {
            HResult.Check(_mft.ProcessInput(0, sample, 0), "ProcessInput");
        }
        finally
        {
            Marshal.ReleaseComObject(sample);
        }

        return DrainOutput();
    }

    private byte[]? DrainOutput()
    {
        byte[]? lastAnnexB = null;
        while (true)
        {
            bool providesSamples = (_outputInfo.dwFlags & MftOutputStreamProvidesSamples) != 0;
            var buffer = new MFT_OUTPUT_DATA_BUFFER
            {
                dwStreamID = 0,
                pSample = IntPtr.Zero,
                dwStatus = 0,
                pEvents = IntPtr.Zero,
            };
            if (!providesSamples)
            {
                buffer.pSample = CreateEmptyOutputSample();
            }

            try
            {
                var hr = _mft.ProcessOutput(0, 1, ref buffer, out var processStatus);
                if (hr == MfETransformNeedMoreInput)
                {
                    return lastAnnexB;
                }

                if (hr == MfETransformStreamChange || (buffer.dwStatus & MftOutputDataBufferFormatChange) != 0)
                {
                    if (hr >= 0 || hr == MfETransformStreamChange)
                    {
                        HResult.Check(_mft.GetOutputStreamInfo(0, out _outputInfo), "GetOutputStreamInfo");
                        continue;
                    }
                }

                HResult.Check(hr, "ProcessOutput");

                if (buffer.pSample != IntPtr.Zero)
                {
                    lastAnnexB = ReadSampleBytes(buffer.pSample);
                }
            }
            finally
            {
                if (buffer.pSample != IntPtr.Zero)
                {
                    Marshal.Release(buffer.pSample);
                }
                if (buffer.pEvents != IntPtr.Zero)
                {
                    Marshal.Release(buffer.pEvents);
                }
            }
        }
    }

    public void ForceKeyFrame()
    {
        try
        {
            SetCodec(CodecAveNcVideoForceKeyFrame, VARIANT.FromUInt32(1));
        }
        catch
        {
            // 个别硬件编码器不支持强制关键帧，忽略
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _mft.ProcessMessage(MfMessageNotifyEndStreaming, IntPtr.Zero);
        }
        catch
        {
            // 收尾阶段忽略错误
        }

        Marshal.ReleaseComObject(_mft);
        if (_mfStarted)
        {
            MFShutdown();
        }

        GC.SuppressFinalize(this);
    }

    // ---- 内部工具 ----

    private IMFTransform EnumerateEncoder()
    {
        var inInfo = new MFT_REGISTER_TYPE_INFO { guidMajorType = MfMediaTypeVideo, guidSubtype = MfVideoFormatNV12 };
        var outInfo = new MFT_REGISTER_TYPE_INFO { guidMajorType = MfMediaTypeVideo, guidSubtype = MfVideoFormatH264 };
        var hr = MFTEnumEx(MftCategoryVideoEncoder, MftEnumFlagSyncMft,
            ref inInfo, ref outInfo, out var activations, out var count);
        HResult.Check(hr, "MFTEnumEx");
        if (count == 0)
        {
            throw new InvalidOperationException("系统没有可用的 H.264 编码器");
        }

        try
        {
            IntPtr activatePtr = Marshal.ReadIntPtr(activations);
            var activate = (IMFActivate)Marshal.GetObjectForIUnknown(activatePtr);
            try
            {
                HResult.Check(activate.ActivateObject(IidIMFTransform, out var raw), "ActivateObject");
                try
                {
                    var mft = (IMFTransform)Marshal.GetObjectForIUnknown(raw);
                    Marshal.Release(raw);
                    return mft;
                }
                catch
                {
                    Marshal.Release(raw);
                    throw;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(activate);
            }
        }
        finally
        {
            for (uint i = 0; i < count; i++)
            {
                Marshal.Release(Marshal.ReadIntPtr(activations, (int)(i * IntPtr.Size)));
            }
            Marshal.FreeCoTaskMem(activations);
        }
    }

    private static IMFMediaType CreateMediaType()
    {
        HResult.Check(MFCreateMediaType(out var mt), "MFCreateMediaType");
        return mt;
    }

    private IMFSample CreateSample(IntPtr data, int size, long timestamp, long duration)
    {
        HResult.Check(MFCreateSample(out var sample), "MFCreateSample");
        try
        {
            HResult.Check(MFCreateMemoryBuffer((uint)size, out var buffer), "MFCreateMemoryBuffer");
            try
            {
                HResult.Check(buffer.Lock(out var dst), "buffer.Lock");
                try
                {
                    Buffer.MemoryCopy((void*)data, dst, size, size);
                }
                finally
                {
                    buffer.Unlock();
                }
                buffer.SetCurrentLength(size);
                sample.AddBuffer(buffer);
            }
            finally
            {
                Marshal.ReleaseComObject(buffer);
            }

            sample.SetSampleTime(timestamp);
            sample.SetSampleDuration(duration);
            return sample;
        }
        catch
        {
            Marshal.ReleaseComObject(sample);
            throw;
        }
    }

    private IntPtr CreateEmptyOutputSample()
    {
        HResult.Check(MFCreateSample(out var sample), "MFCreateSample(out)");
        try
        {
            uint cbSize = _outputInfo.cbSize > 0 ? _outputInfo.cbSize : 1 << 20;
            HResult.Check(MFCreateMemoryBuffer(cbSize, out var buffer), "MFCreateMemoryBuffer(out)");
            Marshal.ReleaseComObject(buffer);
            sample.SetSampleTime(0);
            var ptr = Marshal.GetIUnknownForObject(sample);
            Marshal.ReleaseComObject(sample);
            return ptr;
        }
        catch
        {
            Marshal.ReleaseComObject(sample);
            throw;
        }
    }

    private static byte[] ReadSampleBytes(IntPtr samplePtr)
    {
        var sample = (IMFSample)Marshal.GetObjectForIUnknown(samplePtr);
        try
        {
            HResult.Check(sample.ConvertToContiguousBuffer(out var buffer), "ConvertToContiguousBuffer");
            try
            {
                buffer.GetCurrentLength(out var length);
                HResult.Check(buffer.Lock(out var data), "out buffer.Lock");
                try
                {
                    var result = new byte[length];
                    fixed (byte* dst = result)
                    {
                        Buffer.MemoryCopy(data, dst, length, length);
                    }
                    return result;
                }
                finally
                {
                    buffer.Unlock();
                }
            }
            finally
            {
                Marshal.ReleaseComObject(buffer);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(sample);
        }
    }

    private void SetCodec(Guid api, VARIANT value)
    {
        HResult.Check(_codecApi.SetValue(api, value), $"ICodecAPI::{api:B}");
    }

    private static long Pack64(int high, int low) => ((long)high << 32) | (uint)low;

    // ---- P/Invoke（mfplat.dll）----

    [DllImport("mfplat.dll")]
    private static extern int MFStartup(uint version, uint flags);

    [DllImport("mfplat.dll")]
    private static extern int MFShutdown();

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMediaType(out IMFMediaType mediaType);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateSample(out IMFSample sample);

    [DllImport("mfplat.dll")]
    private static extern int MFCreateMemoryBuffer(uint cbMaxSize, out IMFMediaBuffer buffer);

    [DllImport("mfplat.dll")]
    private static extern int MFTEnumEx(Guid guidCategory, uint flags,
        ref MFT_REGISTER_TYPE_INFO inputType, ref MFT_REGISTER_TYPE_INFO outputType,
        out IntPtr activations, out uint count);

    // ---- COM 结构 ----

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_REGISTER_TYPE_INFO
    {
        public Guid guidMajorType;
        public Guid guidSubtype;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_STREAM_INFO
    {
        public uint dwFlags;
        public uint cbSize;
        public uint cbAlignment;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MFT_OUTPUT_DATA_BUFFER
    {
        public uint dwStreamID;
        public IntPtr pSample;
        public uint dwStatus;
        public IntPtr pEvents;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct VARIANT
    {
        public const ushort VtBool = 11;
        public const ushort VtUi4 = 19;
        public const ushort VtI4 = 3;

        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public uint ulVal;
        [FieldOffset(8)] public int lVal;
        [FieldOffset(8)] public short boolVal;

        public static VARIANT FromBool(bool value) => new() { vt = VtBool, boolVal = (short)(value ? -1 : 0) };
        public static VARIANT FromUInt32(uint value) => new() { vt = VtUi4, ulVal = value };
    }

    private static class HResult
    {
        public static void Check(int hr, string op)
        {
            if (hr < 0)
            {
                throw new InvalidOperationException($"{op} 失败：0x{hr:X8}");
            }
        }
    }

    // ---- COM 接口定义（方法顺序即 vtable 顺序，勿调整；派生接口自动继承基接口槽位）----

    [ComImport]
    [Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFAttributes
    {
        int GetItem(Guid key, IntPtr value);
        int GetItemType(Guid key, out int type);
        int CompareItem(Guid key, IntPtr value, out bool result);
        int Compare(Guid key, IntPtr value, int matchType);
        int GetUINT32(Guid key, out uint value);
        int GetUINT64(Guid key, out long value);
        int GetDouble(Guid key, out double value);
        int GetGUID(Guid key, out Guid value);
        int GetStringLength(Guid key, out uint length);
        int GetString(Guid key, IntPtr buffer, uint bufferSize, out uint written);
        int GetAllocatedString(Guid key, out IntPtr buffer, out uint length);
        int GetBlobSize(Guid key, out uint size);
        int GetBlob(Guid key, IntPtr buffer, uint bufferSize, out uint written);
        int GetAllocatedBlob(Guid key, out IntPtr buffer, out uint size);
        int GetUnknown(Guid key, Guid iid, out IntPtr iface);
        int SetItem(Guid key, IntPtr value);
        int DeleteItem(Guid key);
        int DeleteAllItems();
        int SetUINT32(Guid key, uint value);
        int SetUINT64(Guid key, long value);
        int SetDouble(Guid key, double value);
        int SetGUID(Guid key, Guid value);
        int SetString(Guid key, [MarshalAs(UnmanagedType.LPWStr)] string value);
        int SetBlob(Guid key, IntPtr buffer, uint size);
        int SetUnknown(Guid key, IntPtr unknown);
        int LockStore();
        int UnlockStore();
        int GetCount(out uint count);
        int GetItemByIndex(uint index, out Guid key, IntPtr value);
        int CopyAllItems(IntPtr dest);
    }

    [ComImport]
    [Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaType : IMFAttributes
    {
        int GetMajorType(out Guid type);
        int IsCompressedFormat(out bool compressed);
        int IsEqual(IMFMediaType other, out int equalsFlags);
        int GetRepresentation(int format, out IntPtr representation);
        int FreeRepresentation(int format, IntPtr representation);
    }

    [ComImport]
    [Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFSample : IMFAttributes
    {
        int GetSampleFlags(out uint flags);
        int SetSampleFlags(uint flags);
        int GetSampleTime(out long time);
        int SetSampleTime(long time);
        int GetSampleDuration(out long duration);
        int SetSampleDuration(long duration);
        int GetBufferCount(out uint count);
        int GetBufferByIndex(uint index, out IMFMediaBuffer buffer);
        int ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        int AddBuffer(IMFMediaBuffer buffer);
        int RemoveBufferByIndex(uint index);
        int RemoveAllBuffers();
        int GetTotalLength(out int length);
        int CopyToBuffer(IMFMediaBuffer buffer);
    }

    [ComImport]
    [Guid("045fa593-8799-42b8-bc8d-8968c6453507")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFMediaBuffer
    {
        int Lock(out byte* data);
        int Unlock();
        int GetCurrentLength(out int length);
        int SetCurrentLength(int length);
        int GetMaxLength(out int length);
    }

    [ComImport]
    [Guid("7fee9e9a-4a89-47a6-899c-b6a53a70fb67")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFActivate : IMFAttributes
    {
        int ActivateObject(Guid iid, out IntPtr unknown);
        int ShutdownObject();
        int DetachObject();
    }

    [ComImport]
    [Guid("bf94c121-5b05-4e6f-8000-ba598961414d")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IMFTransform
    {
        int GetStreamLimits(out uint minIn, out uint maxIn, out uint minOut, out uint maxOut);
        int GetStreamCount(out uint inStreams, out uint outStreams);
        int GetStreamIDs(uint size, IntPtr inIds, IntPtr outIds);
        int GetInputStreamInfo(uint streamId, IntPtr info);
        int GetOutputStreamInfo(uint streamId, out MFT_OUTPUT_STREAM_INFO info);
        int GetAttributes(out IMFAttributes attributes);
        int GetInputStreamAttributes(uint streamId, out IntPtr attributes);
        int GetOutputStreamAttributes(uint streamId, out IntPtr attributes);
        int DeleteInputStream(uint streamId);
        int AddInputStreams(uint count, IntPtr streamIds);
        int GetInputAvailableType(uint streamId, uint index, out IMFMediaType type);
        int GetOutputAvailableType(uint streamId, uint index, out IMFMediaType type);
        int SetInputType(uint streamId, IMFMediaType type, uint flags);
        int SetOutputType(uint streamId, IMFMediaType type, uint flags);
        int GetInputCurrentType(uint streamId, out IMFMediaType type);
        int GetOutputCurrentType(uint streamId, out IMFMediaType type);
        int GetInputStatus(uint streamId, out uint flags);
        int GetOutputStatus(out uint flags);
        int SetOutputBounds(long lower, long upper);
        int ProcessEvent(uint streamId, IntPtr @event);
        int ProcessMessage(int message, IntPtr param);
        int ProcessInput(uint streamId, IMFSample sample, uint flags);
        int ProcessOutput(uint flags, uint count, ref MFT_OUTPUT_DATA_BUFFER samples, out uint status);
    }

    [ComImport]
    [Guid("901db4c7-31ce-41a2-85dc-8fa0bf41b8da")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface ICodecAPI
    {
        int IsSupported(Guid api);
        int IsModifiable(Guid api);
        int GetParameterRange(Guid api, out VARIANT min, out VARIANT max, out VARIANT stepping);
        int GetParameterValues(Guid api, out IntPtr values, out uint count);
        int GetDefaultValue(Guid api, out VARIANT value);
        int GetValue(Guid api, out VARIANT value);
        int SetValue(Guid api, VARIANT value);
        int RegisterForEvent(Guid api, IntPtr userData);
        int UnregisterForEvent(Guid api);
        int SetAllDefaults();
        int SetValueWithNotify(Guid api, VARIANT value, out IntPtr changed, out uint count);
        int SetAllDefaultsWithNotify(out IntPtr changed, out uint count);
        int GetAllSettings(IntPtr stream);
        int SetAllSettings(IntPtr stream);
        int SetAllSettingsWithNotify(IntPtr stream, out IntPtr changed, out uint count);
    }
}
