using System;

namespace BetterGenshinImpact.Service.RemoteAccess;

/// <summary>
/// 远程回传 UDP 视频包：16 字节定长头（小端）+ 分片负载。
/// 与协议文档、服务器中继和安卓 App 的实现保持一致。
/// </summary>
public static class RemoteUdpPacket
{
    /// <summary>
    /// 包头长度。
    /// </summary>
    public const int HeaderSize = 16;

    /// <summary>
    /// 协议版本。
    /// </summary>
    public const byte Version = 1;

    /// <summary>
    /// 单个分片负载上限（留出隧道/MTU 余量）。
    /// </summary>
    public const int MaxFragmentPayload = 1200;

    // 包类型
    public const byte TypeProbe = 0;
    public const byte TypeVideo = 1;
    public const byte TypeKeyframeReq = 2;
    public const byte TypeStats = 3;
    public const byte TypeBye = 4;

    // flags
    public const byte FlagKeyframe = 0x01;

    /// <summary>
    /// 构造一个视频包（单分片），返回拼好的字节。
    /// </summary>
    public static byte[] BuildVideo(uint streamSeq, ushort fragIndex, ushort fragCount,
        bool keyframe, byte session, ReadOnlySpan<byte> payload)
    {
        var packet = new byte[HeaderSize + payload.Length];
        WriteHeader(packet, TypeVideo, streamSeq, fragIndex, fragCount, payload.Length,
            keyframe ? FlagKeyframe : (byte)0, session);
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    /// <summary>
    /// 构造控制包（probe / keyframe_req / stats / bye）。
    /// </summary>
    public static byte[] BuildControl(byte type, byte session, ReadOnlySpan<byte> payload = default)
    {
        var packet = new byte[HeaderSize + payload.Length];
        WriteHeader(packet, type, 0, 0, 1, payload.Length, 0, session);
        payload.CopyTo(packet.AsSpan(HeaderSize));
        return packet;
    }

    /// <summary>
    /// 把一个 probe 的 8 字节随机数写入目标缓冲。
    /// </summary>
    public static void WriteProbePayload(Span<byte> target, ulong random)
    {
        target[0] = (byte)random;
        target[1] = (byte)(random >> 8);
        target[2] = (byte)(random >> 16);
        target[3] = (byte)(random >> 24);
        target[4] = (byte)(random >> 32);
        target[5] = (byte)(random >> 40);
        target[6] = (byte)(random >> 48);
        target[7] = (byte)(random >> 56);
    }

    private static void WriteHeader(byte[] packet, byte type, uint streamSeq, ushort fragIndex,
        ushort fragCount, int payloadLen, byte flags, byte session)
    {
        packet[0] = (byte)'B';
        packet[1] = (byte)'R';
        packet[2] = Version;
        packet[3] = type;
        packet[4] = (byte)streamSeq;
        packet[5] = (byte)(streamSeq >> 8);
        packet[6] = (byte)(streamSeq >> 16);
        packet[7] = (byte)(streamSeq >> 24);
        packet[8] = (byte)fragIndex;
        packet[9] = (byte)(fragIndex >> 8);
        packet[10] = (byte)fragCount;
        packet[11] = (byte)(fragCount >> 8);
        packet[12] = (byte)payloadLen;
        packet[13] = (byte)(payloadLen >> 8);
        packet[14] = flags;
        packet[15] = session;
    }

    /// <summary>
    /// 解析包头；不合法（magic/版本/payload 长度不符）返回 null。
    /// </summary>
    public static RemoteUdpHeader? ParseHeader(ReadOnlySpan<byte> data)
    {
        if (data.Length < HeaderSize)
        {
            return null;
        }

        if (data[0] != (byte)'B' || data[1] != (byte)'R' || data[2] != Version)
        {
            return null;
        }

        ushort payloadLen = (ushort)(data[12] | data[13] << 8);
        if (data.Length != HeaderSize + payloadLen)
        {
            return null;
        }

        return new RemoteUdpHeader
        {
            Type = data[3],
            StreamSeq = (uint)(data[4] | data[5] << 8 | data[6] << 16 | data[7] << 24),
            FragIndex = (ushort)(data[8] | data[9] << 8),
            FragCount = (ushort)(data[10] | data[11] << 8),
            Flags = data[14],
            Session = data[15],
        };
    }
}

/// <summary>
/// 解析后的 UDP 包头。
/// </summary>
public sealed class RemoteUdpHeader
{
    public byte Type { get; init; }
    public uint StreamSeq { get; init; }
    public ushort FragIndex { get; init; }
    public ushort FragCount { get; init; }
    public byte Flags { get; init; }
    public byte Session { get; init; }

    public bool IsKeyframe => (Flags & RemoteUdpPacket.FlagKeyframe) != 0;
}

/// <summary>
/// 把一帧 Annex-B 数据按 MTU 分片。
/// </summary>
public static class RemoteUdpFragments
{
    /// <summary>
    /// 产出一个视频帧的全部分片包。
    /// </summary>
    public static byte[][] Packetize(uint streamSeq, byte session, ReadOnlySpan<byte> annexB, bool keyframe)
    {
        if (annexB.Length == 0)
        {
            return Array.Empty<byte[]>();
        }

        int fragCount = (annexB.Length + RemoteUdpPacket.MaxFragmentPayload - 1) / RemoteUdpPacket.MaxFragmentPayload;
        var packets = new byte[fragCount][];
        for (int i = 0; i < fragCount; i++)
        {
            int offset = i * RemoteUdpPacket.MaxFragmentPayload;
            int len = Math.Min(RemoteUdpPacket.MaxFragmentPayload, annexB.Length - offset);
            packets[i] = RemoteUdpPacket.BuildVideo(streamSeq, (ushort)i, (ushort)fragCount,
                keyframe, session, annexB.Slice(offset, len));
        }

        return packets;
    }
}
