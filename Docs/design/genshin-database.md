# 原神数据库：秘境与周本

## 1. 目标

给特别版补一层**只读的静态资料库**，解决三件事：

1. 自动秘境里选了本，界面却说不出“这本怕什么元素、有什么怪”。
2. 周本没有统一入口，掉落和 BOSS 对应关系散落在各个页面。
3. 后续做“按秘境推荐队伍”时，需要一个稳定的秘境主键，而不是拿界面上的中文名硬匹配。

数据库**不参与战斗决策**。战斗策略仍然由战斗策略文件决定，这里只提供展示和选队建议。

## 2. 数据流

```
米游社观测枢 channel 54 ─┐
                        ├─ tools/genshin-db/build_database.py ─→ domains.json
BWiki {{秘境副本}} ─────┘                                      └─→ weekly_bosses.json
                                                                     │
                                                     GenshinDatabase（懒加载，只读）
                                                                     │
                                          自动秘境卡片 / 周本页 / 未来的队伍映射表
```

生成与校正细节见 `tools/genshin-db/README.md`。

## 3. 数据结构

`domains.json` 的单个条目（节选，完整字段见 `Model/DomainInfo.cs`）：

```json
{
  "name": "荒坠的圣迹",
  "normalizedName": "荒坠的圣迹",
  "type": "talent",
  "typeText": "天赋培养素材",
  "country": "至冬",
  "resin": 20,
  "coop": true,
  "questOnly": false,
  "weekly": false,
  "recommendedElements": ["雷", "冰"],
  "recommendedReactions": ["超导"],
  "reactionHints": [],
  "leyLineDisorder": "角色触发超导、星超导反应后……造成雷元素伤害。",
  "levels": [
    {
      "index": 1,
      "name": "精通秘境：默想 I / 隐修 I / 共观 I",
      "adventureRank": 30,
      "waves": [
        { "index": 1, "monsters": [{ "name": "兽怪捷掠者", "count": 1 }, { "name": "兽怪瞄击者", "count": 2 }] }
      ],
      "drops": [{ "weekdays": [1, 4], "items": ["「慈爱」的教导"] }]
    }
  ],
  "monsters": ["兽怪捷掠者", "兽怪瞄击者", "兽怪投掷者", "舞空羽骑士", "持戟羽骑士"],
  "drops": ["「慈爱」的教导", "「坚忍」的教导", "「荣光」的教导"],
  "sources": { "obcContentId": 509456, "bwiki": "荒坠的圣迹", "bwikiMissing": false }
}
```

`weekly_bosses.json` 的条目字段基本一致，额外有 `boss`（BOSS 名）与 `bossSource`（`override` 表示人工校正过 BWiki 的错标）。

### 关键约定

| 字段 | 约定 |
| --- | --- |
| `type` | `weekly` / `artifact` / `talent` / `weapon` / `character` / `quest` / `material` / `unknown` |
| `resin` | 领取奖励消耗；一次性秘境为 0 |
| `recommendedElements` | 官方标注，空数组表示没有可靠数据，**不要用怪物元素硬填** |
| `recommendedReactions` | 只有 2 个及以上推荐元素时才非空，由元素两两组合得出 |
| `reactionHints` | 只有 1 个推荐元素时给出“可搭配”提示，如 `超导（需雷）` |
| `levels[].drops[].weekdays` | 1=周一 … 7=周日；空数组表示每天 |
| `levels[].waves` | 按波次顺序，`count` 是该波数量 |

## 4. C# 接口

```csharp
using BetterGenshinImpact.GameTask.GenshinDatabase;

// 按名称查（自动去掉“进入”“「」”等前缀）
if (GenshinDatabase.TryGetDomain(config.DomainName, out var domain))
{
    var line = GenshinDatabase.DescribeRecommendation(domain);
    // 推荐元素：雷 + 冰 → 超导
}

GenshinDatabase.GetDomainsByType("artifact");   // 22 个圣遗物本
GenshinDatabase.GetDomainsByElement("冰");      // 所有标了冰的秘境
GenshinDatabase.FindWeeklyBoss("异界余影");     // → 吞星之鲸 / 枫丹 / 60 树脂
GenshinDatabase.WeeklyBosses;                   // 14 个周本
GenshinDatabase.LoadError;                      // null 表示加载成功
```

加载是懒加载 + 只读缓存，第一次访问读两个 JSON，失败只记录 `LoadError`，不抛异常。

## 5. 接入点建议

### 5.1 自动秘境卡片（优先）

`AutoDomainSettingsView` 的“秘境”下拉框选中后，在下方加一行只读提示：

```
推荐元素：雷 + 冰 → 超导
地脉异常：角色触发超导、星超导反应后……
```

数据源直接用 `GenshinDatabase.TryGetDomain(SelectedDomainName, ...)`。这一步不改任何执行逻辑，风险最低。

### 5.2 周本入口

一条龙里周本目前和普通秘境混在一起。可以按 `Weekly` 字段分组，或单独做一个“周本”页签，列出 `WeeklyBosses`，显示 BOSS、地区、掉落。执行仍然复用 `AutoDomainTask`，只换选本方式。

### 5.3 秘境 → 队伍映射（下一步）

上一个问题里提到“秘境映射队伍”现在只有“按星期”一张表。有了 `normalizedName` 主键后，可以加一张 `秘境名 → 队伍名` 的表：

- 优先级：任务里手填的队伍 > 秘境映射表 > 全局队伍
- 存储放 `AutoDomainConfig` 旁边，避免污染现有 `PartyName`
- 界面只在自动秘境设置里加一个可折叠的“按秘境指定队伍”列表

这一步要等数据库稳定后再做，否则会同时改数据层和执行层，出问题不好定位。

## 6. 维护边界

- 数据更新只跑脚本，不手改 JSON。手改会在下次 `--refresh` 时被覆盖。
- BWiki 的错标写进脚本的 `*_OVERRIDES` 表，并在提交信息里写清原因。
- 新增字段时同步改 `Model/DomainInfo.cs`、脚本输出、本文件三处。
- 数据里没有的秘境（如后续 7.3 新本）在脚本重跑前会缺条目，界面要能接受 `TryGetDomain` 返回 false，不要抛异常。
