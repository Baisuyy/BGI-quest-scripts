using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.Service.Voice.CosyVoice;

/// <summary>
/// Qwen2 的 BPE 分词器（byte-level），只实现推理需要的编码方向。
/// <para>
/// 和 HuggingFace 的 <c>Qwen2Tokenizer</c> 对齐：先按固定正则切分，再把 UTF-8 字节
/// 映射到可见字符，最后按 merges 的优先级合并。特殊 token（<c>&lt;|endofprompt|&gt;</c> 等）
/// 先整体替换，不参与 BPE。
/// </para>
/// </summary>
public sealed class Qwen2BpeTokenizer
{
    /// <summary>Qwen2 预分词正则，与上游 tokenizer.json 中的 pattern 一致。</summary>
    private static readonly Regex Pattern = new(
        @"'(?:[sStTmMdD]|[rR][eE]|[vV][eE]|[lL][lL])|[^\r\n\p{L}\p{N}]?\p{L}+|\p{N}| ?[^\s\p{L}\p{N}]+[\r\n]*|\s*[\r\n]+|\s+(?!\S)|\s+",
        RegexOptions.Compiled);

    private static readonly Dictionary<byte, char> ByteEncoder = BuildByteEncoder();

    private readonly Dictionary<string, int> _vocab;

    private readonly Dictionary<string, int> _ranks = new(StringComparer.Ordinal);

    private readonly Dictionary<string, int> _special = new(StringComparer.Ordinal);

    private readonly Regex? _specialPattern;

    private readonly int _unkId;

    private Qwen2BpeTokenizer(Dictionary<string, int> vocab, string merges, Dictionary<string, int>? special)
    {
        _vocab = vocab;
        var rank = 0;
        foreach (var raw in merges.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#version:", StringComparison.Ordinal))
            {
                continue;
            }

            var space = line.IndexOf(' ');
            if (space <= 0 || space == line.Length - 1)
            {
                continue;
            }

            _ranks[line] = rank++;
        }

        if (special is not null)
        {
            foreach (var pair in special)
            {
                _special[pair.Key] = pair.Value;
            }
        }

        _unkId = _vocab.TryGetValue("<|endoftext|>", out var unk) ? unk : 151643;

        if (_special.Count > 0)
        {
            var alternatives = _special.Keys
                .OrderByDescending(k => k.Length)
                .Select(Regex.Escape);
            _specialPattern = new Regex(string.Join("|", alternatives), RegexOptions.Compiled);
        }
    }

    /// <summary>
    /// 从模型目录加载分词器。
    /// </summary>
    /// <param name="modelRoot">包含 <c>tokenizer/</c> 的模型根目录。</param>
    public static Qwen2BpeTokenizer Load(string modelRoot)
    {
        var dir = Path.Combine(modelRoot, "tokenizer");
        var vocabPath = Path.Combine(dir, "vocab.json");
        var mergesPath = Path.Combine(dir, "merges.txt");
        if (!File.Exists(vocabPath) || !File.Exists(mergesPath))
        {
            throw new VoiceSynthesisException("分词器文件缺失，请重新下载语音模型。");
        }

        var vocab = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(vocabPath))
            ?? throw new VoiceSynthesisException("vocab.json 解析失败。");

        Dictionary<string, int>? special = null;
        var configPath = Path.Combine(dir, "tokenizer_config.json");
        if (File.Exists(configPath))
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(configPath));
                if (document.RootElement.TryGetProperty("added_tokens_decoder", out var added))
                {
                    special = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var token in added.EnumerateObject())
                    {
                        if (int.TryParse(token.Name, out var id)
                            && token.Value.TryGetProperty("content", out var content)
                            && content.GetString() is { Length: > 0 } text)
                        {
                            special[text] = id;
                        }
                    }
                }
            }
            catch (Exception)
            {
                special = null;
            }
        }

        return new Qwen2BpeTokenizer(vocab, File.ReadAllText(mergesPath), special);
    }

    /// <summary>
    /// 编码一段文本。
    /// </summary>
    public int[] Encode(string text)
    {
        var result = new List<int>();
        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var position = 0;
        if (_specialPattern is not null)
        {
            foreach (Match match in _specialPattern.Matches(text))
            {
                if (match.Index > position)
                {
                    EncodePlain(text[position..match.Index], result);
                }

                if (_special.TryGetValue(match.Value, out var id))
                {
                    result.Add(id);
                }

                position = match.Index + match.Length;
            }
        }

        if (position < text.Length)
        {
            EncodePlain(text[position..], result);
        }

        return result.ToArray();
    }

    private void EncodePlain(string text, List<int> output)
    {
        foreach (Match match in Pattern.Matches(text))
        {
            var piece = match.Value;
            if (piece.Length == 0)
            {
                continue;
            }

            var bytes = Encoding.UTF8.GetBytes(piece);
            var builder = new StringBuilder(bytes.Length);
            foreach (var b in bytes)
            {
                builder.Append(ByteEncoder[b]);
            }

            foreach (var merged in Merge(builder.ToString()))
            {
                output.Add(_vocab.TryGetValue(merged, out var id) ? id : _unkId);
            }
        }
    }

    private List<string> Merge(string word)
    {
        var symbols = new List<string>(word.Length);
        foreach (var c in word)
        {
            symbols.Add(c.ToString());
        }

        if (symbols.Count <= 1)
        {
            return symbols;
        }

        while (symbols.Count > 1)
        {
            var bestRank = int.MaxValue;
            var bestIndex = -1;
            for (var i = 0; i < symbols.Count - 1; i++)
            {
                var key = symbols[i] + " " + symbols[i + 1];
                if (_ranks.TryGetValue(key, out var rank) && rank < bestRank)
                {
                    bestRank = rank;
                    bestIndex = i;
                }
            }

            if (bestIndex < 0)
            {
                break;
            }

            symbols[bestIndex] = symbols[bestIndex] + symbols[bestIndex + 1];
            symbols.RemoveAt(bestIndex + 1);
        }

        return symbols;
    }

    private static Dictionary<byte, char> BuildByteEncoder()
    {
        var direct = new List<int>();
        for (var i = 33; i <= 126; i++)
        {
            direct.Add(i);
        }

        for (var i = 161; i <= 172; i++)
        {
            direct.Add(i);
        }

        for (var i = 174; i <= 255; i++)
        {
            direct.Add(i);
        }

        var codePoints = new List<int>(direct);
        var extra = 0;
        for (var i = 0; i < 256; i++)
        {
            if (!direct.Contains(i))
            {
                direct.Add(i);
                codePoints.Add(256 + extra);
                extra++;
            }
        }

        var map = new Dictionary<byte, char>(256);
        for (var i = 0; i < direct.Count; i++)
        {
            map[(byte)direct[i]] = (char)codePoints[i];
        }

        return map;
    }
}
