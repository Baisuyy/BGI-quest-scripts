# 音乐播放器（内置播放器 + 可插拔引擎）

状态：已实现（2026-12-25）。入口在「辅助工具 → 音乐播放」，播放引擎是主程序的可插拔能力 `music_engine`（默认实现 `builtin.naudio`）。

相关文档：[插件系统](plugin-system.md) · [插件开发](../development/plugin-dev.md)

## 1. 为什么不做成插件

现有插件系统只支持「可插拔能力 + 一个设置弹窗」：`IBgiPlugin` 入口类尚未实现，插件不能注册导航页、独立窗口或后台常驻服务。要把音乐播放器做成独立插件，得先补一整套插件 UI/生命周期扩展点，改动比播放器本身还大。

所以改为：**播放器作为主程序内置功能，音频引擎抽成可插拔能力**。以后要接 LibVLC、在线音源、系统媒体会话，按插件形式提供 `IMusicPlayerEngine` 实现即可，不需要再动页面与歌单。

## 2. 组成

| 文件 | 作用 |
| --- | --- |
| `Core/Music/IMusicPlayerEngine.cs` | 可插拔能力接口 `[Pluggable("music_engine", "音乐播放引擎")]` |
| `Core/Music/NaudioMusicPlayerEngine.cs` | 内置默认实现 `[PluggableImpl("naudio", …)]`，NAudio + Media Foundation |
| `Core/Music/MusicPlayerService.cs` | 单例业务层：歌单、当前曲目、循环模式、200ms 轮询进度、自动切歌 |
| `Core/Config/MusicPlayerConfig.cs` | 持久化配置：音量、循环模式、播放列表、上次曲目下标 |
| `ViewModel/Pages/MusicPlayerPageViewModel.cs` | 页面绑定、文件选择、拖放、进度条拖动 |
| `View/Pages/MusicPlayerPage.xaml(.cs)` | 「音乐播放」页 |

接入点（上游文件，靠 `patch_special.py` 第 24 节补回）：

- `App.xaml.cs`：注册 `MusicPlayerPage` / `MusicPlayerPageViewModel` 与 `MusicPlayerService` 单例
- `MainWindow.xaml`：「辅助工具 → 自动演奏」后加「音乐播放」导航项
- `AllConfig.Special.cs`：`MusicPlayerConfig MusicPlayerConfig` 配置节点

`sync_source.py` 的 KEEP 已登记新增文件，免得每天同步当无主文件删掉。

## 3. 引擎接口 `IMusicPlayerEngine`

```csharp
string? CurrentSource { get; }          // 当前文件；没有时 null
MusicPlaybackState State { get; }       // Stopped / Playing / Paused
bool ReachedEnd { get; }                // 自然播完置 true；手动停止/打开新文件/跳转后复位
TimeSpan Duration { get; }
TimeSpan Position { get; set; }         // 赋值即跳转
float Volume { get; set; }              // 0..1
void Open(string path);                 // 打开并替换当前文件
void Play(); void Pause(); void Stop();
```

约定：

- 实现必须线程安全：服务计时器每 200ms 读状态/进度，界面线程同时可能调用控制方法
- 自动切歌靠轮询 `ReachedEnd`，不用事件 —— 走代理时每次属性调用都会申请/归还租约，不引入跨线程回调更稳
- 实现 `IDisposable` 时，切换引擎或程序退出会由可插拔机制释放旧实例（内置实现借此停播并释放文件）
- 不要求独占声卡：内置实现用 `WaveOutEvent` 共享输出

## 4. 内置实现（NAudio）

- 解码：`MediaFoundationReader` —— 支持 MP3 / FLAC / WAV / M4A / AAC / WMA / AIFF
- 输出：`WaveOutEvent`（`DesiredLatency = 300`、3 缓冲）
- `MediaFoundationReader.Position` 单位是字节，换算用 `WaveFormat.AverageBytesPerSecond`
- 自然结束判定：`WaveOutEvent.PlaybackStopped` 触发时读取器位置在结尾 500ms 内
- 停止/释放（`Stop`/`Teardown`）不持有内部锁，避免 PlaybackStopped 回调与播放线程互相等待

## 5. 播放服务与界面

- 播放列表：`ObservableCollection<string>`，只存文件绝对路径；添加文件/整个文件夹（递归），按扩展名过滤并去重
- 循环模式：顺序（到底回第一首）/ 单曲 / 随机，按「顺序 → 单曲 → 随机」循环切换
- 上一首：播放超过 3 秒先回到本首开头，否则切上一首（随机模式下随机挑一首不同的）
- 页面：当前曲目卡片（进度条、上一首/播放暂停/下一首/停止、音量、循环模式）+ 列表（添加文件、添加文件夹、移除选中、清空、双击/行首播放）；支持把文件/文件夹拖进页面
- 播放进度用 200ms 的 `DispatcherTimer` 刷新；拖动进度条期间暂停刷新，松手才 `Seek`
- 服务是单例：切到其它页面/最小化不会停止播放；播放列表多了时，集合变更合并到后台优先级重建一次列表
- 配置自动保存：`MusicPlayerConfig` 挂在 `AllConfig.Special.cs`，由 `ConfigChangeTracker` 自动落盘

## 6. 后续可做

- 托盘菜单与全局热键（上一首/播放暂停/下一首）
- 迷你悬浮条（复用 `WindowInputStyleBehavior` 的 `WS_EX_NOACTIVATE`，不抢游戏焦点）
- lrc 歌词、m3u 导入导出、输出设备选择
- 插件提供其它 `music_engine` 实现（网络流、系统媒体会话等）
