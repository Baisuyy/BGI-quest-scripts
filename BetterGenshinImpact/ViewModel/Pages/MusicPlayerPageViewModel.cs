using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using BetterGenshinImpact.Core.Music;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>播放列表里的一行。</summary>
public partial class MusicTrackItem : ObservableObject
{
    /// <summary>在播放列表中的下标（0 起）。</summary>
    public int Index { get; init; }

    /// <summary>不带扩展名的文件名。</summary>
    public string Title { get; init; } = "";

    /// <summary>带扩展名的文件名。</summary>
    public string FileName { get; init; } = "";

    /// <summary>完整路径，用作悬停提示。</summary>
    public string Path { get; init; } = "";

    /// <summary>序号，从 01 开始。</summary>
    public string NumberText => (Index + 1).ToString("00");

    /// <summary>是否为当前曲目（正在播放或已打开）。</summary>
    [ObservableProperty]
    private bool _isCurrent;
}

/// <summary>
/// 「音乐播放」页：只做界面绑定和文件选择，播放、切歌、歌单与循环模式都在 <see cref="MusicPlayerService" />。
/// 页面切走不会停止播放。
/// </summary>
public partial class MusicPlayerPageViewModel : ViewModel
{
    private readonly MusicPlayerService _player;
    private bool _initializing;
    private bool _seeking;
    private bool _showingError;
    private bool _rebuildScheduled;
    private int _markedIndex = int.MinValue;

    /// <summary>播放列表（与 service 的列表同步重建）。</summary>
    public ObservableCollection<MusicTrackItem> Tracks { get; } = [];

    [ObservableProperty]
    private MusicTrackItem? _selectedTrack;

    [ObservableProperty]
    private string _currentTitle = "未选择曲目";

    [ObservableProperty]
    private string _stateText = "已停止";

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private string _playPauseText = "播放";

    [ObservableProperty]
    private double _positionSeconds;

    [ObservableProperty]
    private double _durationSeconds;

    [ObservableProperty]
    private string _positionText = "00:00";

    [ObservableProperty]
    private string _durationText = "00:00";

    [ObservableProperty]
    private double _volumePercent = 80;

    [ObservableProperty]
    private string _repeatModeText = "顺序播放";

    [ObservableProperty]
    private string _message = "";

    [ObservableProperty]
    private bool _isEmpty = true;

    [ObservableProperty]
    private string _trackCountText = "共 0 首";

    public MusicPlayerPageViewModel(MusicPlayerService player)
    {
        _player = player;

        _initializing = true;
        VolumePercent = Math.Round(_player.Volume * 100);
        _initializing = false;

        _player.Changed += OnPlayerChanged;
        _player.Playlist.CollectionChanged += OnPlaylistChanged;

        RebuildTracks();
        RefreshState();
    }

    /// <inheritdoc />
    public override void OnNavigatedTo()
    {
        RefreshState();
    }

    /// <summary>拖动进度条时由页面调用：暂停进度刷新，避免和拖动打架。</summary>
    public void BeginSeeking()
    {
        _seeking = true;
    }

    /// <summary>拖动结束时由页面调用。</summary>
    public void EndSeeking()
    {
        _seeking = false;
    }

    /// <summary>跳转到指定秒数（进度条松手或点击轨道时调用）。</summary>
    public void SeekTo(double seconds)
    {
        _seeking = false;
        _player.Seek(TimeSpan.FromSeconds(Math.Max(0, seconds)));
        RefreshState();
    }

    /// <summary>把拖放进来的文件/文件夹加入播放列表。</summary>
    public void AddDroppedPaths(IEnumerable<string> paths)
    {
        ShowNotice(_player.AddPaths(paths));
    }

    partial void OnVolumePercentChanged(double value)
    {
        if (_initializing)
        {
            return;
        }

        _player.Volume = Math.Clamp(value, 0, 100) / 100.0;
    }

    [RelayCommand]
    private void PlayPause()
    {
        _player.PlayPause();
        RefreshState();
    }

    [RelayCommand]
    private void PreviousTrack()
    {
        _player.Previous();
        RefreshState();
    }

    [RelayCommand]
    private void NextTrack()
    {
        _player.Next();
        RefreshState();
    }

    [RelayCommand]
    private void StopPlayback()
    {
        _player.Stop();
        RefreshState();
    }

    [RelayCommand]
    private void CycleRepeatMode()
    {
        _player.CycleRepeatMode();
        RefreshState();
    }

    [RelayCommand]
    private void PlaySelected()
    {
        if (SelectedTrack is null)
        {
            return;
        }

        var index = Tracks.IndexOf(SelectedTrack);
        if (index >= 0)
        {
            _player.PlayAt(index);
            RefreshState();
        }
    }

    [RelayCommand]
    private void PlayTrack(MusicTrackItem? item)
    {
        if (item is null)
        {
            return;
        }

        var index = Tracks.IndexOf(item);
        if (index >= 0)
        {
            _player.PlayAt(index);
            RefreshState();
        }
    }

    [RelayCommand]
    private void RemoveSelected()
    {
        if (SelectedTrack is null)
        {
            return;
        }

        var index = Tracks.IndexOf(SelectedTrack);
        if (index >= 0)
        {
            _player.RemoveAt(index);
        }
    }

    [RelayCommand]
    private void ClearPlaylist()
    {
        _player.ClearPlaylist();
        SelectedTrack = null;
        Message = "";
        _showingError = false;
    }

    [RelayCommand]
    private void AddFiles()
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择音乐文件",
            Filter = "音频文件|*.mp3;*.flac;*.wav;*.m4a;*.aac;*.wma;*.aiff|所有文件|*.*",
            Multiselect = true,
            CheckFileExists = true,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        ShowNotice(_player.AddPaths(dialog.FileNames));
    }

    [RelayCommand]
    private void AddFolder()
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择音乐文件夹（会递归扫描子文件夹）",
            Multiselect = false,
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        ShowNotice(_player.AddPaths([dialog.FolderName]));
    }

    private void OnPlayerChanged(object? sender, EventArgs e)
    {
        RefreshState();
    }

    private void OnPlaylistChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // 一次添加整个文件夹时 CollectionChanged 会逐首选触发；合并到下一轮界面循环只重建一次
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            RebuildTracks();
            return;
        }

        if (_rebuildScheduled)
        {
            return;
        }

        _rebuildScheduled = true;
        dispatcher.BeginInvoke(new Action(() =>
        {
            _rebuildScheduled = false;
            RebuildTracks();
        }), DispatcherPriority.Background);
    }

    private void RebuildTracks()
    {
        Tracks.Clear();
        for (var i = 0; i < _player.Playlist.Count; i++)
        {
            var path = _player.Playlist[i];
            Tracks.Add(new MusicTrackItem
            {
                Index = i,
                Title = Path.GetFileNameWithoutExtension(path),
                FileName = Path.GetFileName(path),
                Path = path,
            });
        }

        TrackCountText = $"共 {Tracks.Count} 首";
        IsEmpty = Tracks.Count == 0;
        _markedIndex = int.MinValue;
        UpdateCurrentMarker();
        RefreshCurrentTitle();
    }

    private void RefreshState()
    {
        var state = _player.State;
        IsPlaying = state == MusicPlaybackState.Playing;
        PlayPauseText = IsPlaying ? "暂停" : "播放";
        StateText = state switch
        {
            MusicPlaybackState.Playing => "正在播放",
            MusicPlaybackState.Paused => "已暂停",
            _ => "已停止",
        };
        RepeatModeText = MusicPlayerService.DescribeRepeatMode(_player.RepeatMode);

        var duration = _player.Duration;
        DurationSeconds = duration.TotalSeconds;
        DurationText = FormatTime(duration);

        if (!_seeking)
        {
            var position = _player.Position;
            PositionSeconds = position.TotalSeconds;
            PositionText = FormatTime(position);
        }

        // 播放失败的错误显示优先；错误清掉之后恢复提示（或清空）
        if (!string.IsNullOrEmpty(_player.LastError))
        {
            Message = _player.LastError;
            _showingError = true;
        }
        else if (_showingError)
        {
            Message = "";
            _showingError = false;
        }

        RefreshCurrentTitle();
        UpdateCurrentMarker();
    }

    private void RefreshCurrentTitle()
    {
        var index = _player.CurrentIndex;
        CurrentTitle = index >= 0 && index < Tracks.Count ? Tracks[index].Title : "未选择曲目";
    }

    private void UpdateCurrentMarker()
    {
        var index = _player.CurrentIndex;
        if (_markedIndex == index)
        {
            return;
        }

        for (var i = 0; i < Tracks.Count; i++)
        {
            Tracks[i].IsCurrent = i == index;
        }

        _markedIndex = index;
    }

    private void ShowNotice(int added)
    {
        Message = added > 0
            ? $"已添加 {added} 首"
            : "没有可添加的音频文件（支持 mp3 / flac / wav / m4a / aac / wma / aiff）";
        _showingError = false;
    }

    private static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes:00}:{time.Seconds:00}";
    }
}
