using System;

namespace BetterGenshinImpact.Core.Music;

/// <summary>播放引擎的播放状态。</summary>
public enum MusicPlaybackState
{
    /// <summary>停止或没有打开文件。</summary>
    Stopped,

    /// <summary>正在播放。</summary>
    Playing,

    /// <summary>已暂停。</summary>
    Paused,
}

/// <summary>
/// 内置音乐播放器的音频引擎（可插拔能力）。
/// <para>
/// 播放器页面、播放列表、热键与配置都不关心具体实现，只通过这个接口控制播放。
/// 用户可以到插件页「功能选择」里把引擎换成插件提供的实现；切换后当前文件由新实现重新打开（播放器服务负责）。
/// </para>
/// <para>
/// 实现必须线程安全：播放器服务的计时器每 200ms 读取状态和进度，界面线程可能同时调用播放/暂停/跳转。
/// </para>
/// </summary>
[Pluggable("music_engine", "音乐播放引擎", Description = "内置音乐播放器播放本地音频时使用的引擎，替换后播放列表和控制方式保持不变。")]
public interface IMusicPlayerEngine
{
    /// <summary>当前打开的文件绝对路径；没有打开文件时为 null。</summary>
    string? CurrentSource { get; }

    /// <summary>当前播放状态。</summary>
    MusicPlaybackState State { get; }

    /// <summary>
    /// 是否已经自然播放到结尾（不是手动停止）。
    /// <para>播放器服务在播放状态下轮询此属性，为 true 时按循环模式自动切歌；打开新文件、跳转位置或停止后应复位为 false。</para>
    /// </summary>
    bool ReachedEnd { get; }

    /// <summary>当前文件总时长；没有打开文件时为 <see cref="TimeSpan.Zero" />。</summary>
    TimeSpan Duration { get; }

    /// <summary>当前播放位置，赋值即跳转（超出范围时夹到 0..Duration）。</summary>
    TimeSpan Position { get; set; }

    /// <summary>音量，取值范围 0 到 1。</summary>
    float Volume { get; set; }

    /// <summary>打开一个本地音频文件并准备播放；已有文件会被停止并替换。</summary>
    /// <param name="path">音频文件绝对路径。</param>
    void Open(string path);

    /// <summary>开始或继续播放当前文件；已播完时从头开始。</summary>
    void Play();

    /// <summary>暂停当前播放。</summary>
    void Pause();

    /// <summary>停止播放并释放当前文件。</summary>
    void Stop();
}
