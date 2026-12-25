using System;
using System.IO;
using NAudio.Wave;

namespace BetterGenshinImpact.Core.Music;

/// <summary>
/// 内置音乐播放引擎：用 NAudio 的 <see cref="MediaFoundationReader" /> 解码
/// （Windows Media Foundation 支持 MP3 / FLAC / WAV / M4A / AAC / WMA / AIFF），
/// 通过 <see cref="WaveOutEvent" /> 以共享模式输出，不会独占声卡。
/// </summary>
[PluggableImpl("naudio", "NAudio 本地播放", IsDefault = true,
    Description = "使用 Windows Media Foundation 解码本地音频（MP3 / FLAC / WAV / M4A / AAC / WMA / AIFF），共享模式输出。")]
public sealed class NaudioMusicPlayerEngine : IMusicPlayerEngine, IDisposable
{
    private readonly object _sync = new();
    private MediaFoundationReader? _reader;
    private WaveOutEvent? _output;
    private string? _source;
    private float _volume = 0.8f;
    private bool _reachedEnd;
    private volatile bool _closing;

    /// <inheritdoc />
    public string? CurrentSource
    {
        get
        {
            lock (_sync)
            {
                return _source;
            }
        }
    }

    /// <inheritdoc />
    public MusicPlaybackState State
    {
        get
        {
            lock (_sync)
            {
                return _output?.PlaybackState switch
                {
                    PlaybackState.Playing => MusicPlaybackState.Playing,
                    PlaybackState.Paused => MusicPlaybackState.Paused,
                    _ => MusicPlaybackState.Stopped,
                };
            }
        }
    }

    /// <inheritdoc />
    public bool ReachedEnd
    {
        get
        {
            lock (_sync)
            {
                return _reachedEnd;
            }
        }
    }

    /// <inheritdoc />
    public TimeSpan Duration
    {
        get
        {
            lock (_sync)
            {
                return _reader?.TotalTime ?? TimeSpan.Zero;
            }
        }
    }

    /// <inheritdoc />
    public TimeSpan Position
    {
        get
        {
            lock (_sync)
            {
                return _reader is null ? TimeSpan.Zero : TimeOf(_reader);
            }
        }
        set
        {
            lock (_sync)
            {
                if (_reader is null)
                {
                    return;
                }

                var total = _reader.TotalTime;
                var target = value < TimeSpan.Zero ? TimeSpan.Zero : value > total ? total : value;
                _reader.Position = BytesOf(_reader, target);
                _reachedEnd = false;
            }
        }
    }

    /// <inheritdoc />
    public float Volume
    {
        get
        {
            lock (_sync)
            {
                return _volume;
            }
        }
        set
        {
            lock (_sync)
            {
                _volume = Math.Clamp(value, 0f, 1f);
                if (_output is not null)
                {
                    _output.Volume = _volume;
                }
            }
        }
    }

    /// <inheritdoc />
    public void Open(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("音频路径为空。", nameof(path));
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException("找不到音频文件。", path);
        }

        // 先释放旧文件，释放时不能持有 _sync：Stop 会等播放线程结束，而播放线程可能在等 _sync
        Stop();

        MediaFoundationReader reader;
        WaveOutEvent output;
        lock (_sync)
        {
            reader = new MediaFoundationReader(path);
            try
            {
                output = new WaveOutEvent
                {
                    DesiredLatency = 300,
                    NumberOfBuffers = 3,
                    Volume = _volume,
                };
                output.Init(reader);
                output.PlaybackStopped += OnPlaybackStopped;
            }
            catch
            {
                reader.Dispose();
                throw;
            }

            _reader = reader;
            _output = output;
            _source = path;
            _reachedEnd = false;
            _closing = false;
        }
    }

    /// <inheritdoc />
    public void Play()
    {
        lock (_sync)
        {
            if (_output is null || _reader is null)
            {
                return;
            }

            // 播完或停在结尾时，从头重播
            var tail = Math.Min(SecondsInBytes(_reader, 1), _reader.Length);
            if (_reachedEnd || _reader.Position >= _reader.Length - tail)
            {
                _reader.Position = 0;
            }

            _reachedEnd = false;
            _output.Play();
        }
    }

    /// <inheritdoc />
    public void Pause()
    {
        lock (_sync)
        {
            _output?.Pause();
        }
    }

    /// <inheritdoc />
    public void Stop()
    {
        WaveOutEvent? output;
        MediaFoundationReader? reader;
        lock (_sync)
        {
            output = _output;
            reader = _reader;
            _closing = true;
            _output = null;
            _reader = null;
            _source = null;
            _reachedEnd = false;
        }

        Teardown(output, reader);
        _closing = false;
    }

    /// <summary>
    /// 用户把引擎切换成别的实现（或程序退出）时，可插拔机制会释放旧实例：这里停掉播放并释放文件。
    /// </summary>
    public void Dispose()
    {
        Stop();
    }

    /// <summary>
    /// WaveOutEvent 停止并释放后会触发 PlaybackStopped，这里只在自然播完时置位 <see cref="ReachedEnd" />。
    /// </summary>
    private void OnPlaybackStopped(object? sender, StoppedEventArgs e)
    {
        if (_closing)
        {
            return;
        }

        lock (_sync)
        {
            if (_closing || !ReferenceEquals(sender, _output) || _reader is null)
            {
                return;
            }

            // 自然播完时读取器位置停在结尾附近；中途出错或被手动停止不会走到这里
            var tail = Math.Min(SecondsInBytes(_reader, 0.5), _reader.Length);
            _reachedEnd = _reader.Length > 0 && _reader.Position >= _reader.Length - tail;
        }
    }

    /// <summary>读取器的 Position 单位是字节，按平均码率换算成时间。</summary>
    private static TimeSpan TimeOf(MediaFoundationReader reader)
    {
        var bytesPerSecond = reader.WaveFormat.AverageBytesPerSecond;
        return bytesPerSecond > 0
            ? TimeSpan.FromSeconds((double)reader.Position / bytesPerSecond)
            : TimeSpan.Zero;
    }

    /// <summary>把时间换算成读取器的字节位置，夹在文件长度内。</summary>
    private static long BytesOf(MediaFoundationReader reader, TimeSpan time)
    {
        var bytes = SecondsInBytes(reader, time.TotalSeconds);
        return Math.Min(Math.Max(0, bytes), reader.Length);
    }

    private static long SecondsInBytes(MediaFoundationReader reader, double seconds)
    {
        var bytesPerSecond = reader.WaveFormat.AverageBytesPerSecond;
        return bytesPerSecond > 0 ? (long)(seconds * bytesPerSecond) : 0;
    }

    private void Teardown(WaveOutEvent? output, MediaFoundationReader? reader)
    {
        if (output is not null)
        {
            try
            {
                output.PlaybackStopped -= OnPlaybackStopped;
            }
            catch
            {
                // 忽略事件解绑异常
            }

            try
            {
                output.Stop();
            }
            catch
            {
                // 已经停止时忽略
            }

            try
            {
                output.Dispose();
            }
            catch
            {
                // 释放失败不影响后续打开
            }
        }

        try
        {
            reader?.Dispose();
        }
        catch
        {
            // 释放失败不影响后续打开
        }
    }
}
