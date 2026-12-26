#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""把特别版的改动重新注入上游源码，可重复执行。

上游同步（sync_source.py）会整体覆盖源码，本脚本负责把「改到上游文件里」的几处补丁贴回去：

1. EngineExtend.InitHost         —— ocr / quest / OcrFactory / Bv / ai 宿主
2. （已移除）AllConfig —— 特别版配置节点改由 AllConfig.Special.cs 承载
3. App.xaml.cs                   —— 注册 AiKernel 单例
4. PathExecutor.MoveTo           —— 第三次卡死放弃前让内置 AI 接管
5. TaskSettingsPage.xaml         —— 插入内置 AI 设置卡片
6. TaskSettingsPageViewModel     —— 连通性测试命令
7. UpdateService.CheckUpdateAsync —— 特别版更新检查改道，不接官方更新通道
8. App.xaml.cs                   —— 注册「AI 助手」页（模型配置 + 本地助手）
9. MainWindow.xaml               —— 侧边栏加「AI 助手」入口
10. ApplicationHostService       —— 启动时注册助手小面板的全局快捷键
11. BetterGenshinImpact.csproj   —— 补回特别版文件依赖、上游没有的 NuGet 包
12. DownloadCategory.cs          —— 补回特别版增量包用的下载分类 SpecialUpdate
13. 全局搜索                     —— 顶栏搜索框、代码后置、DI 注册（新增文件走 KEEP）

每一处都先判断是否已存在（幂等），锚点找不到就返回非 0，由 workflow 报警并开 issue。
新增文件（Core/Ai 等）不在这里处理，由 sync_source.py 的 KEEP 清单保留。
"""

import pathlib
import re
import sys

ROOT = pathlib.Path.cwd()

ENGINE_EXTEND = "BetterGenshinImpact/Core/Script/EngineExtend.cs"
APP = "BetterGenshinImpact/App.xaml.cs"
PATH_EXECUTOR = "BetterGenshinImpact/GameTask/AutoPathing/PathExecutor.cs"
SETTINGS_PAGE = "BetterGenshinImpact/View/Pages/TaskSettingsPage.xaml"
SETTINGS_VM = "BetterGenshinImpact/ViewModel/Pages/TaskSettingsPageViewModel.cs"
UPDATE_SERVICE = "BetterGenshinImpact/Service/UpdateService.cs"
MAIN_WINDOW = "BetterGenshinImpact/View/MainWindow.xaml"
APP_HOST = "BetterGenshinImpact/Service/ApplicationHostService.cs"
CSPROJ = "BetterGenshinImpact/BetterGenshinImpact.csproj"
DOWNLOAD_CATEGORY = "BetterGenshinImpact/Infrastructure/Network/Download/DownloadCategory.cs"

# ---------------------------------------------------------------- 11. NuGet 包
#
# csproj 跟随上游整体覆盖，特别版新增文件依赖、上游没有的包会一起被冲掉，
# 表现为编译期 CS0246（例如 MysQrCode 找不到 QRCoder）。这里按名字补齐，
# 已存在就跳过；版本只在第一次引入时锁定，之后要升级直接改这里。
EXTRA_PACKAGES = (
    ("Microsoft.Extensions.Localization", "10.0.12"),
    ("QRCoder", "1.6.0"),
    ("WPF-UI.Tray", "4.3.0"),
)

# 特别版语音（CosyVoice3）编译用的托管绑定是 1.24.x，必须与随包 native 版本一致；
# 上游 csproj 锁定 1.21.0，整份覆盖后会把这三条改回旧版，导致版本错配。这里强制锁回。
ONNX_PACKAGES = (
    "Microsoft.ML.OnnxRuntime.DirectML",
    "Microsoft.ML.OnnxRuntime",
    "Microsoft.ML.OnnxRuntime.Managed",
)
ONNX_VERSION = "1.24.4"


def ensure_onnx_runtime() -> None:
    path = ROOT / CSPROJ
    if not path.is_file():
        print(f"[x] 找不到 {CSPROJ}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    changed = []
    for name in ONNX_PACKAGES:
        pattern = re.compile(r'(<PackageReference Include="' + re.escape(name) + r'" Version=")([^"]+)(")')
        if pattern.search(text) and pattern.search(text).group(2) != ONNX_VERSION:
            text = pattern.sub(lambda m: m.group(1) + ONNX_VERSION + m.group(3), text)
            changed.append(name)
    if not changed:
        print("[=] ONNX Runtime 版本：已锁定，跳过")
        return
    path.write_text(text, encoding="utf-8")
    print(f"[+] 锁定 ONNX Runtime 版本为 {ONNX_VERSION}：{', '.join(changed)}")


def ensure_packages() -> None:
    path = ROOT / CSPROJ
    if not path.is_file():
        print(f"[x] 找不到 {CSPROJ}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    missing = [(name, version) for name, version in EXTRA_PACKAGES
               if f'Include="{name}"' not in text]
    if not missing:
        print("[=] NuGet 包：齐全，跳过")
        return

    # 插在最后一条 PackageReference 之后，缩进跟随该行
    last = None
    for last in re.finditer(r"[ \t]*<PackageReference [^>]*/>[ \t]*\r?\n", text):
        pass
    if last is None:
        print(f"[x] {CSPROJ} 里找不到 PackageReference，上游结构可能已改动", file=sys.stderr)
        raise SystemExit(3)

    indent = re.match(r"[ \t]*", last.group(0)).group(0)
    block = "".join(f'{indent}<PackageReference Include="{name}" Version="{version}" />\n'
                    for name, version in missing)
    path.write_text(text[: last.end()] + block + text[last.end():], encoding="utf-8")
    print(f"[+] 补回 NuGet 包：{', '.join(name for name, _ in missing)}")


# ---------------------------------------------------------------- 12. 下载分类
#
# 上游把 DownloadCategories 从枚举改成了 record 列表，特别版增量包用的
# SpecialUpdate 不在里面，SpecialUpdater 会以 CS0117 编译失败。
CATEGORY_BLOCK = '''    /// <summary>
    /// 特别版增量包，安装完成后自动删除，留下的通常是未完成或校验失败的下载
    /// </summary>
    public static readonly DownloadCategory SpecialUpdate = new("special-update", "特别版增量包",
        "特别版更新的增量包，安装完成后自动删除");

'''


# ---------------------------------------------------------------- 11b. 资源复制
#
# 特别版新增的内置数据（秘境库、游戏一览、角色头像）都是 json/png 文件，必须
# CopyToOutputDirectory 才会进运行目录。csproj 跟随上游覆盖后这些条目会没，
# 表现是「编译通过、运行时读不到种子数据」，所以每次同步都按路径补一遍。
EXTRA_ASSET_GLOBS = (
    ("GameTask\\GenshinDatabase\\Assets\\**", "PreserveNewest"),
    ("Core\\GameOverview\\Assets\\**", "PreserveNewest"),
    ("Assets\\Voice\\**", "PreserveNewest"),
    ("Service\\Voice\\voice-catalog.json", "PreserveNewest"),
    ("Assets\\StoryContainer\\**", "PreserveNewest"),
)


def ensure_asset_copies() -> None:
    path = ROOT / CSPROJ
    if not path.is_file():
        print(f"[x] 找不到 {CSPROJ}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    missing = [(glob, mode) for glob, mode in EXTRA_ASSET_GLOBS
               if f'Update="{glob}"' not in text]
    if not missing:
        print("[=] 资源复制条目：齐全，跳过")
        return

    idx = text.rfind("</ItemGroup>")
    if idx == -1:
        print(f"[x] {CSPROJ} 里找不到 ItemGroup 结尾，上游结构可能已改动", file=sys.stderr)
        raise SystemExit(3)

    block = "".join(
        f'\t\t<None Update="{glob}">\n'
        f'\t\t  <CopyToOutputDirectory>{mode}</CopyToOutputDirectory>\n'
        f'\t\t  <CopyToPublishDirectory>{mode}</CopyToPublishDirectory>\n'
        f'\t\t</None>\n'
        for glob, mode in missing)

    path.write_text(text[:idx] + block + text[idx:], encoding="utf-8")
    print(f"[+] 补回资源复制条目：{', '.join(glob for glob, _ in missing)}")


def patch_download_category() -> None:
    path = ROOT / DOWNLOAD_CATEGORY
    if not path.is_file():
        print(f"[x] 找不到 {DOWNLOAD_CATEGORY}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    if "SpecialUpdate" in text:
        print("[=] 特别版下载分类：已存在，跳过")
        return

    all_match = re.search(
        r"(public static IReadOnlyList<DownloadCategory> All \{ get; \} = \[)([^\]]*)(\];)", text)
    if all_match is None:
        print(f"[x] {DOWNLOAD_CATEGORY} 里找不到 All 列表，上游结构可能已改动", file=sys.stderr)
        raise SystemExit(3)

    items = all_match.group(2).strip()
    if not items.endswith(","):
        items += ","

    comment = text.rfind("    /// <summary>", 0, all_match.start())
    if comment == -1:
        print(f"[x] {DOWNLOAD_CATEGORY} 里找不到 All 的注释块", file=sys.stderr)
        raise SystemExit(3)

    text = (text[:comment]
            + CATEGORY_BLOCK
            + text[comment:all_match.start()]
            + all_match.group(1) + f"{items} SpecialUpdate" + all_match.group(3)
            + text[all_match.end():])
    path.write_text(text, encoding="utf-8")
    print("[+] 特别版下载分类 SpecialUpdate")

# ---------------------------------------------------------------- 1. 脚本宿主

HOST_ANCHOR = 'engine.AddHostObject("genshin", new Dependence.Genshin(runtime, allConfig, ct, screenshots));'

HOST_BLOCK = '''
        // ===== 特别版扩展：识图 / OCR / 任务追踪 / 内置 AI =====
        // OCR：屏幕或指定区域转文字，供脚本做条件判断
        var ocrHost = new OcrHost(runtime);
        engine.AddHostObject("ocr", ocrHost);
        // 任务追踪：读取左上角任务面板的标题与当前步骤
        engine.AddHostObject("quest", new QuestHost(ocrHost));
        // 直接暴露 OCR 引擎与 BgiVision 静态方法，给高级脚本自行组合
        engine.AddHostType("OcrFactory", typeof(BetterGenshinImpact.Core.Recognition.OCR.OcrFactory));
        engine.AddHostType("Bv", typeof(BetterGenshinImpact.GameTask.Common.BgiVision.Bv));
        // 内置大模型：脚本拿到的是内核的一层薄壳，密钥与预算都留在 C# 侧
        var aiKernel = App.GetService<AiKernel>() ?? new AiKernel(allConfig, App.GetLogger<AiKernel>());
        engine.AddHostObject("ai", new AiAgentHost(aiKernel));
'''

# ---------------------------------------------------------------- 2. 配置节点
#
# AllConfig / CommonConfig 的特别版成员不在这里注入。
# 它们是 partial 类，特别版字段放在 AllConfig.Special.cs / CommonConfig.Special.cs 里，
# 由 sync_source.py 按「*.Special.cs 一律保留」的规则跳过覆盖。
# 这样做的好处：上游改这两个文件的结构时，同步不会因为锚点漂移而失败，
# 也不会出现「注入漏了一半、编译过了但功能没了」这种更难发现的情况。

# ---------------------------------------------------------------- 3. DI 注册

APP_ANCHOR = "                services.AddSingleton(all);"

APP_BLOCK = """

                // 内置大模型内核：跑图救援与脚本 ai.Chat 共用同一个出口，共用密钥与预算
                services.AddSingleton<AiKernel>();"""

# ---------------------------------------------------------------- 4. 卡死接管

STUCK_ANCHOR = """                            _inTrap++;
                            if (_inTrap > 2)"""

STUCK_BLOCK = """                            _inTrap++;

                            // 到第 N 次卡死（默认 3，可配 1 便于验证）时，先给内置 AI 一次接管机会
                            if (_inTrap == AiStuckThreshold && await TryAiRescueAsync(screen, waypoint, position))
                            {
                                _inTrap = 0;
                                prevPositions.Clear();
                                lastPositionRecord = DateTime.UtcNow;
                                InputHub.Foreground.SimulateAction(GIActions.MoveForward, KeyType.KeyDown);
                                continue;
                            }

                            if (_inTrap >= AiStuckThreshold && _inTrap > 2)"""

# ---------------------------------------------------------------- 5. 设置卡片

PAGE_MARK = "<!-- 自动分解圣遗物 -->"

# ---------------------------------------------------------------- 6. 测试命令

VM_ANCHOR = """    [RelayCommand]
    private void OnStrategyDropDownOpened(string type)"""

VM_BLOCK = '''    /// <summary>内置 AI 连通性测试的展示文本。</summary>
    [ObservableProperty]
    private string _aiTestResult = "";

    /// <summary>
    /// 用当前配置发一条最小请求，验证地址、密钥、模型名是否可用。不占本次运行额度，也不参与熔断。
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = false)]
    private async Task TestAiConnection()
    {
        var kernel = App.GetService<AiKernel>();
        if (kernel == null)
        {
            AiTestResult = "内核未初始化";
            return;
        }

        AiTestResult = "正在测试…";
        try
        {
            var reply = await kernel.TestConnectionAsync(CancellationToken.None);
            AiTestResult = "连接正常：" + reply;
        }
        catch (Exception e)
        {
            AiTestResult = "测试失败：" + e.Message;
        }
    }

'''


# ---------------------------------------------------------------- 7. 更新检查改道

UPDATE_ANCHOR = "            string newVersion = await GetLatestVersionAsync(option);"

UPDATE_HOOK = '''            // ---- 特别版：官方三条更新通道都会把客户端覆盖回官方版，改走自己的 Release ----
            if (await SpecialUpdater.TryHandleAsync(option, _httpClientFactory, _logger))
            {
                return;
            }
            // ---- 特别版 ----

'''


# ---------------------------------------------------------------- 8. AI 助手页注册

PAGE_REG_ANCHOR = "                services.AddView<CommonSettingsPage, CommonSettingsPageViewModel>();"

PAGE_REG_BLOCK = """
                services.AddView<AiSettingsPage, AiSettingsPageViewModel>();"""

# ---------------------------------------------------------------- 9. 侧边栏入口

NAV_ANCHOR = '''                <ui:NavigationViewItem Content="{i18n:T 独立任务}"
                                       NavigationCacheMode="Enabled"
                                       TargetPageType="{x:Type pages:TaskSettingsPage}">
                    <ui:NavigationViewItem.Icon>
                        <ui:SymbolIcon Symbol="TaskListSquareLtr24" />
                    </ui:NavigationViewItem.Icon>
                </ui:NavigationViewItem>
'''

NAV_BLOCK = NAV_ANCHOR + '''
                <!-- 特别版：模型配置与本地助手入口，避免埋在「独立任务」长页里找不到 -->
                <ui:NavigationViewItem Content="AI 助手"
                                       NavigationCacheMode="Enabled"
                                       TargetPageType="{x:Type pages:AiSettingsPage}">
                    <ui:NavigationViewItem.Icon>
                        <ui:FontIcon Glyph="&#xf544;" Style="{StaticResource FaFontIconStyle}" />
                    </ui:NavigationViewItem.Icon>
                </ui:NavigationViewItem>
'''


# ---------------------------------------------------------------- 10. 助手小面板快捷键

APP_HOST_ANCHOR = "        await HandleActivationAsync();"

APP_HOST_BLOCK = """

        // 特别版：注册助手小面板的全局快捷键。失败只记日志，不阻断启动
        BetterGenshinImpact.View.Windows.AgentPanelWindow.EnsureGlobalHotkey();
"""


def patch(rel: str, marker: str, anchor: str, replacement: str, label: str) -> bool:
    """在 anchor 处插入/替换；marker 已存在则跳过。返回是否改动。"""
    path = ROOT / rel
    if not path.is_file():
        print(f"[x] 找不到 {rel}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    if marker in text:
        print(f"[=] {label}：已存在，跳过")
        return False

    if anchor not in text:
        print(f"[x] {label}：在 {rel} 中没有找到锚点，上游结构可能已改动", file=sys.stderr)
        print(f"    锚点：{anchor.splitlines()[0]}", file=sys.stderr)
        raise SystemExit(3)

    path.write_text(text.replace(anchor, replacement, 1), encoding="utf-8")
    print(f"[+] {label}")
    return True


def patch_page() -> bool:
    """在「自动分解圣遗物」卡片前插入内置 AI 卡片，缩进跟随该行。"""
    path = ROOT / SETTINGS_PAGE
    if not path.is_file():
        print(f"[x] 找不到 {SETTINGS_PAGE}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    if "<controls:AiSettingsCard" in text:
        print("[=] 设置页 AI 卡片：已存在，跳过")
        return False

    lines = text.split("\n")
    for index, line in enumerate(lines):
        if line.strip() == PAGE_MARK:
            indent = line[: len(line) - len(line.lstrip())]
            lines[index:index] = [f"{indent}<controls:AiSettingsCard />", ""]
            path.write_text("\n".join(lines), encoding="utf-8")
            print("[+] 设置页 AI 卡片")
            return True

    print(f"[x] {SETTINGS_PAGE} 中没有找到「{PAGE_MARK}」锚点", file=sys.stderr)
    raise SystemExit(3)


# ---------------------------------------------------------------- 13. 全局搜索
#
# 顶栏输入框 + 独立结果页。改到的三个文件（App.xaml.cs / MainWindow.xaml /
# MainWindow.xaml.cs）都是上游文件，同步会整体覆盖，补丁必须在这里重贴；
# Service/Search、SearchResultPage 这些新增文件由 sync_source 的 KEEP 保留。
#
# 2026-11-25 的同步把搜索整份删掉过一次：新增文件当时没进 KEEP，
# 「搜一下」这个入口凭空消失，而编译照样过——所以这里补了 KEEP。
MAIN_WINDOW_CS = "BetterGenshinImpact/View/MainWindow.xaml.cs"

SEARCH_BOX = '''                    <!-- 全局搜索：输入回车跳到「搜索结果」页，结果不在下拉里堆着 -->
                    <ui:TextBox x:Name="GlobalSearchBox"
                                Width="260"
                                Height="30"
                                Margin="18,0,0,0"
                                VerticalAlignment="Center"
                                FontSize="12.5"
                                Icon="{ui:SymbolIcon Search20}"
                                KeyDown="OnGlobalSearchKeyDown"
                                PlaceholderText="搜索  Ctrl+K"
                                ToolTip="搜页面、任务、脚本；回车看结果，Esc 清空" />
'''

HEADER_PATTERN = re.compile(
    r"(?P<open><ui:TitleBar\.Header>\s*<StackPanel[^>]*>)(?P<inner>.*?)(?P<close></StackPanel>\s*</ui:TitleBar\.Header>)",
    re.S)

SEARCH_CODE = '''    /// <summary>
    /// Ctrl+K 聚焦搜索框；Esc 在搜索框里时清空。
    /// </summary>
    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
        {
            GlobalSearchBox.Focus();
            GlobalSearchBox.SelectAll();
            e.Handled = true;
        }
    }

    /// <summary>
    /// 顶栏搜索框：回车提交，Esc 清空。
    /// </summary>
    private void OnGlobalSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                SubmitGlobalSearch();
                e.Handled = true;
                break;
            case Key.Escape:
                GlobalSearchBox.Text = string.Empty;
                e.Handled = true;
                break;
        }
    }

    /// <summary>
    /// 把关键词交给搜索结果页，再导航过去。
    /// <para>
    /// 导航只接受页面类型，带不了参数，关键词走 <see cref="Service.Search.GlobalSearchState"/>。
    /// </para>
    /// </summary>
    private void SubmitGlobalSearch()
    {
        var keyword = GlobalSearchBox.Text?.Trim();
        if (string.IsNullOrEmpty(keyword))
        {
            return;
        }

        var state = App.GetService<GlobalSearchState>();
        if (state != null)
        {
            state.Query = keyword;
        }

        Navigate(typeof(SearchResultPage));
    }

'''


def patch_global_search() -> None:
    """顶栏搜索：XAML 包一层横向容器 + 代码后置三个方法 + DI 注册。"""
    xaml = ROOT / MAIN_WINDOW
    text = xaml.read_text(encoding="utf-8")
    if "GlobalSearchBox" not in text:
        match = HEADER_PATTERN.search(text)
        if match is None:
            print(f"[x] {MAIN_WINDOW}：找不到 TitleBar.Header 里的 StackPanel，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        # 原 Header 里是一个带拖拽行为的 StackPanel：外面再包一层，把搜索框放到拖拽区之外，
        # 点输入框不会变成拖窗口。内层整体缩进 4 格，保持 XAML 可读。
        inner = "\n".join(
            ("    " + line) if line.strip() else line
            for line in match.group("inner").strip("\n").split("\n"))
        block = (match.group("open")
                 + '\n                    <StackPanel VerticalAlignment="Center" Orientation="Horizontal">\n'
                 + inner
                 + "\n                    </StackPanel>\n"
                 + SEARCH_BOX
                 + "                </StackPanel>\n            </ui:TitleBar.Header>")
        text = text[:match.start()] + block + text[match.end():]
        xaml.write_text(text, encoding="utf-8")
        print("[+] 顶栏搜索框")
    else:
        print("[=] 顶栏搜索框：已存在，跳过")

    code = ROOT / MAIN_WINDOW_CS
    source = code.read_text(encoding="utf-8")
    if "SubmitGlobalSearch" in source:
        print("[=] 顶栏搜索代码：已存在，跳过")
    else:
        using_anchor = "using BetterGenshinImpact.View.Behavior;"
        if using_anchor not in source:
            print(f"[x] {MAIN_WINDOW_CS} 缺少 using 锚点：{using_anchor}", file=sys.stderr)
            raise SystemExit(3)
        source = source.replace(
            using_anchor,
            "using BetterGenshinImpact.Service.Search;\n" + using_anchor + "\nusing BetterGenshinImpact.View.Pages;",
            1)

        ctor_anchor = ("        AddHandler(PreviewMouseWheelEvent, "
                       "new MouseWheelEventHandler(OnGlobalPreviewMouseWheel), true);")
        if ctor_anchor not in source:
            print(f"[x] {MAIN_WINDOW_CS} 找不到构造函数里的滚轮绑定，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        source = source.replace(
            ctor_anchor,
            ctor_anchor + "\n        // Ctrl+K 直接聚焦顶栏搜索框，和浏览器/编辑器里的习惯一致"
                          "\n        PreviewKeyDown += OnWindowPreviewKeyDown;",
            1)

        method_anchor = "    private void OnGlobalPreviewMouseWheel(object sender, MouseWheelEventArgs e)"
        if method_anchor not in source:
            print(f"[x] {MAIN_WINDOW_CS} 找不到 OnGlobalPreviewMouseWheel，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        source = source.replace(method_anchor, SEARCH_CODE + method_anchor, 1)
        code.write_text(source, encoding="utf-8")
        print("[+] 顶栏搜索代码")

    patch(APP, "using BetterGenshinImpact.Service.Search;", "using BetterGenshinImpact.Service.Guide;",
          "using BetterGenshinImpact.Service.Guide;\nusing BetterGenshinImpact.Service.Search;",
          "搜索 using")
    patch(APP, "AddView<SearchResultPage", "                services.AddView<MusicPage, MusicPageViewModel>();",
          "                services.AddView<MusicPage, MusicPageViewModel>();\n"
          "                // 全局搜索：顶栏输入，结果在独立页面里分组展示\n"
          "                services.AddSingleton<GlobalSearchState>();\n"
          "                services.AddSingleton<GlobalSearchService>();\n"
          "                services.AddView<SearchResultPage, SearchResultPageViewModel>();",
          "注册全局搜索")


# ---------------------------------------------------------------- 14. 版本需求比较
#
# 路线 / 脚本里的 bgiVersion 是「至少要这个版本」。特别版版本号长成
# 0.67.0-special.7.7.3，SemVer 把 -special.* 当预发布，排序在 0.67.0 之前，
# 于是要求 0.67.0 的路线在特别版上全部被判「版本不够」——2026-11-25 的线上日志里
# 所有标了 bgiVersion 的社区路线都被拒绝运行。
#
# Global.cs / Manifest.cs / PathingTask.cs 都是上游文件，同步会覆盖，所以在这里重贴。
GLOBAL = "BetterGenshinImpact/Core/Config/Global.cs"
MANIFEST = "BetterGenshinImpact/Core/Script/Project/Manifest.cs"
PATHING_TASK = "BetterGenshinImpact/GameTask/AutoPathing/Model/PathingTask.cs"

REQUIREMENT_ANCHOR = "    public static void WriteAllText(string relativePath, string blackListJson)"

REQUIREMENT_BLOCK = '''    /// <summary>
    ///     脚本 / 路线里写的 bgiVersion 是「至少要这个版本」，不是「必须精确等于」。
    ///     <para>
    ///         特别版版本号是 0.67.0-special.7.7.3 这种：SemVer 把 "-" 后面当预发布，
    ///         排序在 0.67.0 之前，要求 0.67.0 的路线在特别版上会全被判成「版本不够」。
    ///         特别版是在该内核版本上继续开发，比较时去掉 -special 段即可。
    ///     </para>
    ///     <para>
    ///         只用于「要求的最低版本」，不要拿去比较两个特别版之间的新旧——
    ///         那会把 0.67.0-special.8 和 0.67.0-special.7.7.3 看成一样。
    ///     </para>
    /// </summary>
    /// <param name="requiredVersion">脚本或路线要求的最低版本</param>
    /// <returns>当前版本是否满足要求；版本号解析失败时放行</returns>
    public static bool IsRequirementMet(string requiredVersion)
    {
        try
        {
            var required = SemVersion.Parse(StripSpecialSuffix(requiredVersion));
            var current = SemVersion.Parse(StripSpecialSuffix(Version));
            return required.CompareSortOrderTo(current) <= 0;
        }
        catch
        {
            // 写错的版本号不该让脚本直接不可用，交给其它校验
            return true;
        }
    }

    /// <summary>去掉特别版的 -special.x 后缀，只留内核版本。</summary>
    private static string StripSpecialSuffix(string version)
    {
        var index = version.IndexOf("-special", StringComparison.OrdinalIgnoreCase);
        return index > 0 ? version[..index] : version;
    }

'''


def patch_version_requirement() -> None:
    """把「最低版本」判断换成按内核版本比较，并去掉重复打三遍的错误日志。"""
    patch(GLOBAL, "IsRequirementMet", REQUIREMENT_ANCHOR,
          REQUIREMENT_BLOCK + REQUIREMENT_ANCHOR, "版本需求比较")

    for rel, marker, label in (
        (MANIFEST, "Global.IsNewVersion(BgiVersion)", "脚本清单版本检查"),
        (PATHING_TASK, "Global.IsNewVersion(task.Info.BgiVersion)", "路线版本检查"),
    ):
        path = ROOT / rel
        text = path.read_text(encoding="utf-8")
        if marker not in text:
            print(f"[=] {label}：已是新版，跳过")
            continue
        text = text.replace(marker, "!" + marker.replace("Global.IsNewVersion", "Global.IsRequirementMet"), 1)
        path.write_text(text, encoding="utf-8")
        print(f"[+] {label}")

    # PathingTask 里同一条错误日志连打三次，纯噪音
    path = ROOT / PATHING_TASK
    text = path.read_text(encoding="utf-8")
    line = r'[ \t]*TaskControl\.Logger\.LogError\("地图追踪任务[^\n]*\n'
    deduped, count = re.subn(f"({line})(?:{line})+", r"\1", text)
    if count:
        path.write_text(deduped, encoding="utf-8")
        print(f"[+] 路线版本日志去重（{count} 处）")


# ---------------------------------------------------------------- 15. 插件市场
#
# 市场客户端要进 DI（页面 VM 构造参数），而 App.xaml.cs 是上游文件。
# 市场本身的代码在 Core/Plugins/Market/ 与 ViewModel/Pages/Plugins/ 下，由 KEEP 保留。
def patch_plugin_market() -> None:
    patch(APP, "using BetterGenshinImpact.Core.Plugins.Market;",
          "using BetterGenshinImpact.Core.Plugins.Hosting;",
          "using BetterGenshinImpact.Core.Plugins.Hosting;\nusing BetterGenshinImpact.Core.Plugins.Market;",
          "插件市场 using")
    patch(APP, "AddSingleton<PluginMarketClient>", "                services.AddSingleton<GlobalSearchService>();",
          "                services.AddSingleton<GlobalSearchService>();\n"
          "                // 插件市场：读索引、下载并校验安装包\n"
          "                services.AddSingleton<PluginMarketClient>();",
          "注册插件市场")


# ---------------------------------------------------------------- 16. 特别版设置卡片
#
# 日志（落盘级别/诊断包/上传）与远程任务（QQ 机器人、米游社绑定）这两张卡片放在
# View/Controls/SpecialSettingsCards.xaml 里，页面只需要一行引用。
# 上游每次同步都会覆盖 CommonSettingsPage.xaml，所以这一行由本脚本补回。
SETTINGS_PAGE_COMMON = "BetterGenshinImpact/View/Pages/CommonSettingsPage.xaml"
CARD_CONTROLS = "BetterGenshinImpact/View/Controls/SpecialSettingsCards.xaml"


def patch_special_settings_cards() -> None:
    path = ROOT / SETTINGS_PAGE_COMMON
    if not path.is_file():
        print(f"[x] 找不到 {SETTINGS_PAGE_COMMON}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    if "<controls:SpecialSettingsCards" not in text:
        anchor = "        <!-- 网络与代理：卡片标题右侧显示当前模式，内容由 NetworkSettingsView 提供 -->"
        if anchor not in text:
            print("[x] 设置页：没有找到「网络与代理」卡片锚点，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(anchor, "        <controls:SpecialSettingsCards />\n\n" + anchor, 1)
        print("[+] 设置页插入特别版卡片")

    if 'xmlns:controls="clr-namespace:BetterGenshinImpact.View.Controls"' not in text:
        ua = '      xmlns:pageView="clr-namespace:BetterGenshinImpact.View.Pages.View"'
        if ua not in text:
            print("[x] 设置页：没有找到 xmlns 锚点", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(
            ua, '      xmlns:controls="clr-namespace:BetterGenshinImpact.View.Controls"\n' + ua, 1)
        print("[+] 设置页补充 controls 命名空间")

    path.write_text(text, encoding="utf-8")


# ---------------------------------------------------------------- 17. 远程任务与日志接线
#
# 远程任务（QQ 机器人）、米游社扫码、日志增强都注册在 App.xaml.cs 里，是上游文件。
REMOTE_TASK_ANCHOR = """                services.AddSingleton<NotificationService>();
                services.AddHostedService(sp => sp.GetRequiredService<NotificationService>());
"""
REMOTE_TASK_BLOCK = """                // 远程任务：QQ 机器人把聊天指令转成独立任务并回传截图，只在主实例启动
                services.AddSingleton<AiTraceStore>();
                services.AddSingleton<MysDailyNoteClient>(sp => new MysDailyNoteClient(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(),
                    sp.GetRequiredService<ILogger<MysDailyNoteClient>>()));
                services.AddSingleton<GenshinWikiClient>(sp => new GenshinWikiClient(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.GameApi),
                    sp.GetRequiredService<ILogger<GenshinWikiClient>>()));
                // 米游社扫码绑定：网页端扫码通道拿登录态，不需要用户抄 Cookie
                services.AddSingleton<MysPassportClient>(sp => new MysPassportClient(
                    sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientNames.GameApi),
                    sp.GetRequiredService<ILogger<MysPassportClient>>()));
                services.AddSingleton<MysBindingService>();
                services.AddSingleton<GameOps>();
                services.AddSingleton<AgentTasks>();
                services.AddSingleton<RemoteTaskPlanRunner>();
                services.AddSingleton<RemoteTaskCommandHandler>();
                services.AddSingleton<RemoteTaskIntentResolver>();
                services.AddSingleton<QqBotService>();
                services.AddHostedService(sp => sp.GetRequiredService<QqBotService>());
                // 定时任务：按时间点或树脂阈值自动触发，与手动点开始同一条执行路径
                services.AddSingleton<RemoteScheduleService>();
                services.AddHostedService(sp => sp.GetRequiredService<RemoteScheduleService>());
"""

FILE_SINK_PATTERN = re.compile(
    r"[ \t]*\.WriteTo\.File\(logFile,.*?retainedFileTimeLimit: TimeSpan\.FromDays\(21\)\)\)",
    re.S)

FILE_SINK_BLOCK = """                        .WriteTo.Sink(new RepeatSuppressorSink(
                            new LoggerConfiguration()
                                .WriteTo.File(
                                    // 一行一条：时间 / 级别 / 实例 / 来源 → 消息；异常另起，方便按行 grep。
                                    // 行首带日期：按天滚动的文件如果只有时分秒，跨午夜后既排不出先后，
                                    // 也没法把「任务开始后发生过什么」算准。
                                    // 异常栈由格式器去重：同一条错误反复重试时只展开一次，见 ExceptionDedupTextFormatter。
                                    new ExceptionDedupTextFormatter(
                                        "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{Level:u3}] [{BgiInstance}] {SourceContext} | {Message:lj}{NewLine}"),
                                    logFile,
                                    rollingInterval: RollingInterval.Day,
                                    // 一天几百万行的极端情况不至于长成一个几百 MB 打不开的文件
                                    fileSizeLimitBytes: 64L * 1024 * 1024,
                                    rollOnFileSizeLimit: true,
                                    shared: true,
                                    retainedFileCountLimit: 31,
                                    retainedFileTimeLimit: TimeSpan.FromDays(21))
                                .CreateLogger()),
                            // 落盘级别可配：长时间只关心有没有报错的人可以设成 Error，
                            // 一天几百万行 Debug 既占地方又让 grep 变慢。
                            SpecialLogging.FileLogLevel(all)))"""


def patch_remote_task_and_logging() -> None:
    path = ROOT / APP
    if not path.is_file():
        print(f"[x] 找不到 {APP}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")

    # 1) 远程任务 + 米游社：整块注册
    if "AddSingleton<QqBotService>" not in text:
        if REMOTE_TASK_ANCHOR not in text:
            print("[x] App：没有找到 NotificationService 注册锚点", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(REMOTE_TASK_ANCHOR, REMOTE_TASK_ANCHOR + REMOTE_TASK_BLOCK, 1)
        print("[+] 注册远程任务与米游社服务")

    # 2) 日志：归档旧文件
    if "SpecialLogging.ArchiveLegacyLog" not in text:
        anchor = '                var logFile = Path.Combine(logFolder, "better-genshin-impact.log");\n'
        if anchor not in text:
            print("[x] App：没有找到 logFile 锚点", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(anchor, anchor +
                            "                // 旧版本行首只有时分秒，和带日期的新格式混在一个文件里读不出先后\n"
                            "                SpecialLogging.ArchiveLegacyLog(logFolder);\n", 1)
        print("[+] 日志归档调用")

    # 3) 日志：文件 sink 换成「抑制重复 + 异常去重 + 可配级别」
    if "RepeatSuppressorSink" not in text:
        replaced, count = FILE_SINK_PATTERN.subn(FILE_SINK_BLOCK, text)
        if count:
            text = replaced
            print("[+] 日志文件 sink 增强")
        else:
            # 不中断同步：日志格式退化不影响功能，但要让人看见
            print("[!] App：日志文件 sink 锚点没匹配上，落盘格式退回上游默认（去重与级别配置失效）",
                  file=sys.stderr)

    # 4) 出错自动攒诊断包
    if "ErrorDiagnosticsSink" not in text:
        anchor = """                loggerConfiguration.WriteTo.Sink(
                    new ExternalLogSink(externalLogHub, instanceIdentity),
                    LogEventLevel.Debug);
"""
        if anchor in text:
            text = text.replace(
                anchor, anchor +
                "                // 出错就自动攒一个诊断包：日志尾部 + 环境 + 脱敏配置，反馈时直接拖出去。\n"
                "                loggerConfiguration.WriteTo.Sink(new ErrorDiagnosticsSink(), LogEventLevel.Error);\n", 1)
            print("[+] 诊断包 sink")
        else:
            print("[!] App：没有找到 ExternalLogSink 锚点，诊断包 sink 未接入", file=sys.stderr)

    # 5) using
    for need, after in (
        ("using BetterGenshinImpact.Core.Special;", "using BetterGenshinImpact.Core.Script;"),
        ("using BetterGenshinImpact.Core.Mys;", "using BetterGenshinImpact.Core.Config;"),
        ("using BetterGenshinImpact.Service.RemoteTask;", "using BetterGenshinImpact.Service.Notification;"),
    ):
        if need in text:
            continue
        if after not in text:
            print(f"[!] App：缺少 using 锚点 {after}，{need} 未补", file=sys.stderr)
            continue
        text = text.replace(after, after + "\n" + need, 1)
        print(f"[+] {need}")

    path.write_text(text, encoding="utf-8")


# ---------------------------------------------------------------- 18. 插件版本比较
#
# 特别版的版本号是 0.67.0-special.x，SemVer 里低于 0.67.0。上游同步会覆盖这两处，
# 导致所有 sdk_version=0.67.0 的插件被判成「需要更高版本」而装不上。
GLOBAL_CONFIG = "BetterGenshinImpact/Core/Config/Global.cs"
PLUGIN_COMPAT = "BetterGenshinImpact/Core/Plugins/Hosting/PluginCompatibility.cs"


def patch_plugin_version_compare() -> None:
    # 1) Global：StripSpecialSuffix 必须是 public，插件兼容性检查才能调用
    path = ROOT / GLOBAL_CONFIG
    if not path.is_file():
        print(f"[x] 找不到 {GLOBAL_CONFIG}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    old = """    /// <summary>去掉特别版的 -special.x 后缀，只留内核版本。</summary>
    private static string StripSpecialSuffix(string version)"""
    new = """    /// <summary>
    /// 去掉特别版的 -special.x 后缀，只留内核版本。
    /// <para>
    /// SemVer 里 <c>0.67.0-special.7.7.3</c> 的优先级**低于** <c>0.67.0</c>，
    /// 直接比会被判成「特别版比同版本的官方版还老」，脚本的 bgi_version 与插件的 sdk_version 都会误判。
    /// </para>
    /// </summary>
    public static string StripSpecialSuffix(string version)"""
    if "public static string StripSpecialSuffix" in text:
        print("[=] 插件版本比较：Global 已公开，跳过")
    elif old in text:
        path.write_text(text.replace(old, new, 1), encoding="utf-8")
        print("[+] Global.StripSpecialSuffix 改为 public")
    else:
        print("[x] Global：StripSpecialSuffix 锚点不匹配，上游可能改过", file=sys.stderr)
        raise SystemExit(3)

    # 2) PluginCompatibility：比较前剥掉 -special 后缀
    path = ROOT / PLUGIN_COMPAT
    if not path.is_file():
        print(f"[x] 找不到 {PLUGIN_COMPAT}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    if "StripSpecialSuffix(" in text:
        print("[=] 插件版本比较：已剥后缀，跳过")
        return

    old = """        // 开发版等无法解析版本号的主程序跳过以下比较
        if (!TryParse(Global.Version, out var host))"""
    new = """        // 开发版等无法解析版本号的主程序跳过以下比较。
        // 特别版的版本号带 -special 后缀，SemVer 里它低于同版本号的正式版，
        // 不剥掉的话用官方 SDK（sdk_version 0.67.0）编译的插件会被判成「需要更高版本」而装不上。
        if (!TryParse(Global.StripSpecialSuffix(Global.Version), out var host))"""
    # 上游 0.68.1 起把宿主版本做成参数，CheckHostVersion 被 Check 与商店两处调用；
    # 在入口统一剥后缀，两个调用点都覆盖。
    anchor = """    public static string? CheckHostVersion(string? sdkVersion, string? maxHostVersion, string? hostVersion)
    {"""
    if old in text:
        text = text.replace(old, new, 1)
    elif anchor in text:
        inject = anchor + """
        // 特别版版本号带 -special 后缀，SemVer 里低于同版本正式版；
        // 不剥掉的话官方 SDK 编译的插件会被判成「需要更高版本」。
        if (!string.IsNullOrEmpty(hostVersion))
        {
            hostVersion = Global.StripSpecialSuffix(hostVersion);
        }
"""
        text = text.replace(anchor, inject, 1)
    else:
        print("[x] PluginCompatibility：锚点不匹配，上游可能改过", file=sys.stderr)
        raise SystemExit(3)

    path.write_text(text, encoding="utf-8")
    print("[+] 插件版本比较剥掉 -special 后缀")


# ---------------------------------------------------------------- 19. 首页游戏一览
#
# 面板本身（控件 + VM 分部 + Core/GameOverview）都是特别版新增文件，同步不会动。
# 只有 HomePage.xaml 是上游文件，需要把那一行引用补回去——上游一换首页布局这行就没了，
# 面板静默消失，而编译照过。
HOME_PAGE = "BetterGenshinImpact/View/Pages/HomePage.xaml"
GAME_OVERVIEW_XMLNS = 'xmlns:controls="clr-namespace:BetterGenshinImpact.View.Controls"'


def patch_game_overview() -> None:
    path = ROOT / HOME_PAGE
    if not path.is_file():
        print(f"[x] 找不到 {HOME_PAGE}", file=sys.stderr)
        raise SystemExit(2)

    text = path.read_text(encoding="utf-8")
    if "<controls:GameOverviewPanel" in text:
        return

    anchor = "    </StackPanel>\n</Page>"
    if anchor not in text:
        print("[x] 首页：没有找到 </StackPanel></Page> 锚点，上游结构可能已改动", file=sys.stderr)
        raise SystemExit(3)

    block = (
        "\n        <!--  游戏一览：版本日历 / 当期卡池 / 版本活动 / 挑战刷新。可在「设置 → 特别版」里关掉。  -->\n"
        "        <controls:GameOverviewPanel />\n\n"
    )
    text = text.replace(anchor, block + anchor, 1)

    if GAME_OVERVIEW_XMLNS not in text:
        ua = '      xmlns:converters="clr-namespace:BetterGenshinImpact.View.Converters"'
        if ua not in text:
            print("[x] 首页：没有找到 xmlns 锚点", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(ua, "      " + GAME_OVERVIEW_XMLNS + "\n" + ua, 1)
        print("[+] 首页补充 controls 命名空间")

    path.write_text(text, encoding="utf-8")
    print("[+] 首页插入游戏一览面板")


# ---------------------------------------------------------------- 20. 体力计划看板
#
# 页面、VM、数据都在特别版自有目录里（KEEP 保留），但两处接入点在上游文件上：
# App.xaml.cs 的 AddView 注册、MainWindow.xaml 的导航项。同步覆盖后必须补回。
RESIN_PAGE_REG = "                services.AddView<ResinPlannerPage, ResinPlannerPageViewModel>();\n"

RESIN_NAV_BLOCK = """                <!--  体力计划看板：挑内容 → 排次数 → 算体力缺口，只做预算不驱动游戏。  -->
                <ui:NavigationViewItem Content="体力计划(test)"
                                       NavigationCacheMode="Enabled"
                                       TargetPageType="{x:Type pages:ResinPlannerPage}">
                    <ui:NavigationViewItem.Icon>
                        <ui:SymbolIcon Symbol="Food24" />
                    </ui:NavigationViewItem.Icon>
                </ui:NavigationViewItem>

"""


def patch_resin_board() -> None:
    # 1) 注册页面与 ViewModel
    app = ROOT / APP
    if not app.is_file():
        print(f"[x] 找不到 {APP}", file=sys.stderr)
        raise SystemExit(2)

    text = app.read_text(encoding="utf-8")
    if "ResinPlannerPageViewModel" in text:
        print("[=] 体力计划页面注册：已存在，跳过")
    else:
        anchor = "                services.AddView<CommonSettingsPage, CommonSettingsPageViewModel>();"
        if anchor not in text:
            print(f"[x] {APP} 里找不到 AddView 锚点，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        idx = text.index(anchor) + len(anchor)
        text = text[:idx] + "\n" + RESIN_PAGE_REG.rstrip("\n") + text[idx:]
        app.write_text(text, encoding="utf-8")
        print("[+] 注册体力计划页面")

    # 2) 导航项：上游 0.68.1 删掉了「狛荷屋(test)」页面（账户页改成独立窗口），
    #    改挂在「辅助工具」子菜单的「悬浮小窗」后面，与特别版实验功能放一起。
    win = ROOT / MAIN_WINDOW
    if not win.is_file():
        print(f"[x] 找不到 {MAIN_WINDOW}", file=sys.stderr)
        raise SystemExit(2)

    text = win.read_text(encoding="utf-8")
    if "ResinPlannerPage" in text:
        print("[=] 体力计划导航项：已存在，跳过")
        return

    marker = """                        <ui:NavigationViewItem Content="{i18n:T 悬浮小窗}"
                                               NavigationCacheMode="Enabled"
                                               TargetPageType="{x:Type pages:GuideWindowSettingsPage}">
                            <ui:NavigationViewItem.Icon>
                                <ui:SymbolIcon Symbol="VideoClip24" />
                            </ui:NavigationViewItem.Icon>
                        </ui:NavigationViewItem>"""
    if marker not in text:
        print(f"[x] {MAIN_WINDOW} 里找不到辅助工具的悬浮小窗导航项，上游结构可能已改动", file=sys.stderr)
        raise SystemExit(3)

    block = """
                        <ui:NavigationViewItemSeparator />
                        <!-- 特别版实验功能：体力计划看板（只做预算，不驱动游戏） -->
                        <ui:NavigationViewItem Content="体力计划(test)"
                                               NavigationCacheMode="Enabled"
                                               TargetPageType="{x:Type pages:ResinPlannerPage}">
                            <ui:NavigationViewItem.Icon>
                                <ui:SymbolIcon Symbol="Food24" />
                            </ui:NavigationViewItem.Icon>
                        </ui:NavigationViewItem>"""
    text = text.replace(marker, marker + block, 1)
    win.write_text(text, encoding="utf-8")
    print("[+] 导航新增体力计划(test)")


# ---------------------------------------------------------------- 21. 自动对话图标识别
#
# 自动剧情原本只认左上角「隐藏界面（小眼睛）」按钮，有些对话没有这个按钮，
# 导致整段自动剧情不生效。特别版改成优先认「自动对话」按钮（双竖条）/「播放中」文字，
# 小眼睛只作兼容兜底。涉及 BvStatus / TaskTriggerDispatcher / PathExecutor 三个上游文件，
# 同步整份覆盖后靠这里贴回。

BV_STATUS = "BetterGenshinImpact/GameTask/Common/BgiVision/BvStatus.cs"
TRIGGER_DISPATCHER = "BetterGenshinImpact/GameTask/TaskTriggerDispatcher.cs"
ELEMENT_RECOGNITION = "BetterGenshinImpact/GameTask/Common/Element/Assets/Recognition.json"

BV_ANCHOR = """    public static bool IsInTalkUi(ImageRegion captureRa)
    {
        using var ra = captureRa.Find(RecognitionAssets.Get("AutoSkip", "DisabledUiButton", captureRa.Width, captureRa.Height));
        return ra.IsExist();
    }
"""

BV_BLOCK = BV_ANCHOR + '''
    /// <summary>
    /// 左上角是否存在「自动对话」按钮（自动播放中为暂停双竖条图标）。
    /// 只匹配模板，便宜；供自动剧情补充判断，不改 <see cref="IsInTalkUi"/> 的语义。
    /// </summary>
    public static bool HasAutoTalkButton(ImageRegion captureRa)
    {
        using var ra = captureRa.Find(RecognitionAssets.Get("AutoSkip", "StopAutoButton", captureRa.Width, captureRa.Height));
        return ra.IsExist();
    }

    private static readonly object AutoTalkOcrGate = new();
    private static long _autoTalkOcrStamp = long.MinValue;
    private static bool _autoTalkOcrHit;

    /// <summary>
    /// 是否处于「自动对话」界面：左上角识别自动对话按钮（双竖条），
    /// 或识别到「播放中 / 自动播放」文字。有些剧情没有隐藏界面（小眼睛）按钮，
    /// 但自动对话按钮/文字仍在；只在自动剧情场景使用。
    /// </summary>
    /// <param name="captureRa">当前帧</param>
    /// <param name="includeText">
    /// 是否允许 OCR 文字兜底。OCR 按 700ms 节流缓存，避免每帧都跑；
    /// 调度器判断是否要调用自动剧情时也走这里。
    /// </param>
    public static bool IsInAutoTalkUi(ImageRegion captureRa, bool includeText = true)
    {
        if (HasAutoTalkButton(captureRa))
        {
            return true;
        }

        if (!includeText)
        {
            return false;
        }

        var now = Environment.TickCount64;
        lock (AutoTalkOcrGate)
        {
            if (now - _autoTalkOcrStamp < 700)
            {
                return _autoTalkOcrHit;
            }
        }

        var hit = false;
        try
        {
            using var ra = captureRa.Find(RecognitionAssets.Get("AutoSkip", "PlayingText", captureRa.Width, captureRa.Height));
            hit = ra.IsExist();
        }
        catch (Exception)
        {
            // OCR 失败按未识别处理，不能打断触发器
        }

        lock (AutoTalkOcrGate)
        {
            _autoTalkOcrStamp = now;
            _autoTalkOcrHit = hit;
        }

        return hit;
    }
'''

DISPATCHER_ANCHOR = """                    foreach (var trigger in needRunTriggers)
                    {
                        if ((PrevGameUiCategory != content.CurrentGameUiCategory || (DateTime.Now - PrevGameUiChangeTime).TotalSeconds <= 30) // UI变化了后的30s内则所有触发器执行一遍
                            || trigger.SupportsGameUiCategory(content.CurrentGameUiCategory))
                        {
                            trigger.OnCapture(content);
                            speedTimer.Record(trigger.Name);
                        }
                    }"""

DISPATCHER_NEW = """                    foreach (var trigger in needRunTriggers)
                    {
                        // 自动剧情特例：有些剧情对话没有隐藏界面（小眼睛）按钮，
                        // 但左上角有「自动对话」按钮/文字，此时也要让自动剧情继续处理。
                        // 主界面一定不是对话，先用派蒙图标挡掉，避免日常跑图时反复 OCR。
                        var autoSkipInTalk = trigger is AutoSkipTrigger
                                             && content.CurrentGameUiCategory == GameUiCategory.Unknown
                                             && !Bv.IsInMainUi(content.CaptureRectArea)
                                             && Bv.IsInAutoTalkUi(content.CaptureRectArea);
                        if ((PrevGameUiCategory != content.CurrentGameUiCategory || (DateTime.Now - PrevGameUiChangeTime).TotalSeconds <= 30) // UI变化了后的30s内则所有触发器执行一遍
                            || trigger.SupportsGameUiCategory(content.CurrentGameUiCategory)
                            || autoSkipInTalk)
                        {
                            trigger.OnCapture(content);
                            speedTimer.Record(trigger.Name);
                        }
                    }"""

PATH_EXECUTOR = "BetterGenshinImpact/GameTask/AutoPathing/PathExecutor.cs"

AUTO_SKIP_NEW = '''    /// <summary>
    /// 是否在剧情对话中：优先认「自动对话」按钮/文字，小眼睛（隐藏界面）只作兼容兜底；
    /// 有些对话没有小眼睛按钮，只认它会直接跳过整段自动剧情。
    /// </summary>
    private static bool IsInAutoSkipTalk(ImageRegion region)
        => Bv.IsInAutoTalkUi(region) || Bv.IsInTalkUi(region);

    private async Task AutoSkip()
    {
        using var ra = _runtime.CaptureToRectArea();
        if (!IsInAutoSkipTalk(ra))
        {
            return;
        }

        Logger.LogWarning("进入剧情，自动点击剧情直到结束");

        if (_autoSkipTrigger == null)
        {
            _autoSkipTrigger = new AutoSkipTrigger(_runtime, _config, new AutoSkipConfig
            {
                Enabled = true,
                QuicklySkipConversationsEnabled = true, // 快速点击过剧情
                ClosePopupPagedEnabled = true,
                ClickChatOption = "优先选择最后一个选项",
            });
            // 这个实例由路径追踪自己驱动，不经过调度器，需要手动进入启用状态
            _autoSkipTrigger.OnEnabled(null);
        }

        int noTalkIconTimes = 0;

        while (true)
        {
            using var captureContent = new CaptureContent(_runtime.CaptureToRectArea());
            var currentCapture = captureContent.CaptureRectArea;
            if (IsInAutoSkipTalk(currentCapture))
            {
                _autoSkipTrigger.OnCapture(captureContent);
                noTalkIconTimes = 0;
            }
            else
            {
                noTalkIconTimes++;
                if (noTalkIconTimes > 10)
                {
                    Logger.LogInformation("自动剧情结束");
                    break;
                }
            }

            await _runtime.Delay(210, ct);
        }
    }
'''

BLUE_TRACK_BLOCK = '''    "BlueTrackPoint": {
      "type": "TemplateMatch",
      "template": "blue_track_point_28x.png",
      "roi": "@blueTrack",
      "threshold": 0.6,
      "draw": true
    },'''

YELLOW_TRACK_BLOCK = BLUE_TRACK_BLOCK + '''
    "YellowTrackPoint": {
      "type": "TemplateMatch",
      "template": "yellow_track_point_28x.png",
      "roi": "@blueTrack",
      "threshold": 0.6,
      "draw": true
    },'''


def patch_auto_talk() -> None:
    # 1) BvStatus：补充自动对话图标 / 文字识别
    path = ROOT / BV_STATUS
    if not path.is_file():
        print(f"[x] 找不到 {BV_STATUS}", file=sys.stderr)
        raise SystemExit(2)
    text = path.read_text(encoding="utf-8")
    if "IsInAutoTalkUi" in text:
        print("[=] 自动对话识别：BvStatus 已存在，跳过")
    elif BV_ANCHOR not in text:
        print(f"[x] {BV_STATUS} 缺少 IsInTalkUi 锚点，上游结构可能已改动", file=sys.stderr)
        raise SystemExit(3)
    else:
        path.write_text(text.replace(BV_ANCHOR, BV_BLOCK, 1), encoding="utf-8")
        print("[+] 自动对话识别：BvStatus 补充 IsInAutoTalkUi")

    # 2) 触发器调度：自动剧情在没有小眼睛的对话里也能继续跑
    patch(TRIGGER_DISPATCHER, "autoSkipInTalk", DISPATCHER_ANCHOR, DISPATCHER_NEW,
          "自动对话识别：调度器特判")

    # 3) PathExecutor 内置 AutoSkip 循环改认自动对话按钮
    path = ROOT / PATH_EXECUTOR
    if not path.is_file():
        print(f"[x] 找不到 {PATH_EXECUTOR}", file=sys.stderr)
        raise SystemExit(2)
    text = path.read_text(encoding="utf-8")
    if "IsInAutoSkipTalk" in text:
        print("[=] 自动对话识别：PathExecutor 已改，跳过")
    else:
        start = text.find("    private async Task AutoSkip()")
        end = text.find("    private void EndJudgment", start) if start != -1 else -1
        if start == -1 or end == -1:
            print(f"[x] {PATH_EXECUTOR} 里找不到 AutoSkip 方法，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        text = text[:start] + AUTO_SKIP_NEW + "\n" + text[end:]
        path.write_text(text, encoding="utf-8")
        print("[+] 自动对话识别：PathExecutor AutoSkip 循环")

    # 4) 任务追踪黄标模板（跟随任务黄标走路用）
    path = ROOT / ELEMENT_RECOGNITION
    if not path.is_file():
        print(f"[x] 找不到 {ELEMENT_RECOGNITION}", file=sys.stderr)
        raise SystemExit(2)
    text = path.read_text(encoding="utf-8")
    if "YellowTrackPoint" in text:
        print("[=] 任务黄标模板：已存在，跳过")
    elif BLUE_TRACK_BLOCK not in text:
        print(f"[x] {ELEMENT_RECOGNITION} 缺少 BlueTrackPoint 锚点，上游可能已改动", file=sys.stderr)
        raise SystemExit(3)
    else:
        path.write_text(text.replace(BLUE_TRACK_BLOCK, YELLOW_TRACK_BLOCK, 1), encoding="utf-8")
        print("[+] 任务黄标模板 YellowTrackPoint")


# ---------------------------------------------------------------- 22. 剧情容器接入
#
# 页面、VM、引擎、资源都是特别版自有文件（在 KEEP 里），但 App.xaml.cs 注册、
# MainWindow 导航项与代码后置都落在上游文件上，同步覆盖后必须补回。

STORY_APP_ANCHOR = "                services.AddView<AiSettingsPage, AiSettingsPageViewModel>();"
STORY_APP_BLOCK = STORY_APP_ANCHOR + """
                // 剧情容器：原生内置模块，路网/剧情数据随客户端发布
                services.AddView<StoryContainerPage, StoryContainerPageViewModel>();
                services.AddTransient<StoryContainerWindowViewModel>();
                services.AddTransient<StoryContainerWindow>();"""

STORY_NAV_ANCHOR = '''                        <ui:NavigationViewItem Content="{i18n:T 地图追踪}"
                                               NavigationCacheMode="Enabled"
                                               TargetPageType="{x:Type pages:MapPathingPage}">
                            <ui:NavigationViewItem.Icon>
                                <ui:SymbolIcon Symbol="Map24" />
                            </ui:NavigationViewItem.Icon>
                        </ui:NavigationViewItem>'''

STORY_NAV_BLOCK = STORY_NAV_ANCHOR + '''
                        <ui:NavigationViewItem Content="剧情容器"
                                               PreviewMouseLeftButtonDown="StoryContainerNavItem_PreviewMouseLeftButtonDown">
                            <ui:NavigationViewItem.Icon>
                                <ui:SymbolIcon Symbol="BookOpen24" />
                            </ui:NavigationViewItem.Icon>
                        </ui:NavigationViewItem>'''

STORY_CS_CTOR = """    public MainWindow(MainWindowViewModel viewModel, INavigationService navigationService, ISnackbarService snackbarService)
    {"""

STORY_CS_HANDLER = """    /// <summary>导航里的「剧情容器」是独立窗口，不开主窗口内的页面。</summary>
    private void StoryContainerNavItem_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        StoryContainerWindow.ShowOrActivate();
        e.Handled = true;
    }

""" + STORY_CS_CTOR


def patch_story_container() -> None:
    # 1) App.xaml.cs 注册页面/窗口
    patch(APP, "StoryContainerPageViewModel", STORY_APP_ANCHOR, STORY_APP_BLOCK,
          "剧情容器页面注册")

    # 2) MainWindow.xaml 导航项，放在「全自动 → 地图追踪」后面
    patch(MAIN_WINDOW, "StoryContainerNavItem_PreviewMouseLeftButtonDown",
          STORY_NAV_ANCHOR, STORY_NAV_BLOCK, "剧情容器导航项")

    # 3) MainWindow.xaml.cs：using + 点击打开独立窗口
    path = ROOT / MAIN_WINDOW_CS
    if not path.is_file():
        print(f"[x] 找不到 {MAIN_WINDOW_CS}", file=sys.stderr)
        raise SystemExit(2)
    text = path.read_text(encoding="utf-8")
    if "using BetterGenshinImpact.View.Windows;" not in text:
        anchor = "using BetterGenshinImpact.View.Behavior;"
        if anchor not in text:
            print(f"[x] {MAIN_WINDOW_CS} 缺少 using 锚点：{anchor}", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(anchor, anchor + "\nusing BetterGenshinImpact.View.Windows;", 1)
        path.write_text(text, encoding="utf-8")
        print("[+] 剧情容器代码：补充 using")
    if "StoryContainerNavItem_PreviewMouseLeftButtonDown" not in text:
        if STORY_CS_CTOR not in text:
            print(f"[x] {MAIN_WINDOW_CS} 缺少构造函数锚点，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(STORY_CS_CTOR, STORY_CS_HANDLER, 1)
        path.write_text(text, encoding="utf-8")
        print("[+] 剧情容器代码：导航点击处理")
    else:
        print("[=] 剧情容器代码：已存在，跳过")


# ---------------------------------------------------------------- 23. 语音栈与崩溃捕获接入
#
# 语音（CosyVoice3 + Edge TTS 兜底）与启动期原生崩溃捕获落在上游文件上：
# App.xaml.cs 的 DI 注册 / 静态构造、设置页 VM 的字段与构造注入。同步覆盖后靠这里补回。

VOICE_SETTINGS_VM = "BetterGenshinImpact/ViewModel/Pages/CommonSettingsPageViewModel.cs"

VOICE_APP_USINGS_ANCHOR = "using BetterGenshinImpact.Service.I18n;"
VOICE_APP_USINGS = """using BetterGenshinImpact.Service.Voice;
using BetterGenshinImpact.Service.Voice.CosyVoice;
""" + VOICE_APP_USINGS_ANCHOR

VOICE_CRASH_ANCHOR = """    private readonly IHost _host = CreateHost();

    /// <summary>在 WPF 初始化资源之前发布已构建的应用服务。</summary>"""
VOICE_CRASH_BLOCK = """    private readonly IHost _host = CreateHost();

    static App()
    {
        // 先于宿主构建安装原生崩溃捕获，启动早期崩溃也能留下 dump。
        Core.Special.CrashCapture.Install();
    }

    /// <summary>在 WPF 初始化资源之前发布已构建的应用服务。</summary>"""

VOICE_DI_ANCHOR = "                services.AddSingleton<QqBotService>();"
VOICE_DI_BLOCK = """                // AI 语音：本地 CosyVoice3 走 ONNX Runtime，在线 Edge 音色做兜底
                services.AddSingleton<CosyVoiceModelStore>();
                services.AddSingleton<CosyVoiceEngine>();
                services.AddSingleton<EdgeTtsClient>();
                services.AddSingleton<VoiceSynthesisService>();
""" + VOICE_DI_ANCHOR

VOICE_VM_USINGS_ANCHOR = "using BetterGenshinImpact.Service.Interface;"
VOICE_VM_USINGS = """using BetterGenshinImpact.Service.Voice;
using BetterGenshinImpact.Service.Voice.CosyVoice;
""" + VOICE_VM_USINGS_ANCHOR

VOICE_VM_FIELDS_ANCHOR = """    private readonly IStorageService _storageService;
"""
VOICE_VM_FIELDS_BLOCK = VOICE_VM_FIELDS_ANCHOR + """
    /// <summary>
    /// 语音合成入口，用来读模型状态。
    /// </summary>
    private readonly VoiceSynthesisService _voiceService;

    /// <summary>
    /// 语音模型仓库，负责下载与完整性检查。
    /// </summary>
    private readonly CosyVoiceModelStore _voiceModelStore;
"""

VOICE_VM_CTOR_ANCHOR = """        NetworkSettingsViewModel networkSettings, PluggableRegistry pluggables, GameTextService gameTextService)
    {
        NetworkSettings = networkSettings;"""
VOICE_VM_CTOR_BLOCK = """        NetworkSettingsViewModel networkSettings, PluggableRegistry pluggables, GameTextService gameTextService,
        VoiceSynthesisService voiceService, CosyVoiceModelStore voiceModelStore)
    {
        NetworkSettings = networkSettings;
        _voiceService = voiceService;
        _voiceModelStore = voiceModelStore;
        RefreshVoiceStatus();"""


def patch_voice_stack() -> None:
    # 1) App.xaml.cs：using + 崩溃捕获 + 语音服务注册
    path = ROOT / APP
    text = path.read_text(encoding="utf-8")
    changed = False
    if "using BetterGenshinImpact.Service.Voice;" not in text:
        if VOICE_APP_USINGS_ANCHOR not in text:
            print(f"[x] {APP} 缺少语音 using 锚点", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(VOICE_APP_USINGS_ANCHOR, VOICE_APP_USINGS, 1)
        changed = True
        print("[+] 语音：补充 App using")

    if "CrashCapture.Install()" not in text:
        if VOICE_CRASH_ANCHOR not in text:
            print(f"[x] {APP} 缺少静态构造锚点，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(VOICE_CRASH_ANCHOR, VOICE_CRASH_BLOCK, 1)
        changed = True
        print("[+] 崩溃捕获：静态构造安装 CrashCapture")

    if "AddSingleton<CosyVoiceModelStore>" not in text:
        if VOICE_DI_ANCHOR not in text:
            print(f"[x] {APP} 缺少 QqBotService 注册锚点，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(VOICE_DI_ANCHOR, VOICE_DI_BLOCK, 1)
        changed = True
        print("[+] 语音：注册 CosyVoice 与合成服务")

    if changed:
        path.write_text(text, encoding="utf-8")

    # 2) 设置页 VM：语音字段与构造注入
    path = ROOT / VOICE_SETTINGS_VM
    if not path.is_file():
        print(f"[x] 找不到 {VOICE_SETTINGS_VM}", file=sys.stderr)
        raise SystemExit(2)
    text = path.read_text(encoding="utf-8")
    changed = False
    if "using BetterGenshinImpact.Service.Voice;" not in text:
        if VOICE_VM_USINGS_ANCHOR not in text:
            print(f"[x] {VOICE_SETTINGS_VM} 缺少 using 锚点", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(VOICE_VM_USINGS_ANCHOR, VOICE_VM_USINGS, 1)
        changed = True
    if "_voiceModelStore" not in text:
        if VOICE_VM_FIELDS_ANCHOR not in text:
            print(f"[x] {VOICE_SETTINGS_VM} 缺少存储服务字段锚点", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(VOICE_VM_FIELDS_ANCHOR, VOICE_VM_FIELDS_BLOCK, 1)
        changed = True
        print("[+] 语音：设置页 VM 字段")
    if "VoiceSynthesisService voiceService" not in text:
        if VOICE_VM_CTOR_ANCHOR not in text:
            print(f"[x] {VOICE_SETTINGS_VM} 缺少构造函数锚点，上游结构可能已改动", file=sys.stderr)
            raise SystemExit(3)
        text = text.replace(VOICE_VM_CTOR_ANCHOR, VOICE_VM_CTOR_BLOCK, 1)
        changed = True
        print("[+] 语音：设置页 VM 构造注入与状态刷新")
    if changed:
        path.write_text(text, encoding="utf-8")


# ---------------------------------------------------------------- 24. 内置音乐播放器
#
# 特别版内置的音乐播放器：页面和业务代码在 Core/Music 等新增文件里（走 KEEP），
# 这里只补 App.xaml.cs 的 DI 注册/using 与 MainWindow.xaml 的侧边栏入口。
# 播放引擎是主程序自己的可插拔能力 music_engine（builtin.naudio 为默认实现），
# 插件页的「功能选择」会自动多出「音乐播放引擎」一行。

MUSIC_APP_ANCHOR = "                services.AddView<MusicPage, MusicPageViewModel>();"
MUSIC_APP_BLOCK = MUSIC_APP_ANCHOR + """
                // 内置音乐播放器：播放引擎为可插拔能力 music_engine
                services.AddView<MusicPlayerPage, MusicPlayerPageViewModel>();
                services.AddSingleton<MusicPlayerService>();"""

MUSIC_NAV_ANCHOR = '''                        <ui:NavigationViewItem Content="{i18n:T 自动演奏}"
                                               NavigationCacheMode="Enabled"
                                               TargetPageType="{x:Type pages:MusicPage}">
                            <ui:NavigationViewItem.Icon>
                                <ui:SymbolIcon Symbol="MusicNote224" />
                            </ui:NavigationViewItem.Icon>
                        </ui:NavigationViewItem>'''

MUSIC_NAV_BLOCK = MUSIC_NAV_ANCHOR + '''
                        <ui:NavigationViewItem Content="音乐播放"
                                               NavigationCacheMode="Enabled"
                                               TargetPageType="{x:Type pages:MusicPlayerPage}">
                            <ui:NavigationViewItem.Icon>
                                <ui:SymbolIcon Symbol="Headphones24" />
                            </ui:NavigationViewItem.Icon>
                        </ui:NavigationViewItem>'''


def patch_music_player() -> None:
    patch(APP, "MusicPlayerPageViewModel", MUSIC_APP_ANCHOR, MUSIC_APP_BLOCK, "音乐播放器页面注册")
    patch(MAIN_WINDOW, "pages:MusicPlayerPage", MUSIC_NAV_ANCHOR, MUSIC_NAV_BLOCK, "侧边栏音乐播放器入口")

    path = ROOT / APP
    text = path.read_text(encoding="utf-8")
    if "using BetterGenshinImpact.Core.Music;" not in text:
        anchor = "using BetterGenshinImpact.Core.Mask;"
        if anchor not in text:
            print(f"[x] {APP} 缺少 using 锚点：{anchor}", file=sys.stderr)
            raise SystemExit(3)
        path.write_text(text.replace(anchor, anchor + "\nusing BetterGenshinImpact.Core.Music;", 1),
                        encoding="utf-8")
        print("[+] 音乐播放器：App 补充 using")


# ---------------------------------------------------------------- 25. Pulonia 旧数据兼容
#
# 7.13 同步的上游 Pulonia 重构把计划格式 v4→v6、运行状态 v7→v9，且明确不读取旧格式。
# 兼容逻辑在 Pulonia/Compatibility/PuloniaLegacyCompat.cs（走 KEEP），这里只把读取入口接上：
#   - 计划/历史/快照：删废弃字段后按当前格式读（PuloniaTaskJson 三个入口）
#   - 运行状态：旧格式备份后重置为空状态（PuloniaTaskStore.LoadStateAsync + 结果提示）

PULONIA_JSON = "BetterGenshinImpact/Pulonia/Services/PuloniaTaskJson.cs"
PULONIA_STORE = "BetterGenshinImpact/Pulonia/Services/PuloniaTaskStore.cs"
PULONIA_STATE_RESULT = "BetterGenshinImpact/Pulonia/Models/PuloniaTaskStateLoadResult.cs"
PULONIA_RUN_STATE_STORE = "BetterGenshinImpact/Pulonia/Services/PuloniaTaskRunStateStore.cs"
PULONIA_SERVICE = "BetterGenshinImpact/Pulonia/Services/PuloniaTaskService.cs"
PULONIA_RUN_OVERVIEW = "BetterGenshinImpact/Pulonia/Services/PuloniaTaskStore.RunOverview.cs"

LEGACY_PLAN_ANCHOR = """    public static PuloniaTaskPlan ReadPlan(string json)
    {
        var plan = Read<PuloniaTaskPlan>(json);"""
LEGACY_PLAN_BLOCK = """    public static PuloniaTaskPlan ReadPlan(string json)
    {
        var plan = Read<PuloniaTaskPlan>(PuloniaLegacyCompat.UpgradePlanJson(json));"""

LEGACY_SNAPSHOT_ANCHOR = "    public static PuloniaTaskSnapshot ReadSnapshot(string json) => Read<PuloniaTaskSnapshot>(json);"
LEGACY_SNAPSHOT_BLOCK = "    public static PuloniaTaskSnapshot ReadSnapshot(string json) => Read<PuloniaTaskSnapshot>(PuloniaLegacyCompat.UpgradeSnapshotJson(json));"

LEGACY_RECORD_ANCHOR = """    public static PuloniaTaskRunRecord ReadRunRecord(string json)
    {
        var record = Read<PuloniaTaskRunRecord>(json);"""
LEGACY_RECORD_BLOCK = """    public static PuloniaTaskRunRecord ReadRunRecord(string json)
    {
        var record = Read<PuloniaTaskRunRecord>(PuloniaLegacyCompat.UpgradeRunRecordJson(json));"""

LEGACY_STATE_LOAD_ANCHOR = """            _preserveStateBackups.Remove(path);
            var json = await ReadIfExistsAsync(path, ct).ConfigureAwait(false);"""
LEGACY_STATE_LOAD_BLOCK = """            _preserveStateBackups.Remove(path);
            if (PuloniaLegacyCompat.TryResetLegacyState(path, out _))
            {
                // 旧版运行状态无法安全升级：已备份并重置为空状态，调度按当前格式重新建立
                return new PuloniaTaskStateLoadResult(new PuloniaTaskState(), false, true);
            }

            var json = await ReadIfExistsAsync(path, ct).ConfigureAwait(false);"""

LEGACY_STATE_RESULT_ANCHOR = """    /// <summary>
    /// 建立状态读取结果。
    /// </summary>
    public PuloniaTaskStateLoadResult(PuloniaTaskState state, bool recoveredFromBackup)
    {
        State = state;
        RecoveredFromBackup = recoveredFromBackup;
    }"""
LEGACY_STATE_RESULT_BLOCK = """    /// <summary>
    /// 是否加载到旧版（升级前）运行状态并已备份重置。
    /// </summary>
    public bool LegacyStateReset { get; }

    /// <summary>
    /// 建立状态读取结果。
    /// </summary>
    public PuloniaTaskStateLoadResult(PuloniaTaskState state, bool recoveredFromBackup, bool legacyStateReset = false)
    {
        State = state;
        RecoveredFromBackup = recoveredFromBackup;
        LegacyStateReset = legacyStateReset;
    }"""

LEGACY_RUN_STATE_LOAD_ANCHOR = """        var loaded = await _store.LoadStateAsync(_instanceKey, ct).ConfigureAwait(false);
        Volatile.Write(ref _persistentState, loaded.State);"""
LEGACY_RUN_STATE_LOAD_BLOCK = """        var loaded = await _store.LoadStateAsync(_instanceKey, ct).ConfigureAwait(false);
        LegacyStateReset = loaded.LegacyStateReset;
        Volatile.Write(ref _persistentState, loaded.State);"""

LEGACY_RUN_STATE_PROP_ANCHOR = "    public Exception? Failure => Volatile.Read(ref _persistenceFailure);"
LEGACY_RUN_STATE_PROP_BLOCK = """    public Exception? Failure => Volatile.Read(ref _persistenceFailure);

    /// <summary>
    /// 加载时是否检测到旧版运行状态并已备份重置。
    /// </summary>
    public bool LegacyStateReset { get; private set; }"""

LEGACY_SERVICE_ANCHOR = """        if (await _runState.LoadAsync(ct).ConfigureAwait(false))
            Notify("运行状态已从备份回退；回退时间段内的游戏操作需要核验。");"""
LEGACY_SERVICE_BLOCK = LEGACY_SERVICE_ANCHOR + """
        if (_runState.LegacyStateReset)
            Notify("检测到旧版运行状态（升级前格式），已备份为 legacy 文件并重置；旧状态中的排队与未完成记录不会自动重放。");"""

LEGACY_OVERVIEW_ANCHOR = "        => await ReadIfExistsAsync(path, ct).ConfigureAwait(false) is { } json ? PuloniaTaskJson.ReadState(json) : null;"
LEGACY_OVERVIEW_BLOCK = "        => await ReadIfExistsAsync(path, ct).ConfigureAwait(false) is { } json ? PuloniaLegacyCompat.ReadStateOrNull(json) : null;"


def patch_pulonia_legacy() -> None:
    patch(PULONIA_JSON, "PuloniaLegacyCompat.UpgradePlanJson", LEGACY_PLAN_ANCHOR, LEGACY_PLAN_BLOCK,
          "Pulonia 旧计划格式兼容")
    patch(PULONIA_JSON, "PuloniaLegacyCompat.UpgradeSnapshotJson", LEGACY_SNAPSHOT_ANCHOR, LEGACY_SNAPSHOT_BLOCK,
          "Pulonia 旧快照格式兼容")
    patch(PULONIA_JSON, "PuloniaLegacyCompat.UpgradeRunRecordJson", LEGACY_RECORD_ANCHOR, LEGACY_RECORD_BLOCK,
          "Pulonia 旧历史记录格式兼容")
    patch(PULONIA_STORE, "PuloniaLegacyCompat.TryResetLegacyState", LEGACY_STATE_LOAD_ANCHOR, LEGACY_STATE_LOAD_BLOCK,
          "Pulonia 旧运行状态备份重置")
    patch(PULONIA_STATE_RESULT, "LegacyStateReset", LEGACY_STATE_RESULT_ANCHOR, LEGACY_STATE_RESULT_BLOCK,
          "Pulonia 状态读取结果标记")
    patch(PULONIA_RUN_STATE_STORE, "LegacyStateReset = loaded.LegacyStateReset;",
          LEGACY_RUN_STATE_LOAD_ANCHOR, LEGACY_RUN_STATE_LOAD_BLOCK, "Pulonia 运行状态重置标记透传")
    patch(PULONIA_RUN_STATE_STORE, "public bool LegacyStateReset", LEGACY_RUN_STATE_PROP_ANCHOR,
          LEGACY_RUN_STATE_PROP_BLOCK, "Pulonia 运行状态重置属性")
    patch(PULONIA_SERVICE, "_runState.LegacyStateReset", LEGACY_SERVICE_ANCHOR, LEGACY_SERVICE_BLOCK,
          "Pulonia 旧运行状态重置提示")
    patch(PULONIA_RUN_OVERVIEW, "PuloniaLegacyCompat.ReadStateOrNull", LEGACY_OVERVIEW_ANCHOR, LEGACY_OVERVIEW_BLOCK,
          "Pulonia 旧状态只读兼容")


def main() -> int:
    ensure_packages()
    ensure_onnx_runtime()
    ensure_asset_copies()
    patch_download_category()
    patch(ENGINE_EXTEND, 'AddHostObject("ocr"', HOST_ANCHOR,
          HOST_ANCHOR + HOST_BLOCK, "脚本宿主 ocr/quest/ai")
    patch(APP, "services.AddSingleton<AiKernel>();", APP_ANCHOR,
          APP_ANCHOR + APP_BLOCK, "注册 AiKernel")
    patch(PATH_EXECUTOR, "TryAiRescueAsync(screen, waypoint, position)", STUCK_ANCHOR,
          STUCK_BLOCK, "跑图卡死 AI 接管")
    patch_page()
    patch(SETTINGS_VM, "TestAiConnection", VM_ANCHOR,
          VM_BLOCK + VM_ANCHOR, "设置页测试命令")
    patch(UPDATE_SERVICE, "SpecialUpdater.TryHandleAsync", UPDATE_ANCHOR,
          UPDATE_HOOK + UPDATE_ANCHOR, "更新检查改道")
    patch(APP, "AddView<AiSettingsPage", PAGE_REG_ANCHOR,
          PAGE_REG_ANCHOR + PAGE_REG_BLOCK, "注册 AI 助手页")
    patch(MAIN_WINDOW, "pages:AiSettingsPage", NAV_ANCHOR,
          NAV_BLOCK, "侧边栏 AI 助手入口")
    patch(APP_HOST, "AgentPanelWindow.EnsureGlobalHotkey", APP_HOST_ANCHOR,
          APP_HOST_ANCHOR + APP_HOST_BLOCK, "助手小面板快捷键")
    patch_global_search()
    patch_version_requirement()
    patch_plugin_market()
    patch_special_settings_cards()
    patch_remote_task_and_logging()
    patch_plugin_version_compare()
    patch_game_overview()
    patch_resin_board()
    patch_auto_talk()
    patch_story_container()
    patch_music_player()
    patch_pulonia_legacy()
    patch_voice_stack()

    # EngineExtend / App / VM 需要引用 Core.Ai 里的 AiKernel
    for rel, anchor, line in (
        (ENGINE_EXTEND, "using BetterGenshinImpact.Core.Config;", "using BetterGenshinImpact.Core.Ai;\n"),
        (APP, "using BetterGenshinImpact.Core.Config;", "using BetterGenshinImpact.Core.Ai;\n"),
        (SETTINGS_VM, "using BetterGenshinImpact.Core.Config;", "using BetterGenshinImpact.Core.Ai;\n"),
    ):
        path = ROOT / rel
        text = path.read_text(encoding="utf-8")
        if "using BetterGenshinImpact.Core.Ai;" not in text:
            if anchor not in text:
                print(f"[x] {rel} 缺少 using 锚点：{anchor}", file=sys.stderr)
                return 3
            path.write_text(text.replace(anchor, line + anchor, 1), encoding="utf-8")
            print(f"[+] {rel} 补充 using")

    # UpdateService 需要引用 SpecialUpdater
    update_path = ROOT / UPDATE_SERVICE
    update_text = update_path.read_text(encoding="utf-8")
    if "using BetterGenshinImpact.Core.Special;" not in update_text:
        using_anchor = "using BetterGenshinImpact.Helpers;"
        if using_anchor not in update_text:
            print(f"[x] {UPDATE_SERVICE} 缺少 using 锚点：{using_anchor}", file=sys.stderr)
            return 3
        update_path.write_text(
            update_text.replace(using_anchor, "using BetterGenshinImpact.Core.Special;\n" + using_anchor, 1),
            encoding="utf-8")
        print(f"[+] {UPDATE_SERVICE} 补充 using")

    print("完成")
    return 0


if __name__ == "__main__":
    sys.exit(main())
