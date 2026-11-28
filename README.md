# BGI-quest-scripts

个人自用的源码工作区，用于本地编译、调试与验证。不提供下载、不接受 Issue，也不提供任何形式的支持。

## 目录

| 路径 | 内容 |
| --- | --- |
| `BetterGenshinImpact/` | 主程序与资源 |
| `Fischless.GameCapture/` | 画面采集 |
| `Fischless.HotkeyCapture/` | 热键捕获 |
| `Fischless.WindowsInput/` | 输入模拟 |
| `Build/` | 打包与安装器配置 |
| `plugin-market/` | 插件市场静态页 |
| `Test/` | 单元测试 |
| `tools/` | 同步与补丁脚本 |
| `Docs/` | 开发笔记 |

## 本地构建

需要 .NET 10 SDK，以及 Windows 目标包（跨平台构建时加 `-p:EnableWindowsTargeting=true`）。具体命令见 `BetterGenshinImpact/README.md`。

## 说明

- 本仓库仅用于个人学习与自用，与任何第三方组织无关。
- 源码按文件头标注的许可证提供，不附带任何担保。
- 请勿转载、分发或用于商业用途。
