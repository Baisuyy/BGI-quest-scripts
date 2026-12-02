#!/usr/bin/env python3
"""生成「体力计划」的可刷内容清单。

数据来源都是仓库里已有的资产，不额外抓网：

  1. GameTask/GenshinDatabase/Assets/domains.json
     秘境的权威来源（观测枢 + BWiki 生成），已经带 type 和 resin：
       artifact / talent / weapon → 20 体
       weekly                     → 60 体（每周前 3 次 30）
       material                   → 地脉花，20 体
       quest                      → 一次性秘境，不能刷，排除
  2. GameTask/AutoBoss/Assets/Pathing/*.json
     能自动讨伐的首领名单，文件名就是首领名，统一 40 体。
     用这份而不是全网 BOSS 表，是因为体力计划只该列出「点下去真能自动打完」的内容。

输出：
  BetterGenshinImpact/GameTask/GenshinDatabase/Assets/resin_targets.json

用法：
  python3 tools/resin-plan/build_targets.py
"""

from __future__ import annotations

import json
import re
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
DOMAINS = ROOT / "BetterGenshinImpact" / "GameTask" / "GenshinDatabase" / "Assets" / "domains.json"
BOSS_DIR = ROOT / "BetterGenshinImpact" / "GameTask" / "AutoBoss" / "Assets" / "Pathing"
OUT = ROOT / "BetterGenshinImpact" / "GameTask" / "GenshinDatabase" / "Assets" / "resin_targets.json"

# domains.json 的 type → 体力计划里的分类
CATEGORY = {
    "artifact": "artifact",
    "talent": "talent",
    "weapon": "weapon",
    "weekly": "weekly",
    "material": "leyline",
}

CATEGORY_TEXT = {
    "artifact": "圣遗物秘境",
    "talent": "天赋秘境",
    "weapon": "武器秘境",
    "weekly": "周本",
    "boss": "首领",
    "leyline": "地脉花",
}

# 排序：常用的排前面，周本和首领放后面
ORDER = {"artifact": 0, "talent": 1, "weapon": 2, "leyline": 3, "weekly": 4, "boss": 5}

# 首领路径文件名的后缀噪音：「急冻树前往.json」「科培琉司的劫罚战斗后快速」
BOSS_NOISE = re.compile(r"(前往|战斗后快速|强制传送|键鼠)$")


def load_domains() -> list[dict]:
    data = json.loads(DOMAINS.read_text(encoding="utf-8"))
    return data["domains"] if isinstance(data, dict) else data


def build_domain_targets(domains: list[dict]) -> list[dict]:
    items = []
    for d in domains:
        category = CATEGORY.get(d.get("type", ""))
        if category is None:
            continue  # quest 等一次性内容不进计划

        resin = d.get("resin")
        if not resin:
            resin = 60 if category == "weekly" else 20

        items.append({
            "id": f"{category}:{d.get('normalizedName') or d['name']}",
            "name": d["name"],
            "category": category,
            "categoryText": CATEGORY_TEXT[category],
            "resin": resin,
            "country": d.get("country") or "",
            "boss": d.get("boss") or "",
            "note": "每周前 3 次 30 体" if category == "weekly" else "",
            "source": "domains.json",
        })
    return items


def build_boss_targets() -> list[dict]:
    names: dict[str, str] = {}
    for path in sorted(BOSS_DIR.glob("*.json")):
        name = path.stem
        # 后缀会叠加：「科培琉司的劫罚战斗后快速前往.json」，剥一层还剩一层
        previous = None
        while previous != name:
            previous = name
            name = BOSS_NOISE.sub("", name).strip()
        if not name or name in names:
            continue
        names[name] = path.name

    return [{
        "id": f"boss:{name}",
        "name": name,
        "category": "boss",
        "categoryText": CATEGORY_TEXT["boss"],
        "resin": 40,
        "country": "",
        "boss": name,
        "note": "",
        "source": "AutoBoss/Assets/Pathing",
    } for name in sorted(names)]


def main() -> int:
    domains = load_domains()
    targets = build_domain_targets(domains) + build_boss_targets()

    # 同名同分类去重（观测枢偶尔会有重复条目）
    seen = set()
    unique = []
    for item in targets:
        key = (item["category"], item["name"])
        if key in seen:
            continue
        seen.add(key)
        unique.append(item)

    unique.sort(key=lambda x: (ORDER.get(x["category"], 9), x.get("country") or "zz", x["name"]))

    counts: dict[str, int] = {}
    for item in unique:
        counts[item["category"]] = counts.get(item["category"], 0) + 1

    payload = {
        "schemaVersion": 1,
        "generatedAt": time.strftime("%Y-%m-%dT%H:%M:%S+08:00"),
        "source": "domains.json + AutoBoss/Assets/Pathing",
        "counts": counts,
        "targets": unique,
    }

    OUT.write_text(json.dumps(payload, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"写入 {OUT.relative_to(ROOT)}：{len(unique)} 项 {counts}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
