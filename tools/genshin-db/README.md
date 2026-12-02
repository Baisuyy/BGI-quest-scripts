# 秘境 / 周本数据库构建工具

给 `BetterGenshinImpact/GameTask/GenshinDatabase` 生成静态数据：

- `Assets/domains.json`：76 个秘境，含类型、地区、树脂、推荐元素、推荐反应、每个难度的地脉异常、怪物波次、掉落。
- `Assets/weekly_bosses.json`：14 个周本，含 BOSS 名、入口条件、怪物、掉落。

## 数据来源

| 来源 | 提供 | 说明 |
| --- | --- | --- |
| 米游社观测枢（官方）`channel_id=54` | 秘境清单、类型、树脂、联机、任务本、推荐元素 | 列表接口稳定，无需登录 |
| 米游社观测枢详情接口 | 旧 ID 秘境的简介、怪物波次 | 2025 年后的新秘境详情接口返回 `-2010`，需改用 BWiki |
| BWiki `{{秘境副本}}` 模板 | 每个难度的地脉异常、通关条件、怪物、掉落 | 更新最快，新本齐全；个别页面有错标 |

## 用法

```bash
python3 tools/genshin-db/build_database.py            # 增量：缓存命中则跳过
python3 tools/genshin-db/build_database.py --refresh  # 全量重抓
```

缓存位于 `tools/genshin-db/cache/`，可整个删掉重来。BWiki 有 567 限流，脚本默认 0.6s 间隔并退避重试，全量约 2 分钟。

## 已知问题与校正

脚本里有四张人工校正表，改数据前先看这里：

| 表 | 用途 | 例子 |
| --- | --- | --- |
| `BOSS_OVERRIDES` | BWiki 三个周本 BOSS 串位 | 鸣神岛·天守 → 祸津御建鸣神命 |
| `COUNTRY_OVERRIDES` | BWiki 地区错标 | 净琉璃工坊 → 稻妻 |
| `RESIN_OVERRIDES` | 观测枢把北风狼标成无消耗 | 北风之狼的庙宇 → 60 |
| `TYPE_OVERRIDES` | 观测枢把北风狼标成一次性秘境 | 北风之狼的庙宇 → weekly |

**BWiki 缺页 24 个**（多为一次性秘境、地脉花），这些条目只有观测枢的名单和简介，`levels` 可能为空。需要补的时候，优先在 BWiki 建页或改用渲染兜底，不要手填猜测数据。

## 覆盖情况（2026-11-27）

| 指标 | 数量 |
| --- | --- |
| 秘境总数 | 76 |
| 有推荐元素 | 60 |
| 有推荐反应（≥2 元素） | 34 |
| 有怪物波次 | 44 |
| 有难度档 | 73 |
| 难度档合计 | 346 |
| 周本 | 14（BOSS 名全部有值） |

推荐元素来自观测枢；BWiki 没有这个字段。个别新秘境观测枢也没标，脚本会用首层地脉异常里的元素/反应名反推（如“超导”→“冰、雷”），这类条目在 UI 上应标注“推断值”。

## 重新生成后的检查

```bash
cd BetterGenshinImpact/GameTask/GenshinDatabase/Assets
python3 -c "import json;d=json.load(open('domains.json'))['domains'];print(len(d), sum(1 for x in d if x['levels']))"
```

C# 侧读取失败不会崩，`GenshinDatabase.LoadError` 会带出原因；发布前确认它返回 null。
