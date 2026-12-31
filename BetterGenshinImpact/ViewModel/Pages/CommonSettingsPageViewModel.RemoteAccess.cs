using BetterGenshinImpact.Service.RemoteAccess;
using BetterGenshinImpact.View.Windows;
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
    private string? _pairCodeHint;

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
                _pairCodeHint = null;
                GetRemoteService().Stop();
            }

            OnPropertyChanged(nameof(RemoteAccessStatus));
        }
    }

    /// <summary>
    /// 远程回传连接/推流状态（始终取自服务当前状态，避免启动时未订阅显示成「未启用」）。
    /// </summary>
    public string RemoteAccessStatus
    {
        get
        {
            if (!Config.RemoteAccessConfig.Enabled)
            {
                return "未启用";
            }

            var status = GetRemoteService().CurrentStatus;
            return string.IsNullOrEmpty(_pairCodeHint) ? status : $"{status} · {_pairCodeHint}";
        }
    }

    /// <summary>
    /// 生成 6 位绑定码：模态窗口常驻展示（气泡会自动消失）+ 状态栏保留显示直到配对成功。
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
            _pairCodeHint = $"绑定码 {code}（{expiresAt:HH:mm} 前有效）";
            BetterGenshinImpact.Helpers.UIDispatcherHelper.Invoke(() => OnPropertyChanged(nameof(RemoteAccessStatus)));
            await ThemedMessageBox.InformationAsync(
                $"绑定码：{code}\n\n请在手机 App 输入此码完成配对，{expiresAt:HH:mm} 前有效。\n关闭窗口后，本页状态栏会继续显示该绑定码。",
                "手机配对绑定码");
        }
        catch (Exception ex)
        {
            BetterGenshinImpact.Helpers.UIDispatcherHelper.Invoke(() => OnPropertyChanged(nameof(RemoteAccessStatus)));
            await ThemedMessageBox.ErrorAsync($"生成绑定码失败：{ex.Message}", "远程回传");
        }
    }

    private RemoteAccessService GetRemoteService()
    {
        if (_remoteAccessService == null)
        {
            var service = App.GetService<RemoteAccessService>()!;
            service.StatusChanged += status =>
            {
                if (status.StartsWith("已配对", StringComparison.Ordinal))
                {
                    _pairCodeHint = null; // 配对成功，不再提示绑定码
                }

                BetterGenshinImpact.Helpers.UIDispatcherHelper.Invoke(() =>
                {
                    OnPropertyChanged(nameof(RemoteAccessStatus));
                });
            };
            _remoteAccessService = service;
        }

        return _remoteAccessService;
    }
}
