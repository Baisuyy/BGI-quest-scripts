#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""同步后的静态闸门：确认特别版的东西都还在。

用法：python3 tools/bgi-special/verify_special.py

为什么需要这个：sync_source.py 用上游源码整份覆盖，patch_special.py 再按锚点贴回改动。
两者都可能「跑成功但结果不对」——

* 上游删了某个文件，而它不在 KEEP 里 → 文件没了，编译报错（还好，能发现）
* 上游改了某处结构，patch 锚点恰好还能匹配但语义变了 → 编译过了，功能没了（最难发现）
* 有人把特别版字段写回上游文件 → 当次没事，下次同步被覆盖

第三种最阴，2026-11-20 就是这么坏的：CommonConfig.cs 里放着 LogUploadMode，
同步一覆盖，远端分支连编译都过不去，而推送那一步是成功的。

本脚本只做静态检查，跑在同步 workflow 里、推送之前。任一项缺失就返回非 0，
workflow 会中止并开 issue——宁可这次不同步，也别推一个坏的分支上去。
"""

import pathlib
import sys

ROOT = pathlib.Path.cwd()

# 必须存在的文件/目录。这些是特别版的能力层，上游永远不会有。
MUST_EXIST = (
    "BetterGenshinImpact/Core/Special/",
    "BetterGenshinImpact/Core/Ai/",
    "BetterGenshinImpact/Core/Mys/",
    "BetterGenshinImpact/Service/RemoteTask/",
    "BetterGenshinImpact/GameTask/GenshinAccountSwitch/",
    "BetterGenshinImpact/Core/Config/CommonConfig.Special.cs",
    "BetterGenshinImpact/Core/Config/AllConfig.Special.cs",
    "BetterGenshinImpact/Core/Pathing/",
    "BetterGenshinImpact/GameTask/AutoPathing/PathProgressStore.cs",
    "Test/BetterGenshinImpact.UnitTest/HelperTests/RepeatSuppressorSinkTests.cs",
    # 旧插件市场：索引模型与配置（市场卡片 VM 与页面已由上游官方插件商店替代，不再保留）
    "BetterGenshinImpact/Core/Plugins/Market/",
    "BetterGenshinImpact/Core/Config/PluginMarketConfig.cs",
    "plugin-market/index.json",
    # 设置页的特别版卡片与日志策略（2026-11-26 同步把这两块从上游文件里吃掉了）
    "BetterGenshinImpact/View/Controls/SpecialSettingsCards.xaml",
    "BetterGenshinImpact/View/Controls/SpecialSettingsCards.xaml.cs",
    "BetterGenshinImpact/ViewModel/Pages/CommonSettingsPageViewModel.Special.cs",
    "BetterGenshinImpact/Core/Special/SpecialLogging.cs",
    # 秘境/周本数据库与首页游戏一览（2026-11-27/28 新增）
    "BetterGenshinImpact/GameTask/GenshinDatabase/",
    "BetterGenshinImpact/GameTask/GenshinDatabase/Assets/game-overview.json",
    "BetterGenshinImpact/Core/GameOverview/",
    "BetterGenshinImpact/Core/GameOverview/Assets/avatars.json",
    "BetterGenshinImpact/Core/GameOverview/Assets/weapons.json",
    "BetterGenshinImpact/View/Controls/GameOverviewPanel.xaml",
    "BetterGenshinImpact/ViewModel/Pages/HomePageViewModel.GameOverview.cs",
    "tools/game-overview/build_overview.py",
    "tools/game-overview/build_avatars.py",
    "tools/game-overview/build_weapon_icons.py",
    "tools/story-script/validate.py",
    "BetterGenshinImpact/Core/ResinBoard/",
    "BetterGenshinImpact/View/Pages/ResinPlannerPage.xaml",
    "BetterGenshinImpact/ViewModel/Pages/ResinPlannerPageViewModel.cs",
    "BetterGenshinImpact/GameTask/GenshinDatabase/Assets/resin_targets.json",
    "tools/resin-plan/build_targets.py",
    # 剧情容器：原生内置模块（页面、独立窗口、引擎、路网与剧情数据）
    "BetterGenshinImpact/Assets/StoryContainer/routenet.json",
    "BetterGenshinImpact/Assets/StoryContainer/story/index.json",
    "BetterGenshinImpact/GameTask/StoryContainer/StoryContainerEngine.cs",
    "BetterGenshinImpact/View/Pages/StoryContainerPage.xaml",
    "BetterGenshinImpact/View/Windows/StoryContainerWindow.xaml",
    "BetterGenshinImpact/ViewModel/Windows/StoryContainerWindowViewModel.cs",
    # 内置音乐播放器：引擎、业务、页面、配置（上游没有，靠 KEEP 保留）
    "BetterGenshinImpact/Core/Music/",
    "BetterGenshinImpact/Core/Music/IMusicPlayerEngine.cs",
    "BetterGenshinImpact/Core/Music/NaudioMusicPlayerEngine.cs",
    "BetterGenshinImpact/Core/Music/MusicPlayerService.cs",
    "BetterGenshinImpact/Core/Config/MusicPlayerConfig.cs",
    "BetterGenshinImpact/View/Pages/MusicPlayerPage.xaml",
    "BetterGenshinImpact/View/Pages/MusicPlayerPage.xaml.cs",
    "BetterGenshinImpact/ViewModel/Pages/MusicPlayerPageViewModel.cs",
    # Pulonia 旧数据兼容层（7.13 上游格式升级不兼容 7.12 用户数据）
    "BetterGenshinImpact/Pulonia/Compatibility/PuloniaLegacyCompat.cs",
    # 特别版 CI 不跟上游。这两个文件上游没有，靠 KEEP 的 .github/workflows/ 保留；
    # 一旦 KEEP 被误删，它们会被当成「上游已废弃文件」清掉，这里立刻报出来。
    ".github/workflows/build-special.yml",
    ".github/workflows/sync-upstream.yml",
)

# (文件, 必须出现的一段文本, 说明)。逐条对应 patch_special.py 里的一个补丁，
# 以及 Special 文件里的关键成员——漏一条就是补丁没贴上或字段被覆盖了。
MUST_CONTAIN = (
    ("BetterGenshinImpact/Core/Script/EngineExtend.cs",
     'AddHostObject("ocr"', "脚本宿主 ocr/quest/ai"),
    ("BetterGenshinImpact/App.xaml.cs",
     "AddSingleton<AiKernel>", "AiKernel 单例注册"),
    ("BetterGenshinImpact/App.xaml.cs",
     "AddView<AiSettingsPage", "AI 助手页注册"),
    ("BetterGenshinImpact/Service/ApplicationHostService.cs",
     "AgentPanelWindow.EnsureGlobalHotkey", "助手小面板快捷键"),
    # 远程任务 / QQ 机器人 / 日志增强：注册与日志链路都在上游文件里，靠补丁贴回
    ("BetterGenshinImpact/App.xaml.cs",
     "AddSingleton<QqBotService>", "QQ 机器人注册"),
    ("BetterGenshinImpact/App.xaml.cs",
     "AddSingleton<RemoteScheduleService>", "定时任务注册"),
    ("BetterGenshinImpact/App.xaml.cs",
     "SpecialLogging.ArchiveLegacyLog", "旧日志归档"),
    ("BetterGenshinImpact/App.xaml.cs",
     "RepeatSuppressorSink", "日志重复抑制"),
    ("BetterGenshinImpact/App.xaml.cs",
     "ErrorDiagnosticsSink", "出错自动攒诊断包"),
    ("BetterGenshinImpact/View/Pages/CommonSettingsPage.xaml",
     "controls:SpecialSettingsCards", "设置页引用特别版卡片"),
    ("BetterGenshinImpact/View/Controls/SpecialSettingsCards.xaml",
     "QqBotAppId", "机器人设置界面"),
    ("BetterGenshinImpact/ViewModel/Pages/CommonSettingsPageViewModel.Special.cs",
     "OnUploadLog", "日志上传命令"),
    # 特别版版本号在 SemVer 里低于同版本正式版，插件兼容性比较前必须剥掉 -special 后缀
    ("BetterGenshinImpact/Core/Config/Global.cs",
     "public static string StripSpecialSuffix", "版本后缀剥离已公开"),
    ("BetterGenshinImpact/Core/Plugins/Hosting/PluginCompatibility.cs",
     "Global.StripSpecialSuffix(", "插件版本比较剥后缀"),
    # 同步闸门本身：核心文件三方比较 + 基线传入，缺一条这道闸就形同虚设
    ("tools/bgi-special/sync_source.py",
     "def review_core", "核心文件三方比较"),
    (".github/workflows/sync-upstream.yml",
     "/tmp/upstream-base", "同步传入上次上游快照"),
    ("BetterGenshinImpact/Service/UpdateService.cs",
     "SpecialUpdater.TryHandleAsync", "更新检查改道"),
    ("BetterGenshinImpact/View/MainWindow.xaml",
     "pages:AiSettingsPage", "侧边栏 AI 助手入口"),
    ("BetterGenshinImpact/View/Pages/TaskSettingsPage.xaml",
     "controls:AiSettingsCard", "设置页 AI 卡片"),
    ("BetterGenshinImpact/GameTask/AutoPathing/PathExecutor.cs",
     "TryAiRescueAsync", "跑图卡死 AI 接管"),
    ("BetterGenshinImpact/Core/Config/CommonConfig.Special.cs",
     "_logUploadMode", "日志上传档位"),
    ("BetterGenshinImpact/Core/Config/CommonConfig.Special.cs",
     "_pathingResumeEnabled", "断点续跑开关"),
    ("BetterGenshinImpact/Core/Config/AllConfig.Special.cs",
     "AiConfig AiConfig", "内置 AI 配置节点"),
    ("BetterGenshinImpact/Core/Config/AllConfig.Special.cs",
     "RemoteTaskConfig RemoteTaskConfig", "远程任务配置节点"),
    # 全局搜索：新增文件靠 KEEP，改到的上游文件靠 patch_special
    ("BetterGenshinImpact/View/MainWindow.xaml",
     "GlobalSearchBox", "顶栏搜索框"),
    ("BetterGenshinImpact/App.xaml.cs",
     "AddView<SearchResultPage", "搜索结果页注册"),
    # 版本需求比较：上游文件，改一次被冲一次
    ("BetterGenshinImpact/Core/Config/Global.cs",
     "IsRequirementMet", "版本需求比较"),
    # 插件市场：页面与列表已由上游官方插件商店实现（PluginStoreView / PluginStoreViewModel）
    ("BetterGenshinImpact/App.xaml.cs",
     "AddSingleton<PluginMarketClient>", "插件市场注册"),
    ("BetterGenshinImpact/View/Pages/PluginsPage.xaml",
     "PluginStoreView", "插件页市场页签"),
    ("BetterGenshinImpact/ViewModel/Pages/Plugins/PluginsPageViewModel.cs",
     "PluginStoreViewModel", "插件市场列表"),
    # 首页游戏一览：HomePage.xaml 是上游文件，插的那行由 patch_special 第 19 节补回
    ("BetterGenshinImpact/View/Pages/HomePage.xaml",
     "<controls:GameOverviewPanel", "首页游戏一览面板引用"),
    ("BetterGenshinImpact/ViewModel/Pages/HomePageViewModel.GameOverview.cs",
     "GameOverviewAttach", "游戏一览挂载入口"),
    ("BetterGenshinImpact/Core/Config/CommonConfig.Special.cs",
     "showGameOverviewOnHome", "游戏一览开关"),
    # 首页一览的数据源：狛荷屋首页快照（版本 / 祈愿 / 活动 / 前瞻）
    ("BetterGenshinImpact/Core/GameOverview/KomaniyaOverviewClient.cs",
     "data/home.json", "狛荷屋首页数据源"),
    ("BetterGenshinImpact/Core/GameOverview/KomaniyaOverviewMapper.cs",
     "BuildWishCards", "狛荷屋卡池拆分"),
    ("BetterGenshinImpact/Core/GameOverview/Assets/komaniya-index.json",
     '"chars"', "狛荷屋 ID 索引"),
    ("BetterGenshinImpact/Core/GameOverview/BwikiOverviewParser.cs",
     "ParseAskPools", "卡池结构化解析"),
    ("BetterGenshinImpact/Core/GameOverview/BwikiOverviewParser.cs",
     "ParseAbyss", "渊月祝福解析"),
    ("BetterGenshinImpact/Core/GameOverview/BwikiOverviewParser.cs",
     "ParsePreview", "前瞻直播时间解析"),
    # 角色头像随包发布：断网 / 首启 / 换池都能立刻出图，运行时不撞 BWiki 的 WAF
    ("BetterGenshinImpact/Core/GameOverview/Assets/avatars.json",
     '"roles"', "角色头像索引"),
    ("BetterGenshinImpact/Core/GameOverview/GameOverviewService.cs",
     "AvatarAssetDir", "打包头像目录"),
    # 武器图标随包发布：五星 77 把透明底立绘，运行时兜底才联网
    ("BetterGenshinImpact/Core/GameOverview/Assets/weapons.json",
     '\"weapons\"', "武器图标索引"),
    ("BetterGenshinImpact/Core/GameOverview/GameOverviewService.cs",
     "WeaponAssetDir", "打包武器图标目录"),
    # 四星 UP 不再展示，集录池改成小标 + 小头像，三个分区可折叠
    ("BetterGenshinImpact/View/Controls/GameOverviewPanel.xaml",
     "ChronicledUp", "集录池小头像"),
    ("BetterGenshinImpact/View/Controls/GameOverviewPanel.xaml",
     "IsExpanded=\"True\"", "分区折叠"),
    # 体力计划看板：页面注册与导航项在上游文件里，靠 patch 第 20 节补回
    ("BetterGenshinImpact/App.xaml.cs",
     "AddView<ResinPlannerPage", "体力计划页面注册"),
    ("BetterGenshinImpact/View/MainWindow.xaml",
     "pages:ResinPlannerPage", "体力计划导航项"),
    ("BetterGenshinImpact/Core/ResinBoard/ResinBoardModels.cs",
     "ResinBoardCalculator", "体力预算计算"),
    # 剧情容器接入点在上游文件上，靠 patch_special 第 22 节补回
    ("BetterGenshinImpact/App.xaml.cs",
     "AddView<StoryContainerPage", "剧情容器页面注册"),
    ("BetterGenshinImpact/View/MainWindow.xaml",
     "StoryContainerNavItem_PreviewMouseLeftButtonDown", "剧情容器导航项"),
    ("BetterGenshinImpact/View/MainWindow.xaml.cs",
     "StoryContainerWindow.ShowOrActivate", "剧情容器独立窗口入口"),
    # 自动对话图标识别：BvStatus / 调度器 / PathExecutor 靠第 21 节补回
    ("BetterGenshinImpact/GameTask/Common/BgiVision/BvStatus.cs",
     "IsInAutoTalkUi", "自动对话识别"),
    ("BetterGenshinImpact/GameTask/AutoPathing/PathExecutor.cs",
     "IsInAutoSkipTalk", "跑图内置自动剧情识别"),
    # 内置音乐播放器：页面注册、导航项靠 patch_special 第 24 节补回
    ("BetterGenshinImpact/App.xaml.cs",
     "AddView<MusicPlayerPage", "音乐播放器页面注册"),
    ("BetterGenshinImpact/App.xaml.cs",
     "AddSingleton<MusicPlayerService>", "音乐播放服务注册"),
    ("BetterGenshinImpact/View/MainWindow.xaml",
     "pages:MusicPlayerPage", "音乐播放器导航项"),
    ("BetterGenshinImpact/Core/Config/AllConfig.Special.cs",
     "MusicPlayerConfig MusicPlayerConfig", "音乐播放器配置节点"),
    # Pulonia 旧数据兼容：读取入口靠 patch_special 第 25 节补回（上游同步会覆盖 Pulonia 文件）
    ("BetterGenshinImpact/Pulonia/Services/PuloniaTaskJson.cs",
     "PuloniaLegacyCompat.UpgradePlanJson", "Pulonia 旧计划兼容"),
    ("BetterGenshinImpact/Pulonia/Services/PuloniaTaskJson.cs",
     "PuloniaLegacyCompat.UpgradeRunRecordJson", "Pulonia 旧历史兼容"),
    ("BetterGenshinImpact/Pulonia/Services/PuloniaTaskJson.cs",
     "PuloniaLegacyCompat.UpgradeSnapshotJson", "Pulonia 旧快照兼容"),
    ("BetterGenshinImpact/Pulonia/Services/PuloniaTaskStore.cs",
     "PuloniaLegacyCompat.TryResetLegacyState", "Pulonia 旧状态重置"),
    ("BetterGenshinImpact/Pulonia/Models/PuloniaTaskStateLoadResult.cs",
     "LegacyStateReset", "Pulonia 状态读取结果标记"),
    ("BetterGenshinImpact/Pulonia/Services/PuloniaTaskService.cs",
     "LegacyStateReset", "Pulonia 旧状态重置提示"),
    ("BetterGenshinImpact/Pulonia/Services/PuloniaTaskStore.RunOverview.cs",
     "PuloniaLegacyCompat.ReadStateOrNull", "Pulonia 旧状态只读兼容"),
)

# 反向检查：这些上游文件里不该出现特别版字段。
# 一旦出现，说明有人把字段写回了会被覆盖的地方，下次同步必然丢失。
MUST_NOT_CONTAIN = (
    ("BetterGenshinImpact/Core/Config/CommonConfig.cs",
     ("_logUploadMode", "_logFileLevel", "_pathingResumeEnabled", "_lastNotifiedSpecialVersion"),
     "特别版字段请写在 CommonConfig.Special.cs"),

    ("BetterGenshinImpact/Core/Config/AllConfig.cs",
     ("AiConfig AiConfig", "RemoteTaskConfig RemoteTaskConfig", "MusicPlayerConfig MusicPlayerConfig"),
     "特别版节点请写在 AllConfig.Special.cs"),
)


def main() -> int:
    problems = []

    for rel in MUST_EXIST:
        path = ROOT / rel.rstrip("/")
        if not path.exists():
            problems.append(f"缺少 {rel}（特别版能力层被同步删掉了）")

    for rel, needle, label in MUST_CONTAIN:
        path = ROOT / rel
        if not path.is_file():
            problems.append(f"{label}：找不到 {rel}")
            continue
        if needle not in path.read_text(encoding="utf-8", errors="replace"):
            problems.append(f"{label}：{rel} 里没有「{needle}」")

    for rel, needles, hint in MUST_NOT_CONTAIN:
        path = ROOT / rel
        if not path.is_file():
            continue
        text = path.read_text(encoding="utf-8", errors="replace")
        for needle in needles:
            if needle in text:
                problems.append(f"{rel} 里出现了「{needle}」——{hint}")

    if problems:
        print(f"[x] 特别版完整性检查未通过，共 {len(problems)} 项：", file=sys.stderr)
        for item in problems:
            print(f"    - {item}", file=sys.stderr)
        print("", file=sys.stderr)
        print("    处理办法：", file=sys.stderr)
        print("    · 能力层文件缺失 → 加进 sync_source.py 的 KEEP", file=sys.stderr)
        print("    · 补丁标记缺失 → 看 patch_special.py 对应那条，锚点可能被上游改了", file=sys.stderr)
        print("    · 上游文件里有特别版字段 → 搬到同名的 *.Special.cs", file=sys.stderr)
        return 1

    print(f"[+] 完整性检查通过：{len(MUST_EXIST)} 项存在性、"
          f"{len(MUST_CONTAIN)} 项标记、{len(MUST_NOT_CONTAIN)} 项反向检查")
    return 0


if __name__ == "__main__":
    sys.exit(main())
