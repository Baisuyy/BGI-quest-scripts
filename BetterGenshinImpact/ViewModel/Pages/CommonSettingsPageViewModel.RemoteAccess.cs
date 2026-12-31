using BetterGenshinImpact.Service.RemoteAccess;
using System;
using System.Threading.Tasks;
using Wpf.Ui.Violeta.Controls;

namespace BetterGenshinImpact.ViewModel.Pages;

/// <summary>
/// 通用设置页：远程回传（手机观看）部分的绑定与命令。
/// </summary>
public partial class CommonSettingsPageViewModel
{
    private RemoteAccessService? _remoteAccessService;

    /// <summary>
    /// 远程回传开关：打开立即连接信令，关闭立即断开（无需重启）。
    /// </summary>
    public bool RemoteAccessEnabled
    {
        get => Config.RemoteAccessConfig.Enabled;
        set
        {
            if (Config.RemoteAccessConfig.Enabled == value)
            {
                return;
            }

            Config.RemoteAccessConfig.Enabled = value;
            OnPropertyChanged();
            _configService.Save();
            if (value)
            {
                _ = GetRemoteService().StartAsync();
            }
            else
            {
                GetRemoteService().Stop();
            }
        }
    }

    private string _remoteAccessStatus = "未启用";

    /// <summary>
    /// 远程回传连接/推流状态（来自服务事件）。
    /// </summary>
    public string RemoteAccessStatus
    {
        get => _remoteAccessStatus;
        set => SetProperty(ref _remoteAccessStatus, value);
    }

    /// <summary>
    /// 生成 6 位绑定码并在提示中展示，手机 App 输入后完成配对。
    /// </summary>
    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task CreateRemotePairCodeAsync()
    {
        if (!Config.RemoteAccessConfig.Enabled)
        {
            Toast.Warning("请先启用远程回传");
            return;
        }

        try
        {
            var (code, expiresAt) = await GetRemoteService().CreatePairCodeAsync();
            BetterGenshinImpact.Helpers.UIDispatcherHelper.Invoke(() =>
                Toast.Information($"绑定码 {code}，{expiresAt.ToLocalTime():HH:mm} 前在手机 App 输入即可完成配对"));
        }
        catch (Exception ex)
        {
            BetterGenshinImpact.Helpers.UIDispatcherHelper.Invoke(() =>
                Toast.Error($"生成绑定码失败：{ex.Message}"));
        }
    }

    private RemoteAccessService GetRemoteService()
    {
        if (_remoteAccessService == null)
        {
            var service = App.GetService<RemoteAccessService>()!;
            service.StatusChanged += status =>
            {
                RemoteAccessStatus = Config.RemoteAccessConfig.Enabled ? status : "未启用";
            };
            _remoteAccessService = service;
        }

        return _remoteAccessService;
    }
}
