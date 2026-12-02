# 体力计划看板

挑内容 → 排次数 → 算体力够不够。放在导航「体力计划(test)」，紧跟「狛荷屋(test)」。

- 代码：`Core/ResinBoard/`（数据 + 计算）、`View/Pages/ResinPlannerPage.xaml`、`ViewModel/Pages/ResinPlannerPageViewModel.cs`
- 数据：`GameTask/GenshinDatabase/Assets/resin_targets.json`，由 `tools/resin-plan/build_targets.py` 生成
- 存档：`User/ResinPlanner/plan.json`（树脂快照、计划行、配队名单）

## 和独立任务里的「体力计划」是什么关系

| | 独立任务 → 体力计划 | 本页 |
|---|---|---|
| 定位 | 执行器：真的去刷，边刷边算预算 | 预演：还没开打，先算够不够 |
| 触发 | 一条龙 / 独立任务 | 手动打开，只读不驱动游戏 |
| 数据 | 游戏内实时识别 | 手填 + 一键读顶栏 + 按时间推算 |
| 代码 | `GameTask/ResinPlan/` | `Core/ResinBoard/` |

两边共用同一套规则：20 体一档、周本 60（每周前 3 次 30）、浓缩折 60 点、8 分钟回 1 点。

## 内容清单

`build_targets.py` 只从仓库已有资产里拼，不额外抓网：

| 分类 | 数量 | 来源 | 单次 |
|---|---|---|---|
| 圣遗物秘境 | 22 | `domains.json` type=artifact | 20 |
| 天赋秘境 | 8 | type=talent | 20 |
| 武器秘境 | 8 | type=weapon | 20 |
| 地脉花 | 2 | type=material | 20 |
| 周本 | 14 | type=weekly | 60 |
| 首领 | 45 | `AutoBoss/Assets/Pathing/*.json` 文件名 | 40 |

合计 99 项。首领用 AutoBoss 的路径名单而不是全网 BOSS 表，因为体力计划只该列出「点下去真能自动打完」的内容。

`domains.json` 里 type=quest 的 22 个一次性秘境不进清单——不能重复刷。

首领文件名带后缀噪音（`科培琉司的劫罚战斗后快速前往.json`），脚本循环剥到稳定为止，否则会出现「科培琉司的劫罚战斗后快速」这种假条目。

## 计算

```
可支付 = 原粹 + 浓缩 × 60
计划总点 = Σ(单次 × 次数)
缺口 = max(0, 总点 - 可支付)
自然回复 = 缺口 × 8 分钟
需合成浓缩 = ceil(缺口 / 60)
```

页面上一行显示「x 次 · 共 y 体」，右边一个红/绿色的「够用，剩 N」或「缺 N 体」，下面补一行「自然回复约 … · 或合成 N 个浓缩」。

## 树脂从哪来

1. **读取游戏**：`BigMapResinReader.ReadAsync`（`Core/ResinBoard/`）—— 回主界面 → 按 M 开大地图 → 等 300ms → 截一张 → `ResinRecognition.RecognizeInBigMapTopBar` 认顶栏 → 关图。树脂本来就挂在大地图顶栏，所以不要求「在主界面」，只要游戏在跑就能读；窗口化、2K、UI 缩放都不影响，因为搜索范围按截图宽高算。读数和上限一起返回，失败时保留手填值并写明原因。
2. **按时间推算**：存档里记了最后读数和读数时间，按 8 分钟 1 点推到当前，满 200 封顶。
3. **手填**：NumberBox 直接改。

## 配队

计划行可以绑队伍名，执行时先切队伍再刷。现在的状态：

- **切换已有实现**：`SwitchPartyTask`（`GameTask/Common/Job/`），按队伍名正则匹配，逐页翻队伍列表，最多 16 页。
- **读取配队列表：未实现**。

读取要做的是「打开队伍界面 → OCR 每支队伍的名字 → OCR 队伍里 4 个角色的名字」。队伍名的识别区域 `SwitchPartyTask` 里已经有（`RegionOfInterest` 从 0,80 到删除按钮上沿），角色名没有现成坐标。

**为什么先不做**：角色名在队伍界面里的位置随分辨率、UI 缩放、是否显示角色等级变化，写死了大概率识别不到，而且在 Linux 环境里没法验证。这一块需要真机跑一次、把截图和坐标定下来，否则代码是「能编译、一跑就空」。

在补上之前，配队名单可以在页面上手工维护（`Parties` + 下拉），执行侧不受影响。

### 副本 → 队伍 的映射（2026-11-28 已落地）

入口在左栏：每个副本条右侧一个 104px 的队伍下拉，就地选默认队伍，不切页、不用先加计划。

- 存 `ResinBoardState.PartyMap`（`Dictionary<string,string>`，键是 `ResinTarget.Id`，值空串＝跟随当前队伍）
- 点「＋」或行主体加入计划时，按映射预填 `ResinPlanRow.PartyName`
- 左栏改映射时，计划里同一副本的行跟着换队；反过来计划行单独改**不**回写映射
- 改映射立即 `Save()` 落盘，底部状态栏提示「副本 → 队伍」
- 列表里的下拉要 `PreviewMouseWheel` 把滚轮转给外层 `ScrollViewer`，不然鼠标划过就改队伍
- 删队伍时同时清 `PartyMap` 里的引用，避免留下死名字

### 右侧「队伍配置」页签（2026-11-28 已落地）

右侧面板现在是两个页签：「本次计划」和「队伍配置」。队伍配置页上下两块：

**我的队伍**：2 列卡片网格（`ItemsControl` + 固定两列 `UniformGrid`）。每张卡：

| 元素 | 绑定 | 说明 |
|---|---|---|
| 队名 | `PartyCard.Name` | `TextBox` + `UpdateSourceTrigger=LostFocus`，改名后 `OnPartyRenamed` 把计划行、映射表、左栏下拉里的旧名字一起换掉；重名或空名会回退并提示 |
| 四格成员 | `PartyCard.Members` | 固定四个 38px 圆头像，取 `Core/GameOverview/Assets/avatars/<角色名>.png`；没图时显示灰圈，成员名另起一行 |
| 引用数 | `PartyCard.UsageText` | 计划行 + 映射表一起算，显示「计划 2 项 · 映射 1 个副本」 |

卡片右上角删除走已有的 `RemovePartyCommand`，会把 `Rows`、`PartyMap`、左栏下拉里的引用一起清掉。

**副本 → 队伍**：一行一个已设映射的副本，四列「副本 / 类型 / 执行队伍 / ✕」。映射存 `ResinBoardState.PartyMap`（`Dictionary<string,string>`，键是 `ResinTarget.Id`）；下拉首项是「跟随当前队伍」（空值），其余来自 `PartyOptions`。底部「＋ 添加映射」从 `MappingCandidates`（还没设映射的副本）里挑一个补上。三处显示（左栏下拉、映射表、计划行）通过 `OnMappingChanged` / `OnTargetItemChanged` 互相同步，改一处三处一起变。

## 执行（2026-11-28 已落地）

顶部「开始执行」调 `ResinBoardRunner.RunAsync`，按计划行顺序跑：

| 分类 | 走哪个任务 | 传什么 |
|---|---|---|
| 圣遗物 / 天赋 / 武器 | `AutoDomainTask.RunAsync` | `DomainName` = 副本名，`PartyName` = 行上的队伍，`ResinUsage` = 次数 |
| 首领 | `AutoBossTask.RunAsync` | `BossName`、`TeamName`、`ResinUsage` |
| 地脉花 | `AutoLeyLineOutcropTask.RunAsync` | `LeyLineOutcropType`（启示 / 藏金）、`Team`、`Country` 沿用自动地脉花配置 |
| 周本 | 跳过 | 没有可复用的征讨领域自动任务，返回「暂时只能手动打」，不假装能跑 |

三个任务内部都会按名字切队伍（`SwitchPartyTask`），所以执行器不再单独切一次。单行失败不中断后续行，结果逐行回填到页面日志。

跑完按成功的行扣减看板树脂：先扣原粹，不够的部分按 60 点一个折浓缩，并刷新 `ResinReadAt`。这样「排计划 → 执行 → 再排」不会把已消耗的体力重复算进去。要精确可以再点一次「读取游戏」。

## 后续

- [ ] 队伍界面 OCR：队伍名 + 角色名，产出 `PartyInfo.Members`
- [ ] 周本（征讨领域）：需要单独做一条「进本 → 战斗 → 领奖」的流程，或把 `TrounceDomain` 接进 `AutoDomainTask`
- [ ] 计划与独立任务的「体力计划」共用一份清单（目前执行走看板自己的 runner，独立任务仍按提升指南调度）
- [ ] 每个项目记住上次实际消耗，算「平均一趟多少体」
