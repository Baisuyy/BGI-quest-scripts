namespace BetterGenshinImpact.Service.Voice;

/// <summary>
/// 一段合成好的语音。
/// </summary>
/// <param name="Audio">音频字节。</param>
/// <param name="FileName">发送时用的文件名，QQ 靠后缀判断类型。</param>
/// <param name="ContentType">MIME 类型。</param>
/// <param name="DurationSeconds">时长，秒。</param>
public sealed record VoiceClip(byte[] Audio, string FileName, string ContentType, double DurationSeconds);
