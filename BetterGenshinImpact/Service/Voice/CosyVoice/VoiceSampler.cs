using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.Service.Voice.CosyVoice;

/// <summary>
/// 语音 token 采样：top-p 0.8 + top-25 截断，并对最近出现过的 token 做一次排除重抽。
/// <para>
/// 和浏览器端保持一致。纯 argmax 会让韵律变得机械，完全放开又会跑出怪音，
/// 0.8 / 25 是原实现调过的折中。
/// </para>
/// </summary>
internal static class VoiceSampler
{
    /// <summary>
    /// 从 logits 里抽一个 token。
    /// </summary>
    /// <param name="logits">长度为 speechTokens 的 logits。</param>
    /// <param name="limit">本次参与采样的词表大小（前段排除 eos 区）。</param>
    /// <param name="recent">最近生成的 token，命中时换一个。</param>
    /// <param name="random">随机源。</param>
    public static int Sample(ReadOnlySpan<float> logits, int limit, IReadOnlyList<int> recent, Random random)
    {
        limit = Math.Clamp(limit, 1, logits.Length);

        var max = float.NegativeInfinity;
        for (var i = 0; i < limit; i++)
        {
            if (float.IsFinite(logits[i]) && logits[i] > max)
            {
                max = logits[i];
            }
        }

        if (!float.IsFinite(max))
        {
            return 0;
        }

        var probabilities = new double[limit];
        var sum = 0.0;
        for (var i = 0; i < limit; i++)
        {
            var value = Math.Exp(logits[i] - max);
            probabilities[i] = value;
            sum += value;
        }

        if (!(sum > 0))
        {
            return 0;
        }

        // 概率最高的 25 个，再从高到低累计到 80%
        var ranked = Enumerable.Range(0, limit)
            .OrderByDescending(i => probabilities[i])
            .Take(25)
            .ToList();

        var keep = new List<int>(ranked.Count);
        var kept = 0.0;
        foreach (var index in ranked)
        {
            keep.Add(index);
            kept += probabilities[index];
            if (kept >= sum * 0.8)
            {
                break;
            }
        }

        var picked = Pick(keep, probabilities, kept, random);

        if (!recent.Contains(picked))
        {
            return picked;
        }

        // 命中了最近说过的 token，从剩下的里再抽一次，避免结巴式重复
        var rest = 0.0;
        for (var i = 0; i < limit; i++)
        {
            if (!recent.Contains(i))
            {
                rest += probabilities[i];
            }
        }

        if (rest <= 0)
        {
            return picked;
        }

        var target = random.NextDouble() * rest;
        for (var i = 0; i < limit; i++)
        {
            if (recent.Contains(i))
            {
                continue;
            }

            target -= probabilities[i];
            if (target <= 0)
            {
                return i;
            }
        }

        return picked;
    }

    private static int Pick(List<int> candidates, double[] probabilities, double total, Random random)
    {
        var target = random.NextDouble() * total;
        var last = candidates[^1];
        foreach (var index in candidates)
        {
            target -= probabilities[index];
            if (target <= 0)
            {
                return index;
            }
        }

        return last;
    }
}
