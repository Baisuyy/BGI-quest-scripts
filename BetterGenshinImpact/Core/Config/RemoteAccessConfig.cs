using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.ComponentModel.DataAnnotations;

namespace BetterGenshinImpact.Core.Config;

/// <summary>
/// 远程回传（手机 App 实时观看游戏画面）配置。
/// </summary>
[Serializable]
public partial class RemoteAccessConfig : ObservableValidator
{
    /// <summary>
    /// 是否启用远程回传：启用后连接 loghub 信令服务器并等待手机发起观看。
    /// </summary>
    [ObservableProperty]
    private bool _enabled;

    /// <summary>
    /// loghub 服务器基地址（含路径），信令与其上的 REST 接口都在它下面。
    /// </summary>
    [ObservableProperty]
    private string _serverBase = "https://log.kelibb.top/loghub";

    /// <summary>
    /// 服务器为本机颁发的设备 ID（brpc_xxxxxxxx）。
    /// </summary>
    [ObservableProperty]
    private string _deviceId = string.Empty;

    /// <summary>
    /// 服务器为本机颁发的设备令牌，配对与信令鉴权用。
    /// </summary>
    [ObservableProperty]
    private string _deviceToken = string.Empty;

    /// <summary>
    /// 本机对外展示的设备名。
    /// </summary>
    [ObservableProperty]
    private string _deviceName = "PC";

    /// <summary>
    /// 本机 UDP 监听端口（打洞用，无需路由器映射）。
    /// </summary>
    [ObservableProperty]
    [NotifyDataErrorInfo]
    [Range(1024, 65535, ErrorMessage = "UDP 端口必须在 1024 到 65535 之间。")]
    private int _localUdpPort = 40000;

    /// <summary>
    /// 观看会话的默认码率（kbps），手机发起 stream_start 时未指定时使用。
    /// </summary>
    [ObservableProperty]
    [Range(500, 8000, ErrorMessage = "码率必须在 500 到 8000 kbps 之间。")]
    private int _defaultBitrateKbps = 1500;
}
