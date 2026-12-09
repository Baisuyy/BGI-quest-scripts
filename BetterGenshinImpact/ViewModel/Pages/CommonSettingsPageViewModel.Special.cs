using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Special;
using BetterGenshinImpact.Service.Voice;
using BetterGenshinImpact.Service.Voice.CosyVoice;
using BetterGenshinImpact.View.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>
/// 设置页的特别版字段：日志落盘级别、日志上传、生成诊断包。
/// 单独成 partial 文件，是为了在上游同步覆盖 CommonSettingsPageViewModel.cs 后不用手工补回。
/// </summary>
public partial class CommonSettingsPageViewModel
{
    /// <summary>
    /// 写入日志文件的详细程度。改完要重启才生效——Serilog 的级别在启动时就定死了。
    /// </summary>
    public int SelectedLogFileLevel
    {
        get => (int)Config.CommonConfig.LogFileLevel;
        set
        {
            if (value < 0 || value > 3 || SelectedLogFileLevel == value)
            {
                return;
            }

            Config.CommonConfig.LogFileLevel = (LogFileLevel)value;
            OnPropertyChanged();
        }
    }

    /// <summary>
    /// 日志上传方式。0 关闭 / 1 仅手动 / 2 自动。
    /// </summary>
    public int SelectedLogUploadMode
    {
        get => (int)Config.CommonConfig.LogUploadMode;
        set
        {
            if (value < 0 || value > 2 || SelectedLogUploadMode == value)
            {
                return;
            }

            Config.CommonConfig.LogUploadMode = (LogUploadMode)value;
            OnPropertyChanged();
        }
    }

    /// <summary>上传进行中：按钮置灰，避免连点发两份。</summary>
    [ObservableProperty]
    private bool _isLogUploading;

    /// <summary>
    /// 上传当前日志。走的是和自动模式同一条链路：脱敏 → 压缩 → 签名 → POST。
    /// </summary>
    [RelayCommand]
    public async Task OnUploadLog()
    {
        if (IsLogUploading)
        {
            return;
        }

        if (Config.CommonConfig.LogUploadMode == LogUploadMode.Off)
        {
            _ = ThemedMessageBox.ShowAsync("日志上传已关闭。要上传请先把上面的选项改成「仅手动」或「自动」。",
                "日志上传", MessageBoxButton.OK, ThemedMessageBox.MessageBoxIcon.Information);
            return;
        }

        IsLogUploading = true;
        try
        {
            var r = await LogUploader.UploadLatestAsync("manual");
            if (r.Ok)
            {
                _ = ThemedMessageBox.ShowAsync(
                    $"日志已上传（编号 {r.Id}）。服务端已经收到，不用再发一次。",
                    "日志上传", MessageBoxButton.OK, ThemedMessageBox.MessageBoxIcon.Success);
            }
            else
            {
                _ = ThemedMessageBox.ShowAsync(
                    $"没传上去：{r.Message}\n\n网络不通的时候不影响游戏和任务，日志仍在本地 log 目录里。",
                    "日志上传", MessageBoxButton.OK, ThemedMessageBox.MessageBoxIcon.Warning);
            }
        }
        finally
        {
            IsLogUploading = false;
        }
    }

    /// <summary>
    /// 手动生成一个诊断包并打开所在目录。出错时也会自动生成，这里给的是「现在就想发一个」的入口。
    /// </summary>
    [RelayCommand]
    public void OnBuildDiagnostics()
    {
        var path = Core.Special.SpecialDiagnostics.Build("用户手动生成");
        if (path == null)
        {
            _ = ThemedMessageBox.ShowAsync("诊断包生成失败，请直接打开日志目录手动反馈。", "生成诊断包",
                MessageBoxButton.OK, ThemedMessageBox.MessageBoxIcon.Error);
            return;
        }

        // 直接打开目录比弹一个「成功了」更省事：用户下一步就是把 zip 拖出去。
        Core.Special.SpecialDiagnostics.OpenFolder();
    }

    /// <summary>
    /// AI 语音总开关。打开时如果本地模型还没下完，会自动开始下载。
    /// </summary>
    public bool VoiceEnabled
    {
        get => Config.RemoteTaskConfig.QqBotVoiceEnabled;
        set
        {
            if (Config.RemoteTaskConfig.QqBotVoiceEnabled == value)
            {
                return;
            }

            Config.RemoteTaskConfig.QqBotVoiceEnabled = value;
            OnPropertyChanged();
            if (value && !_voiceModelStore.IsModelReady)
            {
                _ = DownloadVoiceModelAsync(silent: true);
            }
        }
    }

    /// <summary>可选音色，供下拉框绑定。</summary>
    public IReadOnlyList<VoiceRole> VoiceRoles => VoiceCatalog.Roles;

    /// <summary>模型下载状态文字。</summary>
    [ObservableProperty]
    private string _voiceStatusText = string.Empty;

    /// <summary>下载进度，0~100。</summary>
    [ObservableProperty]
    private double _voiceDownloadPercent;

    /// <summary>是否正在下载。</summary>
    [ObservableProperty]
    private bool _isVoiceDownloading;

    /// <summary>
    /// 打开开关时先刷新一次状态文字，进页面就能看到「已就绪 / 未下载」。
    /// </summary>
    public void RefreshVoiceStatus()
    {
        VoiceStatusText = _voiceModelStore.IsModelReady
            ? $"本地模型已就绪（{_voiceModelStore.TotalBytes / 1024.0 / 1024 / 1024:F2} GB），合成时会直接调用"
            : $"本地模型未下载（约 {_voiceModelStore.TotalBytes / 1024.0 / 1024 / 1024:F2} GB），当前用在线音色兜底";
        VoiceDownloadPercent = _voiceModelStore.IsModelReady ? 100 : 0;
    }

    /// <summary>
    /// 手动下载/补全模型。
    /// </summary>
    [RelayCommand]
    public async Task OnDownloadVoiceModel()
    {
        await DownloadVoiceModelAsync(silent: false);
    }

    private async Task DownloadVoiceModelAsync(bool silent)
    {
        if (IsVoiceDownloading)
        {
            return;
        }

        IsVoiceDownloading = true;
        try
        {
            if (_voiceModelStore.IsModelReady)
            {
                RefreshVoiceStatus();
                if (!silent)
                {
                    _ = ThemedMessageBox.ShowAsync("语音模型已经下载完整，不需要重复下载。", "AI 语音",
                        MessageBoxButton.OK, ThemedMessageBox.MessageBoxIcon.Success);
                }

                return;
            }

            VoiceStatusText = "正在下载语音模型，1.2GB，取决于网速…";
            var progress = new Progress<ModelDownloadProgress>(p =>
            {
                VoiceDownloadPercent = p.TotalFiles <= 0 ? 0 : (double)p.DoneFiles / p.TotalFiles * 100;
                VoiceStatusText = $"正在下载语音模型：{p.DoneFiles}/{p.TotalFiles} 个文件，"
                    + $"{p.DoneBytes / 1024.0 / 1024:F0} MB"
                    + (p.TotalBytes > 0 ? $" / {p.TotalBytes / 1024.0 / 1024:F0} MB" : string.Empty);
            });

            await _voiceModelStore.EnsureAsync(progress);
            RefreshVoiceStatus();
            VoiceStatusText = "语音模型下载完成，首次合成会自动加载。";
            if (!silent)
            {
                _ = ThemedMessageBox.ShowAsync("语音模型已下载完成。发送「语音 绮良良 你好」试试。", "AI 语音",
                    MessageBoxButton.OK, ThemedMessageBox.MessageBoxIcon.Success);
            }
        }
        catch (Exception exception)
        {
            VoiceStatusText = $"下载失败：{exception.Message}";
            _ = ThemedMessageBox.ShowAsync($"语音模型下载失败：{exception.Message}", "AI 语音",
                MessageBoxButton.OK, ThemedMessageBox.MessageBoxIcon.Error);
        }
        finally
        {
            IsVoiceDownloading = false;
        }
    }
}
