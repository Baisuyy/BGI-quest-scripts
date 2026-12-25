using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Config;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Core.Music;

/// <summary>
/// 内置音乐播放器的业务层：维护播放列表、当前曲目、循环模式和播放状态。
/// <para>
/// 真正的播放交给可插拔能力 <see cref="IMusicPlayerEngine" />（默认内置 NAudio 实现）；
/// 这里用 200ms 的 <see cref="DispatcherTimer" /> 刷新进度，并在播放到结尾时按循环模式自动切歌。
/// 页面只负责展示和转发用户操作，切到别的页面不会影响播放。
/// </para>
/// </summary>
public sealed class MusicPlayerService : IDisposable
{
    /// <summary>文件对话框与拖放时接受的音频扩展名（Windows Media Foundation 支持的范围）。</summary>
    public static readonly string[] SupportedExtensions =
        [".mp3", ".flac", ".wav", ".m4a", ".aac", ".wma", ".aiff"];

    private readonly IMusicPlayerEngine _engine;
    private readonly MusicPlayerConfig _config;
    private readonly ILogger<MusicPlayerService> _logger;
    private readonly DispatcherTimer _timer;
    private bool _disposed;

    /// <summary>
    /// 播放状态、进度、曲目或循环模式变化时触发。
    /// 在创建服务时的线程（界面线程）上调用，页面据此刷新显示。
    /// </summary>
    public event EventHandler? Changed;

    public MusicPlayerService(IMusicPlayerEngine engine, AllConfig allConfig, ILogger<MusicPlayerService> logger)
    {
        _engine = engine;
        _config = allConfig.MusicPlayerConfig;
        _logger = logger;

        // 上次保存的曲目下标可能已失效（列表被外部改过），这里校正一次
        if (Playlist.Count == 0)
        {
            _config.LastIndex = -1;
        }
        else if (_config.LastIndex < 0 || _config.LastIndex >= Playlist.Count)
        {
            _config.LastIndex = 0;
        }

        _engine.Volume = (float)Math.Clamp(_config.Volume, 0, 1);

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200),
        };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    /// <summary>播放列表（本地音频文件绝对路径），与配置里的列表是同一个对象，改动会自动保存。</summary>
    public ObservableCollection<string> Playlist => _config.Playlist;

    /// <summary>当前循环模式，<see cref="MusicRepeatModes" /> 中的常量。</summary>
    public string RepeatMode
    {
        get => NormalizeRepeatMode(_config.RepeatMode);
        set
        {
            var mode = NormalizeRepeatMode(value);
            if (string.Equals(_config.RepeatMode, mode, StringComparison.Ordinal))
            {
                return;
            }

            _config.RepeatMode = mode;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>当前播放状态。</summary>
    public MusicPlaybackState State => _engine.State;

    /// <summary>当前曲目在播放列表中的下标；没有选中时为 -1。</summary>
    public int CurrentIndex => _config.LastIndex >= 0 && _config.LastIndex < Playlist.Count ? _config.LastIndex : -1;

    /// <summary>当前曲目路径；没有选中时为 null。</summary>
    public string? CurrentTrack => CurrentIndex is var index and >= 0 ? Playlist[index] : null;

    /// <summary>当前播放位置。</summary>
    public TimeSpan Position => _engine.Position;

    /// <summary>当前文件总时长。</summary>
    public TimeSpan Duration => _engine.Duration;

    /// <summary>当前是否正在播放。</summary>
    public bool IsPlaying => _engine.State == MusicPlaybackState.Playing;

    /// <summary>音量，0 到 1。</summary>
    public double Volume
    {
        get => Math.Clamp(_config.Volume, 0, 1);
        set
        {
            var volume = Math.Clamp(value, 0, 1);
            _engine.Volume = (float)volume;
            if (Math.Abs(_config.Volume - volume) < 0.0001)
            {
                return;
            }

            _config.Volume = volume;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>最近一次打开文件失败的原因；正常时为空字符串。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>循环模式对应的中文说明。</summary>
    public static string DescribeRepeatMode(string? mode) => NormalizeRepeatMode(mode) switch
    {
        MusicRepeatModes.Single => "单曲循环",
        MusicRepeatModes.Shuffle => "随机播放",
        _ => "顺序播放",
    };

    /// <summary>循环模式按「顺序 → 单曲 → 随机 → 顺序」切换。</summary>
    public string CycleRepeatMode()
    {
        var next = NormalizeRepeatMode(_config.RepeatMode) switch
        {
            MusicRepeatModes.Sequence => MusicRepeatModes.Single,
            MusicRepeatModes.Single => MusicRepeatModes.Shuffle,
            _ => MusicRepeatModes.Sequence,
        };
        RepeatMode = next;
        return next;
    }

    /// <summary>播放指定下标的曲目；打开失败时记录 <see cref="LastError" /> 并返回 false。</summary>
    public bool PlayAt(int index)
    {
        if (index < 0 || index >= Playlist.Count)
        {
            return false;
        }

        var path = Playlist[index];
        try
        {
            // 引擎可能刚被切换成新实例，音量需要重新同步
            _engine.Volume = (float)Volume;
            _engine.Open(path);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "打开音频失败：{Path}", path);
            LastError = $"无法播放「{Path.GetFileName(path)}」：{e.Message}";
            Changed?.Invoke(this, EventArgs.Empty);
            return false;
        }

        _engine.Play();
        _config.LastIndex = index;
        LastError = "";
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>播放/暂停切换：没有打开曲目时从当前下标开始播放。</summary>
    public void PlayPause()
    {
        switch (_engine.State)
        {
            case MusicPlaybackState.Playing:
                _engine.Pause();
                break;
            case MusicPlaybackState.Paused:
                _engine.Play();
                break;
            default:
                if (Playlist.Count == 0)
                {
                    return;
                }

                PlayAt(CurrentIndex >= 0 ? CurrentIndex : 0);
                return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>下一首（按循环模式）。</summary>
    public bool Next()
    {
        var next = PickNext(CurrentIndex, backwards: false);
        return next >= 0 && PlayAt(next);
    }

    /// <summary>上一首：播放超过 3 秒时先回到本首开头，否则按循环模式切到上一首。</summary>
    public bool Previous()
    {
        if (CurrentIndex >= 0 && _engine.State != MusicPlaybackState.Stopped &&
            _engine.Position > TimeSpan.FromSeconds(3))
        {
            _engine.Position = TimeSpan.Zero;
            Changed?.Invoke(this, EventArgs.Empty);
            return true;
        }

        var previous = PickNext(CurrentIndex, backwards: true);
        return previous >= 0 && PlayAt(previous);
    }

    /// <summary>停止播放并释放当前文件，保留当前曲目下标。</summary>
    public void Stop()
    {
        _engine.Stop();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>把播放位置跳到指定时间。</summary>
    public void Seek(TimeSpan position)
    {
        if (_engine.CurrentSource is null)
        {
            return;
        }

        _engine.Position = position < TimeSpan.Zero ? TimeSpan.Zero : position;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 把文件、文件夹（递归）里的支持格式加入播放列表，跳过不支持的格式和已在列表中的路径。
    /// </summary>
    /// <returns>实际加入的数量。</returns>
    public int AddPaths(IEnumerable<string> paths)
    {
        var added = 0;
        var seen = new HashSet<string>(Playlist, StringComparer.OrdinalIgnoreCase);

        void AddFile(string file)
        {
            if (!IsSupportedAudio(file))
            {
                return;
            }

            var full = Path.GetFullPath(file);
            if (seen.Add(full))
            {
                Playlist.Add(full);
                added++;
            }
        }

        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(raw);
                if (Directory.Exists(full))
                {
                    foreach (var file in Directory
                                 .EnumerateFiles(full, "*.*", SearchOption.AllDirectories)
                                 .OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                    {
                        AddFile(file);
                    }
                }
                else if (File.Exists(full))
                {
                    AddFile(full);
                }
            }
            catch (Exception e)
            {
                _logger.LogWarning(e, "扫描音频路径失败：{Path}", raw);
            }
        }

        if (added > 0)
        {
            if (_config.LastIndex < 0 || _config.LastIndex >= Playlist.Count)
            {
                _config.LastIndex = 0;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        return added;
    }

    /// <summary>移除指定下标的曲目；移除的是当前曲目时停止播放。</summary>
    public void RemoveAt(int index)
    {
        if (index < 0 || index >= Playlist.Count)
        {
            return;
        }

        var isCurrent = index == _config.LastIndex;
        if (isCurrent)
        {
            _engine.Stop();
            _config.LastIndex = -1;
        }
        else if (index < _config.LastIndex)
        {
            _config.LastIndex--;
        }

        Playlist.RemoveAt(index);

        if (_config.LastIndex >= Playlist.Count)
        {
            _config.LastIndex = Playlist.Count - 1;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>停止播放并清空播放列表。</summary>
    public void ClearPlaylist()
    {
        _engine.Stop();
        Playlist.Clear();
        _config.LastIndex = -1;
        LastError = "";
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>是否为播放器支持的音频格式（按扩展名判断）。</summary>
    public static bool IsSupportedAudio(string path)
    {
        var extension = Path.GetExtension(path);
        return !string.IsNullOrEmpty(extension) &&
               SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    private static string NormalizeRepeatMode(string? mode)
    {
        return mode switch
        {
            MusicRepeatModes.Single => MusicRepeatModes.Single,
            MusicRepeatModes.Shuffle => MusicRepeatModes.Shuffle,
            _ => MusicRepeatModes.Sequence,
        };
    }

    private int PickNext(int current, bool backwards)
    {
        var count = Playlist.Count;
        if (count == 0)
        {
            return -1;
        }

        if (count == 1)
        {
            return 0;
        }

        if (RepeatMode == MusicRepeatModes.Shuffle && !backwards)
        {
            // 随机：从当前往后随机偏移 1..count-1，保证不重复当前这首
            var offset = Random.Shared.Next(1, count);
            return ((current < 0 ? 0 : current) + offset) % count;
        }

        if (RepeatMode == MusicRepeatModes.Shuffle)
        {
            var offset = Random.Shared.Next(1, count);
            return ((current < 0 ? 0 : current) - offset + count * 2) % count;
        }

        if (current < 0)
        {
            return backwards ? count - 1 : 0;
        }

        return backwards ? (current - 1 + count) % count : (current + 1) % count;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (_engine.ReachedEnd)
            {
                HandleTrackEnded();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "音乐播放器状态轮询失败");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void HandleTrackEnded()
    {
        if (Playlist.Count == 0)
        {
            return;
        }

        var current = CurrentIndex;
        if (RepeatMode == MusicRepeatModes.Single && current >= 0)
        {
            PlayAt(current);
            return;
        }

        var next = PickNext(current, backwards: false);
        if (next >= 0)
        {
            PlayAt(next);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= OnTick;
        try
        {
            _engine.Stop();
        }
        catch
        {
            // 退出时忽略停止失败
        }
    }
}
