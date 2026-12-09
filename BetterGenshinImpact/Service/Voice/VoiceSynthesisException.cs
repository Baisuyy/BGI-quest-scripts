using System;

namespace BetterGenshinImpact.Service.Voice;

/// <summary>
/// 语音合成失败：模型缺失、文本不可读、音频服务不可用等。
/// </summary>
public sealed class VoiceSynthesisException(string message, Exception? inner = null) : Exception(message, inner);
