# 剧情脚本（Story Script）设计草案

> 状态：格式与方案已定，执行器未实现。本文先解决“脚本长什么样、怎么录、怎么跑、先做哪一步”。

## 1. 要解决什么

BGI 现在的「自动剧情」只是**触发器**：检测到对话就点、能跳就跳、选项按“第一个/最后一个/自定义关键词”选。它不知道自己在做哪个任务，也不知道下一步该去哪。

剧情脚本要补的是**任务级编排**：

```
传送到任务点 → 对话（按剧本选选项）→ 战斗 → F 交互 → 等任务追踪更新 → 下一步
```

一句话：让“自动剧情”从“见对话就点”变成“按任务流程走”。

## 2. 为什么不用现成的

| 方案 | 为什么不合适 |
| --- | --- |
| 地图追踪 JSON | 只有坐标和点位动作，没有对话选项、任务状态、战斗编排 |
| JS 脚本 | 能写逻辑，但每个任务都写一遍代码，普通用户改不动 |
| 米游社任务频道 | 1130 条任务只有标题和简述，**没有步骤、没有坐标、没有选项文本**，只能当索引 |
| 攻略站 | 有流程，但是给人看的图文，结构化成本高，且版权与时效都不可控 |

所以剧情脚本必须是**独立格式**，并且配套一个**录制器**，否则手写不现实。

## 3. 文件与存放

```
<User>/StoryScript/<地区>/<任务名>.json
```

`<User>` 是 BGI 用户目录。子目录即分组，和地图追踪一致。脚本只读，执行时生成运行日志到 `log/`。

## 4. 格式

### 4.1 顶层

```json
{
  "schemaVersion": 1,
  "info": {
    "id": "liyue_legend_zhongli_2",
    "name": "钟离传说任务 第二幕",
    "type": "story",
    "version": "1.0",
    "bgi_version": "0.67.0",
    "region": "璃月",
    "min_adventure_rank": 40,
    "tags": ["传说任务", "钟离"],
    "note": "只覆盖对话与战斗，含解谜的段落需手动完成"
  },
  "steps": []
}
```

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `schemaVersion` | 是 | 固定 `1`，格式升级时递增 |
| `info.id` | 是 | 小写字母开头，`^[a-z][a-z0-9_]{2,63}$`，全局唯一 |
| `info.name` | 是 | 界面显示名 |
| `info.type` | 是 | 固定 `story` |
| `info.region` | 否 | 蒙德 / 璃月 / 稻妻 / 须弥 / 枫丹 / 纳塔 / 挪德卡莱 / 至冬 |
| `info.min_adventure_rank` | 否 | 低于此等级直接拒绝执行 |
| `info.note` | 否 | 给用户看的限制说明，比如“含解谜需手动” |

### 4.2 步骤通用字段

| 字段 | 类型 | 说明 |
| --- | --- | --- |
| `type` | string | 步骤类型，见下 |
| `comment` | string | 可选，运行日志里显示 |
| `timeout_sec` | int | 可选，默认 120，范围 5–3600 |
| `retry` | int | 可选，失败重试次数，默认 0，最大 3 |
| `optional` | bool | 可选，失败后跳过而不是中止整个脚本 |

### 4.3 步骤类型

#### `teleport` 传送

```json
{ "type": "teleport", "point": "璃月港", "comment": "去码头找船" }
```

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `point` | 二选一 | `tp.json` 里的传送点名，走 QuickTeleport |
| `x` / `y` | 二选一 | 地图坐标，走地图追踪的单点移动 |

`point` 匹配不到时执行器应报错并停下，不要静默用坐标兜底。

#### `talk` 对话

```json
{ "type": "talk", "option": "关于「岩王帝君」", "end_marker": "任务完成", "timeout_sec": 180 }
```

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `option` | 否 | 优先点击的选项文本；留空表示不干预，按全局自动剧情配置选 |
| `skip` | 否 | 是否快速跳过普通对话，默认 `true` |
| `end_marker` | 否 | 对话结束后应出现的任务追踪文本，用于确认这一段真的走完 |

执行方式：临时构造 `AutoSkipConfig { CustomPriorityOptionsEnabled = true, CustomPriorityOptions = option }`，用 `AutoSkipTrigger(runtime, config, customConfig)` 驱动，循环 `OnCapture` 直到剧情 UI 消失（`DisabledUiButton` 连续 10 帧不存在）。这一段可以直接照抄 `PathExecutor.AutoSkip()`。

#### `fight` 战斗

```json
{ "type": "fight", "strategy": "钟离队", "party": "输出队", "rounds": 3, "timeout_sec": 300 }
```

复用 `AutoFightTask`。`party` 非空时先切队；`rounds` 表示连续打几轮（波次怪）。

#### `interact` 交互

```json
{ "type": "interact", "key": "F", "hold_ms": 80, "wait_sec": 2 }
```

按一次交互键，用于开机关、捡任务道具、进入下一区域。`hold_ms` 避免部分机关需要长按。

#### `wait` 等待

```json
{ "type": "wait", "task_text": "前往群玉阁", "timeout_sec": 90 }
```

轮询任务追踪区域 OCR，直到出现指定文本。这是**容错的核心**：前一步做完没做完，用任务追踪来判断，而不是靠固定 sleep。

#### `move` 走位

```json
{ "type": "move", "x": 1234.5, "y": 5678.9, "tolerance": 3 }
```

单点移动，用于对话前站到 NPC 面前。复杂路径请拆成地图追踪脚本，用 `type: "path_script"`（P2）引用。

#### `branch` 分支（P2，暂不实现）

按任务追踪文本或对话选项跳转。首版脚本要求**线性**，遇到分支就拆成两份脚本，由用户选。

## 5. 执行器设计

```
StoryScriptTask : ISoloTask
  ├─ 读取脚本 + 校验
  ├─ 检查冒险等级 / 地区
  ├─ foreach step:
  │    ├─ teleport → QuickTeleport / PathExecutor 单点
  │    ├─ talk     → AutoSkipTrigger（自定义配置）
  │    ├─ fight    → AutoFightTask
  │    ├─ interact → KeyBindings 模拟按键
  │    ├─ wait     → BvStatus / 任务追踪 OCR
  │    └─ move     → PathExecutor 单点
  └─ 失败：记录 step index、截图、任务追踪文本，停止
```

复用点：

| 能力 | 现有实现 |
| --- | --- |
| 剧情点击/选项 | `AutoSkipTrigger` + `AutoSkipConfig.CustomPriorityOptions` |
| 传送 | `QuickTeleport` / `PathExecutor` |
| 战斗 | `AutoFightTask` |
| 任务追踪 OCR | `BvStatus` / `GameTask.LogParse` 已有识别 |
| 按键 | `KeyBindingsSettingsPageViewModel` 的映射 |

风险最高的是**任务追踪 OCR**：不同分辨率、不同任务面板布局都会影响。建议首版只做“出现/不出现”二值判断，不做完整文本解析。

## 6. 录制器（比执行器更急）

手写 `steps` 不现实。录制器的最小闭环：

1. 用户点“开始录制”，执行器监听：
   - 传送完成（QuickTeleport 事件）
   - 对话开始/结束（`DisabledUiButton` 出现/消失）
   - 对话选项文本（OCR 选项区）
   - 战斗开始/结束（AutoFight 事件）
   - F 键按下
2. 每段结束生成一个 step，`comment` 自动填“对话：<首个选项>”
3. 停止录制 → 弹出脚本编辑页，用户补 `name`、删掉误录步骤

复用 `Macro` / `KeyMacro` 的录制框架，但事件源换成任务事件，不是键鼠。

## 7. 分期

| 阶段 | 内容 | 产出 |
| --- | --- | --- |
| P0（本次） | 格式、schema、校验器、示例 | 可评审的脚本格式 |
| P1 | 录制器（只录 talk/teleport/fight/interact） | 能产出草稿脚本 |
| P2 | 线性执行器 + 失败截图 | 能跑通一条纯对话任务 |
| P3 | 任务追踪 OCR 容错 + `wait` | 能跑带跑图/战斗的任务 |
| P4 | 分支、多语言、脚本分享 | 社区脚本库 |

**不建议一上来做全自动主线**：主线含大量解谜、限时、镜头操作，失败率高且难恢复。先做传说任务、邀约事件这类“对话 + 小战斗”的线性任务。

## 8. 与现有功能的关系

- 不改 `AutoSkipTrigger` 的默认行为；剧情脚本只是多一个“带自定义配置的调用方”。
- 不改地图追踪格式；剧情脚本可以引用地图追踪脚本，但不反向依赖。
- 任务索引可以接米游社 `channel_id=43`（1130 条），只用来做“任务名 → 地区/类型”的检索，不用来生成步骤。
- 周本/秘境数据库与剧情脚本无直接关系，但共用 `Docs/data` 的生成思路：脚本生成、随仓库走、可校验。

## 9. 校验

```bash
python3 tools/story-script/validate.py User/StoryScript/璃月/xxx.json
```

校验器只做静态检查（字段、类型、坐标范围、步骤组合），不联网、不启动游戏。CI 里可以对 `examples/` 跑一遍。
