using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace BetterGenshinImpact.Service.Voice.CosyVoice;

/// <summary>
/// 声学模块：把语音 token 变成 24kHz 波形。
/// <para>
/// 三段式，和上游一致：<c>flow_pre</c> 把 token 扩展成 mel 均值与说话人特征，
/// <c>flow_dit</c> 用 10 步流匹配把噪声搬到 mel，<c>hift</c> 把 mel 还原成波形。
/// </para>
/// </summary>
internal sealed class CosyVoiceFlow : IDisposable
{
    private readonly InferenceSession _pre;

    private readonly InferenceSession _dit;

    private readonly InferenceSession _hift;

    private readonly CosyVoiceConfig _config;

    public CosyVoiceFlow(InferenceSession pre, InferenceSession dit, InferenceSession hift, CosyVoiceConfig config)
    {
        _pre = pre;
        _dit = dit;
        _hift = hift;
        _config = config;
    }

    /// <summary>
    /// 合成波形。
    /// </summary>
    /// <param name="tokens">LLM 生成的语音 token。</param>
    /// <param name="role">角色参考音色。</param>
    /// <param name="speed">语速倍率。</param>
    /// <param name="seed">随机种子。</param>
    /// <returns>[-1,1] 区间的 PCM 采样，24kHz 单声道。</returns>
    public float[] Run(IReadOnlyList<int> tokens, RoleReference role, double speed, int seed)
    {
        var random = new Random(seed);
        var tokenTensor = new DenseTensor<long>(new[] { 1, tokens.Count });
        for (var i = 0; i < tokens.Count; i++)
        {
            tokenTensor[0, i] = tokens[i];
        }

        var promptToken = new DenseTensor<long>(new[] { 1, role.Tokens.Length });
        for (var i = 0; i < role.Tokens.Length; i++)
        {
            promptToken[0, i] = role.Tokens[i];
        }

        var speaker = new DenseTensor<float>(new[] { 1, RoleReference.SpeakerSize });
        for (var i = 0; i < RoleReference.SpeakerSize; i++)
        {
            speaker[0, i] = role.Speaker[i];
        }

        using var preResult = _pre.Run(
        [
            NamedOnnxValue.CreateFromTensor("token", tokenTensor),
            NamedOnnxValue.CreateFromTensor("prompt_token", promptToken),
            NamedOnnxValue.CreateFromTensor("embedding", speaker)
        ]);

        var mu = preResult.FirstOrDefault(r => r.Name == "mu")?.AsTensor<float>()
            ?? throw new VoiceSynthesisException("flow_pre 没有返回 mu。");
        var spks = preResult.FirstOrDefault(r => r.Name == "spks")?.AsTensor<float>()
            ?? throw new VoiceSynthesisException("flow_pre 没有返回 spks。");

        var dims = mu.Dimensions.ToArray();
        var melLength = dims[2];
        var promptFrames = role.Frames;

        // 条件特征：参考音的 mel 铺到时间轴前面，后面补零
        var cond = new float[80 * melLength];
        var copyFrames = Math.Min(promptFrames, melLength);
        for (var bin = 0; bin < 80; bin++)
        {
            for (var frame = 0; frame < copyFrames; frame++)
            {
                cond[bin * melLength + frame] = role.Features[frame * 80 + bin];
            }
        }

        var x = new float[80 * melLength];
        for (var i = 0; i < x.Length; i++)
        {
            x[i] = (float)NextGaussian(random);
        }

        var maskData = new float[2 * melLength];
        Array.Fill(maskData, 1f);

        var muData = new float[2 * 80 * melLength];
        for (var batch = 0; batch < 2; batch++)
        {
            for (var bin = 0; bin < 80; bin++)
            {
                for (var frame = 0; frame < melLength; frame++)
                {
                    muData[batch * 80 * melLength + bin * melLength + frame] = mu[0, bin, frame];
                }
            }
        }

        var spksData = new float[2 * 80];
        for (var batch = 0; batch < 2; batch++)
        {
            for (var bin = 0; bin < 80; bin++)
            {
                spksData[batch * 80 + bin] = spks[0, bin];
            }
        }

        var condData = new float[2 * 80 * melLength];
        Array.Copy(cond, 0, condData, 0, cond.Length);
        Array.Copy(cond, 0, condData, cond.Length, cond.Length);

        var steps = Math.Max(1, _config.DitSteps);
        var cfg = (float)_config.CfgRate;
        var xInput = new float[2 * 80 * melLength];

        for (var step = 0; step < steps; step++)
        {
            var t0 = 1.0 - Math.Cos(step / (double)steps * 0.5 * Math.PI);
            var t1 = 1.0 - Math.Cos((step + 1) / (double)steps * 0.5 * Math.PI);
            var dt = t1 - t0;

            Array.Copy(x, 0, xInput, 0, x.Length);
            Array.Copy(x, 0, xInput, x.Length, x.Length);

            using var ditResult = _dit.Run(
            [
                NamedOnnxValue.CreateFromTensor("x", new DenseTensor<float>(xInput.AsMemory(), new[] { 2, 80, melLength })),
                NamedOnnxValue.CreateFromTensor("mask", new DenseTensor<float>(maskData.AsMemory(), new[] { 2, 1, melLength })),
                NamedOnnxValue.CreateFromTensor("mu", new DenseTensor<float>(muData.AsMemory(), new[] { 2, 80, melLength })),
                NamedOnnxValue.CreateFromTensor("t", new DenseTensor<float>(new[] { (float)t0, (float)t0 }.AsMemory(), new[] { 2 })),
                NamedOnnxValue.CreateFromTensor("spks", new DenseTensor<float>(spksData.AsMemory(), new[] { 2, 80 })),
                NamedOnnxValue.CreateFromTensor("cond", new DenseTensor<float>(condData.AsMemory(), new[] { 2, 80, melLength }))
            ]);

            var output = ditResult.FirstOrDefault(r => r.Name == "estimator_out")?.AsTensor<float>()
                ?? throw new VoiceSynthesisException("flow_dit 没有返回 estimator_out。");

            var total = 80 * melLength;
            for (var i = 0; i < total; i++)
            {
                var positive = output[0, i / melLength, i % melLength];
                var negative = output[1, i / melLength, i % melLength];
                x[i] += (float)dt * ((1 + cfg) * positive - cfg * negative);
            }
        }

        // 去掉参考音占用的前 promptFrames 帧
        var outFrames = Math.Max(1, melLength - promptFrames);
        var mel = new float[80 * outFrames];
        for (var bin = 0; bin < 80; bin++)
        {
            for (var frame = 0; frame < outFrames; frame++)
            {
                mel[bin * outFrames + frame] = x[bin * melLength + promptFrames + frame];
            }
        }

        var targetFrames = outFrames;
        if (Math.Abs(speed - 1.0) > 0.01 && speed > 0.1)
        {
            targetFrames = Math.Max(4, (int)Math.Round(outFrames / speed));
            mel = Resample(mel, 80, outFrames, targetFrames);
        }

        var noise = new float[(long)targetFrames * 480 * 9];
        for (var i = 0; i < noise.Length; i++)
        {
            noise[i] = (float)NextGaussian(random);
        }

        using var hiftResult = _hift.Run(
        [
            NamedOnnxValue.CreateFromTensor("mel", new DenseTensor<float>(mel.AsMemory(), new[] { 1, 80, targetFrames })),
            NamedOnnxValue.CreateFromTensor(
                "noise",
                new DenseTensor<float>(noise.AsMemory(), new[] { 1, targetFrames * 480, 9 }))
        ]);

        var audio = hiftResult.FirstOrDefault(r => r.Name == "audio")?.AsTensor<float>()
            ?? throw new VoiceSynthesisException("hift 没有返回音频。");

        var samples = new float[audio.Dimensions[1]];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = Math.Clamp(audio[0, i], -1f, 1f);
        }

        return samples;
    }

    /// <summary>
    /// 线性重采样 mel 的时间轴，用于语速调节。
    /// </summary>
    private static float[] Resample(float[] input, int bins, int sourceFrames, int targetFrames)
    {
        var output = new float[bins * targetFrames];
        var step = targetFrames > 1 ? (sourceFrames - 1.0) / (targetFrames - 1) : 0;
        for (var frame = 0; frame < targetFrames; frame++)
        {
            var position = frame * step;
            var left = (int)Math.Floor(position);
            var right = Math.Min(sourceFrames - 1, left + 1);
            var weight = position - left;
            for (var bin = 0; bin < bins; bin++)
            {
                var a = input[bin * sourceFrames + left];
                var b = input[bin * sourceFrames + right];
                output[bin * targetFrames + frame] = (float)(a * (1 - weight) + b * weight);
            }
        }

        return output;
    }

    private static double NextGaussian(Random random)
    {
        var u1 = 1.0 - random.NextDouble();
        var u2 = random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _pre.Dispose();
        _dit.Dispose();
        _hift.Dispose();
    }

    /// <summary>
    /// 把 PCM 采样写成 16bit 单声道 WAV。
    /// </summary>
    public static byte[] ToWav(ReadOnlySpan<float> samples, int sampleRate)
    {
        var dataBytes = samples.Length * 2;
        var buffer = new byte[44 + dataBytes];
        var span = buffer.AsSpan();

        BinaryPrimitives.WriteInt32LittleEndian(span[0..], 0x46464952); // RIFF
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], 36 + dataBytes);
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], 0x45564157); // WAVE
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], 0x20746D66); // fmt 
        BinaryPrimitives.WriteInt32LittleEndian(span[16..], 16);
        BinaryPrimitives.WriteInt16LittleEndian(span[20..], 1);          // PCM
        BinaryPrimitives.WriteInt16LittleEndian(span[22..], 1);          // 单声道
        BinaryPrimitives.WriteInt32LittleEndian(span[24..], sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(span[28..], sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[32..], 2);
        BinaryPrimitives.WriteInt16LittleEndian(span[34..], 16);
        BinaryPrimitives.WriteInt32LittleEndian(span[36..], 0x61746164); // data
        BinaryPrimitives.WriteInt32LittleEndian(span[40..], dataBytes);

        for (var i = 0; i < samples.Length; i++)
        {
            var value = (short)Math.Clamp(samples[i] * 32767f, short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(span[(44 + i * 2)..], value);
        }

        return buffer;
    }
}
