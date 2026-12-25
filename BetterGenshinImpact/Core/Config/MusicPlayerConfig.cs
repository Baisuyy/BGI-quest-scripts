using System;
using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BetterGenshinImpact.Core.Config;

/// <summary>
/// 内置音乐播放器的循环模式。用字符串常量保存，避免配置文件里写进枚举序号。
/// </summary>
public static class MusicRepeatModes
{
    /// <summary>顺序播放，列表放完回到第一首继续。</summary>
    public const string Sequence = "Sequence";

    /// <summary>单曲循环。</summary>
    public const string Single = "Single";

    /// <summary>随机播放。</summary>
    public const string Shuffle = "Shuffle";
}

/// <summary>
/// 内置音乐播放器配置（配置根 <see cref="AllConfig.MusicPlayerConfig" />）。
/// 播放列表只保存文件绝对路径，不复制音频文件。
/// </summary>
[Serializable]
public partial class MusicPlayerConfig : ObservableObject
{
    /// <summary>音量，0 到 1。</summary>
    [ObservableProperty]
    private double _volume = 0.8;

    /// <summary>循环模式：<see cref="MusicRepeatModes" /> 中的常量。</summary>
    [ObservableProperty]
    private string _repeatMode = MusicRepeatModes.Sequence;

    /// <summary>播放列表（本地音频文件绝对路径）。</summary>
    [ObservableProperty]
    private ObservableCollection<string> _playlist = [];

    /// <summary>当前曲目在播放列表中的下标；-1 表示没有选中。</summary>
    [ObservableProperty]
    private int _lastIndex = -1;
}
