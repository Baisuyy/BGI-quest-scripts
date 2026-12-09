using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace BetterGenshinImpact.Service.Voice.CosyVoice;

/// <summary>
/// 一个角色的参考音色：预提取的语音 token、mel 特征与 speaker 向量。
/// <para>
/// 文件格式（小端）：
/// <code>
/// magic "SJVF" | version u32 | tokenCount u32 | featFrames u32
/// speaker f32[192] | tokens i32[tokenCount] | feat f16[featFrames*80]
/// </code>
/// 和玩具站点 <c>voices/roles/*.bin</c> 完全一致；特征用半精度存，40KB 就能放下十几秒参考音。
/// </para>
/// </summary>
public sealed class RoleReference
{
    /// <summary>参考特征维度，固定 80 维 mel。</summary>
    public const int FeatureBins = 80;

    /// <summary>说话人向量维度。</summary>
    public const int SpeakerSize = 192;

    private RoleReference(int[] tokens, float[] features, int frames, float[] speaker)
    {
        Tokens = tokens;
        Features = features;
        Frames = frames;
        Speaker = speaker;
    }

    /// <summary>参考语音 token，长度等于参考音时长对应的 token 数。</summary>
    public int[] Tokens { get; }

    /// <summary>mel 特征，按帧优先排列（frames × 80）。</summary>
    public float[] Features { get; }

    /// <summary>特征帧数。</summary>
    public int Frames { get; }

    /// <summary>说话人向量，长度 192。</summary>
    public float[] Speaker { get; }

    /// <summary>
    /// 解析角色音色文件。
    /// </summary>
    /// <param name="data">完整文件字节。</param>
    /// <exception cref="VoiceSynthesisException">文件结构不符合预期。</exception>
    public static RoleReference Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < 16)
        {
            throw new VoiceSynthesisException("角色音色文件过短。");
        }

        if (data[0] != (byte)'S' || data[1] != (byte)'J' || data[2] != (byte)'V' || data[3] != (byte)'F')
        {
            throw new VoiceSynthesisException("角色音色文件头不是 SJVF。");
        }

        var version = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (version != 1)
        {
            throw new VoiceSynthesisException($"不支持的角色音色版本 {version}。");
        }

        var tokenCount = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
        var frames = (int)BinaryPrimitives.ReadUInt32LittleEndian(data[12..]);
        if (tokenCount <= 0 || frames <= 0 || tokenCount > 4096 || frames > 8192)
        {
            throw new VoiceSynthesisException("角色音色里的 token / 帧数不合理。");
        }

        var speakerBytes = SpeakerSize * 4;
        var tokenBytes = tokenCount * 4;
        var featureBytes = frames * FeatureBins * 2;
        var expected = 16 + speakerBytes + tokenBytes + featureBytes;
        if (data.Length < expected)
        {
            throw new VoiceSynthesisException($"角色音色长度不足：期望 {expected}，实际 {data.Length}。");
        }

        var offset = 16;
        var speaker = new float[SpeakerSize];
        for (var i = 0; i < SpeakerSize; i++)
        {
            speaker[i] = BinaryPrimitives.ReadSingleLittleEndian(data[(offset + i * 4)..]);
        }

        offset += speakerBytes;
        var tokens = new int[tokenCount];
        for (var i = 0; i < tokenCount; i++)
        {
            tokens[i] = BinaryPrimitives.ReadInt32LittleEndian(data[(offset + i * 4)..]);
        }

        offset += tokenBytes;
        var features = new float[frames * FeatureBins];
        for (var i = 0; i < features.Length; i++)
        {
            var bits = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + i * 2)..]);
            features[i] = (float)BitConverter.UInt16BitsToHalf(bits);
        }

        return new RoleReference(tokens, features, frames, speaker);
    }

    /// <summary>
    /// 从目录读取角色音色。
    /// </summary>
    /// <param name="path">bin 文件路径。</param>
    public static RoleReference Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new VoiceSynthesisException($"找不到角色音色文件：{path}");
        }

        return Parse(File.ReadAllBytes(path));
    }
}
