#!/usr/bin/env python3
"""构建原神秘境 / 周本数据库。

数据来源：
  1. 米游社观测枢（官方）：秘境频道列表提供名称、类型、树脂、联机、推荐元素。
  2. BWiki（社区）：秘境页面的 {{秘境副本}} 模板提供每个难度的地脉异常、怪物波次、掉落。
  3. 观测枢详情接口：BWiki 缺页时兜底（旧 content_id 可用）。

输出：
  BetterGenshinImpact/GameTask/GenshinDatabase/Assets/domains.json
  BetterGenshinImpact/GameTask/GenshinDatabase/Assets/weekly_bosses.json
  tools/genshin-db/cache/*.json（原始数据，便于离线重建）

用法：
  python3 tools/genshin-db/build_database.py            # 用缓存 + 补抓缺失
  python3 tools/genshin-db/build_database.py --refresh  # 全部重抓
"""

from __future__ import annotations

import argparse
import json
import re
import sys
import time
import urllib.parse
import urllib.request
from datetime import datetime, timezone
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT_DIR = ROOT / "BetterGenshinImpact" / "GameTask" / "GenshinDatabase" / "Assets"
CACHE = Path(__file__).resolve().parent / "cache"
CACHE_BWIKI = CACHE / "bwiki"

OBC = "https://api-takumi-static.mihoyo.com/common/blackboard/ys_obc/v1"
BWIKI = "https://wiki.biligame.com/ys/api.php"
UA = {"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) BetterGI-db-builder"}

# 观测枢名称 -> BWiki 页面名的差异（BWiki 未收录的页面留空即可，会自动用观测枢兜底）
BWIKI_ALIASES = {
    "北风之狼的庙宇": "北风的王狼",
}

# BWiki 的周本页面存在 BOSS 名错位（鸣神岛·天守/净琉璃工坊/梦想乐土之殁互相串位），这里以游戏内为准校正
BOSS_OVERRIDES = {
    "鸣神岛·天守": "祸津御建鸣神命",
    "净琉璃工坊": "「女士」",
    "梦想乐土之殁": "「正机之神」",
    "北风之狼的庙宇": "北风的王狼·安德留斯",
}
WEEKLY_EXTRA = {"北风之狼的庙宇"}

# 同上：BWiki 个别页面的所属地区标错
COUNTRY_OVERRIDES = {
    "净琉璃工坊": "稻妻",
    "北风之狼的庙宇": "蒙德",
}

# 观测枢把北风狼归为无消耗一次性秘境，实际为 60 树脂周本
RESIN_OVERRIDES = {
    "北风之狼的庙宇": 60,
}

# 元素 -> 可参与的反应
REACTIONS = {
    ("冰", "雷"): "超导",
    ("冰", "火"): "融化",
    ("冰", "水"): "冻结",
    ("火", "水"): "蒸发",
    ("火", "雷"): "超载",
    ("水", "雷"): "感电",
    ("水", "草"): "绽放",
    ("雷", "草"): "激化",
    ("火", "草"): "燃烧",
}

TAG_TYPE = {
    "一次性秘境": "quest",
    "圣遗物": "artifact",
    "天赋培养素材": "talent",
    "武器突破素材": "weapon",
    "角色培养素材": "weekly",
    "摩拉": "material",
    "角色经验素材": "material",
}

TYPE_OVERRIDES = {
    "北风之狼的庙宇": "weekly",
}

DOMAIN_TYPE = {
    "BOSS秘境": ("weekly", "周本"),
    "圣遗物秘境": ("artifact", "圣遗物秘境"),
    "天赋技能材料秘境": ("talent", "天赋培养素材秘境"),
    "武器突破材料秘境": ("weapon", "武器突破素材秘境"),
    "角色培养素材秘境": ("character", "角色培养素材秘境"),
    "一次性秘境": ("quest", "一次性秘境"),
}


def http_get(url: str, retries: int = 3) -> bytes:
    last: Exception | None = None
    for i in range(retries):
        try:
            req = urllib.request.Request(url, headers=UA)
            with urllib.request.urlopen(req, timeout=30) as r:
                return r.read()
        except Exception as e:  # noqa: BLE001
            last = e
            time.sleep(1.5 * (i + 1))
    raise RuntimeError(f"GET failed: {url} ({last})")


def http_json(url: str) -> dict:
    return json.loads(http_get(url).decode("utf-8"))


# ---------------------------------------------------------------- 观测枢


def fetch_obc_list(refresh: bool) -> list[dict]:
    cache_file = CACHE / "obc_domains.json"
    if cache_file.exists() and not refresh:
        return json.loads(cache_file.read_text(encoding="utf-8"))

    data = http_json(f"{OBC}/home/content/list?app_sn=ys_obc&channel_id=54")
    items = data["data"]["list"][0]["list"]
    rows = []
    for it in items:
        tags = []
        try:
            tags = json.loads(json.loads(it["ext"])["c_54"]["filter"]["text"])
        except Exception:  # noqa: BLE001
            pass
        rows.append(
            {
                "id": it["content_id"],
                "name": it["title"],
                "tags": tags,
                "summary": it.get("summary") or "",
            }
        )
    CACHE.mkdir(parents=True, exist_ok=True)
    cache_file.write_text(json.dumps(rows, ensure_ascii=False, indent=1), encoding="utf-8")
    return rows


def tag_value(tags: list[str], prefix: str) -> str | None:
    for t in tags:
        if t.startswith(prefix):
            return t[len(prefix):]
    return None


def tag_values(tags: list[str], prefix: str) -> list[str]:
    return [t[len(prefix):] for t in tags if t.startswith(prefix)]


def fetch_obc_detail(content_id: int) -> dict | None:
    """观测枢详情：返回 mission 属性 + 怪物波次。仅旧 content_id 可用。"""
    cache_file = CACHE / f"obc_detail_{content_id}.json"
    if cache_file.exists():
        return json.loads(cache_file.read_text(encoding="utf-8"))
    try:
        d = http_json(f"{OBC}/content/info?app_sn=ys_obc&content_id={content_id}")
    except Exception:  # noqa: BLE001
        return None
    content = (d.get("data") or {}).get("content")
    if not content:
        return None
    parts = content.get("contents") or []
    if not parts:
        return None
    html = parts[0].get("text") or ""
    result = {"attrs": {}, "levels": []}
    for block in re.findall(r'data-data="([^"]+)"', html):
        try:
            templates = json.loads(urllib.parse.unquote(block))
        except Exception:  # noqa: BLE001
            continue
        for tpl in templates:
            data = tpl.get("data") or {}
            if tpl.get("tmplKey") == "mission" and isinstance(data.get("attr"), list):
                for a in data["attr"]:
                    result["attrs"][a.get("name")] = a.get("content")
            if data.get("title") == "怪物详情":
                for lv in data.get("data") or []:
                    waves = []
                    for wave in lv.get("data") or []:
                        monsters = [
                            {"name": m.get("name"), "count": _to_int(_strip_tags(m.get("extend_1_", "")))}
                            for m in wave.get("data") or []
                        ]
                        waves.append(monsters)
                    result["levels"].append({"name": lv.get("name_"), "waves": waves})
    cache_file.write_text(json.dumps(result, ensure_ascii=False, indent=1), encoding="utf-8")
    return result


# ---------------------------------------------------------------- BWiki


def _strip_tags(s: str) -> str:
    return re.sub(r"<[^>]+>", "", s or "").strip()


def _to_int(s: str, default: int = 1) -> int:
    m = re.search(r"\d+", s or "")
    return int(m.group()) if m else default


def fetch_bwiki(title: str, refresh: bool) -> str | None:
    CACHE_BWIKI.mkdir(parents=True, exist_ok=True)
    safe = re.sub(r'[\\/:*?"<>|]', "_", title)
    cache_file = CACHE_BWIKI / f"{safe}.txt"
    if cache_file.exists() and not refresh:
        txt = cache_file.read_text(encoding="utf-8")
        return txt or None

    url = f"{BWIKI}?action=parse&page={urllib.parse.quote(title)}&prop=wikitext&format=json&formatversion=2"
    for attempt in range(5):
        try:
            d = json.loads(http_get(url, retries=1).decode("utf-8"))
            wikitext = (d.get("parse") or {}).get("wikitext")
            if wikitext:
                cache_file.write_text(wikitext, encoding="utf-8")
                return wikitext
            # 页面确实不存在，缓存空串避免重复请求
            cache_file.write_text("", encoding="utf-8")
            return None
        except Exception as e:  # noqa: BLE001
            msg = str(e)
            # 567/429 是 BWiki 限流，退避后重试；不要在失败时缓存空串
            wait = 3.0 * (attempt + 1)
            print(f"    ! bwiki retry {attempt + 1} {title}: {msg[:80]} wait={wait:.0f}s")
            time.sleep(wait)
    return None


def split_top(text: str, sep: str = "|") -> list[str]:
    """按顶层分隔符切分，忽略 {{...}} / [[...]] / <!-- --> 内部的分隔符。"""
    out, buf = [], []
    depth_curly = depth_square = 0
    i = 0
    while i < len(text):
        if text.startswith("<!--", i):
            end = text.find("-->", i)
            if end == -1:
                buf.append(text[i:])
                break
            buf.append(text[i:end + 3])
            i = end + 3
            continue
        ch = text[i]
        if text.startswith("{{", i):
            depth_curly += 1
            buf.append("{{")
            i += 2
            continue
        if text.startswith("}}", i):
            depth_curly = max(0, depth_curly - 1)
            buf.append("}}")
            i += 2
            continue
        if text.startswith("[[", i):
            depth_square += 1
            buf.append("[[")
            i += 2
            continue
        if text.startswith("]]", i):
            depth_square = max(0, depth_square - 1)
            buf.append("]]")
            i += 2
            continue
        if ch == sep and depth_curly == 0 and depth_square == 0:
            out.append("".join(buf))
            buf = []
        else:
            buf.append(ch)
        i += 1
    out.append("".join(buf))
    return out


def extract_template(wikitext: str, name: str) -> str | None:
    start = wikitext.find("{{" + name)
    if start == -1:
        return None
    depth, i = 0, start
    while i < len(wikitext):
        if wikitext.startswith("{{", i):
            depth += 1
            i += 2
            continue
        if wikitext.startswith("}}", i):
            depth -= 1
            i += 2
            if depth == 0:
                return wikitext[start + 2: i - 2]
            continue
        i += 1
    return None


def parse_params(body: str) -> dict[str, str]:
    params: dict[str, str] = {}
    for part in split_top(body):
        part = re.sub(r"<!--.*?-->", "", part, flags=re.S).strip()
        if not part or "=" not in part:
            continue
        k, v = part.split("=", 1)
        params[k.strip()] = v.strip()
    return params


ICON_RE = re.compile(r"\{\{图标\|(材料|圣)\|([^|}]+)(?:\|([^|}]*))?(?:\|([^|}]*))?\}\}")


def parse_icons(text: str) -> list[dict]:
    out = []
    for m in ICON_RE.finditer(text or ""):
        kind, name, a, b = m.group(1), m.group(2).strip(), m.group(3), m.group(4)
        count = _to_int(b if b else a, 0) if (a or b) else 0
        out.append({"kind": kind, "name": name, "count": count})
    return out


def parse_drops(text: str) -> list[dict]:
    """难度掉落：按 <hr> 分块，每块前面可能有 {{星期|1}}。"""
    result = []
    for block in re.split(r"<hr\s*/?>", text or ""):
        days = [int(x) for x in re.findall(r"\{\{星期\|(\d+)\}\}", block)]
        items = []
        for i in parse_icons(block):
            if i["name"] not in items:
                items.append(i["name"])
        if items:
            result.append({"weekdays": days, "items": items})
    return result


def parse_bwiki_domain(title: str, wikitext: str) -> dict | None:
    body = extract_template(wikitext, "秘境副本")
    if body is None:
        return None
    p = parse_params(body)
    type_text = p.get("秘境类型", "").strip()
    type_key, type_label = DOMAIN_TYPE.get(type_text, ("unknown", type_text or "未知"))

    levels = []
    for i in range(1, 7):
        prefix = f"难度{i}"
        if f"{prefix}名称" not in p:
            break
        waves = []
        for wave_no, key in enumerate((f"{prefix}第一轮怪物", f"{prefix}第二轮怪物", f"{prefix}第三轮怪物"), 1):
            monsters = [{"name": m["name"], "count": m["count"] or 1} for m in parse_icons(p.get(key, ""))]
            if monsters:
                waves.append({"index": wave_no, "monsters": monsters})
        levels.append(
            {
                "index": i,
                "name": _strip_tags(p.get(f"{prefix}名称", "")).strip(),
                "adventureRank": _to_int(p.get(f"{prefix}进入等级", ""), 0),
                "leyLineDisorder": _strip_tags(p.get(f"{prefix}地脉异常", "")),
                "clearCondition": _strip_tags(p.get(f"{prefix}通关条件", "")),
                "waves": waves,
                "drops": parse_drops(p.get(f"{prefix}掉落", "")),
                "regularRewards": [
                    {"name": r["name"], "count": r["count"]}
                    for r in parse_icons(p.get(f"{prefix}常规掉落", ""))
                    if r["count"] > 0
                ],
            }
        )

    weekly = type_key == "weekly" or _to_int(p.get("树脂消耗", ""), 0) == 60 and "每周" in p.get("进入条件", "")
    boss = None
    clear = _strip_tags(p.get("通关条件", ""))
    m = re.search(r"\[\[([^\]|]+)", p.get("通关条件", ""))
    if m:
        boss = m.group(1)
    elif "击败" in clear:
        boss = clear.split("击败", 1)[1].strip()

    monsters: list[str] = []
    for lv in levels:
        for w in lv["waves"]:
            for mon in w["monsters"]:
                if mon["name"] not in monsters:
                    monsters.append(mon["name"])

    drops: list[str] = []
    for lv in levels:
        for d in lv["drops"]:
            for item in d["items"]:
                if item not in drops:
                    drops.append(item)

    return {
        "name": p.get("秘境名称", title).strip() or title,
        "type": type_key,
        "typeText": type_label,
        "country": p.get("所属地区", "").strip(),
        "resin": _to_int(p.get("树脂消耗", ""), 0),
        "entry": _strip_tags(p.get("进入条件", "")),
        "description": _strip_tags(p.get("秘境介绍", "")),
        "weekly": weekly,
        "boss": boss,
        "levels": levels,
        "monsters": monsters,
        "drops": drops,
    }


# ---------------------------------------------------------------- 合并


def normalize_name(name: str) -> str:
    s = name.replace("进入", "").replace("「", "").replace("」", "")
    s = s.replace("·", "").replace(" ", "").replace("：", "")
    return s.strip()


def recommend_reactions(elements: list[str]) -> list[str]:
    found = []
    for (a, b), reaction in REACTIONS.items():
        if a in elements and b in elements and reaction not in found:
            found.append(reaction)
    return found


ELEMENT_WORDS = ["火", "水", "雷", "冰", "岩", "风", "草"]


def infer_elements(disorder: str) -> list[str]:
    """地脉异常里提到的元素与反应，反推推荐元素（BWiki 没有推荐元素字段）。"""
    found: list[str] = []
    for e in ELEMENT_WORDS:
        if f"{e}元素" in disorder and e not in found:
            found.append(e)
    for reaction, (a, b) in {v: k for k, v in REACTIONS.items()}.items():
        if reaction in disorder:
            for e in (a, b):
                if e not in found:
                    found.append(e)
    return found


def reaction_hints(elements: list[str]) -> list[str]:
    """只有单一推荐元素时，给出可搭配的队友元素。"""
    if len(elements) != 1:
        return []
    e = elements[0]
    hints = []
    for (a, b), reaction in REACTIONS.items():
        if e in (a, b):
            partner = b if a == e else a
            hints.append(f"{reaction}（需{partner}）")
    return hints


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--refresh", action="store_true", help="忽略缓存重新抓取")
    ap.add_argument("--delay", type=float, default=0.6, help="BWiki 请求间隔秒")
    args = ap.parse_args()

    obc = fetch_obc_list(args.refresh)
    print(f"观测枢秘境条目：{len(obc)}")

    by_norm = {normalize_name(x["name"]): x for x in obc}
    records, missing = [], []

    for item in obc:
        name = item["name"]
        wiki_title = BWIKI_ALIASES.get(name, name)
        wikitext = fetch_bwiki(wiki_title, args.refresh)
        time.sleep(args.delay)

        parsed = parse_bwiki_domain(wiki_title, wikitext) if wikitext else None
        detail = None
        if parsed is None:
            detail = fetch_obc_detail(item["id"])

        tags = item["tags"]
        elements = tag_values(tags, "推荐元素/")
        elements = [e.replace("元素", "") for e in elements]

        disorder = ""
        if (parsed or {}).get("levels"):
            disorder = parsed["levels"][0].get("leyLineDisorder", "")
        if not elements and disorder:
            elements = infer_elements(disorder)

        record = {
            "name": name,
            "boss": BOSS_OVERRIDES.get(name) or (parsed or {}).get("boss"),
            "bossSource": "override" if name in BOSS_OVERRIDES else ("bwiki" if (parsed or {}).get("boss") else None),
            "normalizedName": normalize_name(name),
            "type": TYPE_OVERRIDES.get(name) or (parsed or {}).get("type") or TAG_TYPE.get(tag_value(tags, "秘境类型/") or "", "unknown"),
            "typeText": (parsed or {}).get("typeText") or tag_value(tags, "秘境类型/") or "未知",
            "country": COUNTRY_OVERRIDES.get(name) or (parsed or {}).get("country", ""),
            "resin": RESIN_OVERRIDES.get(name) or (parsed or {}).get("resin") or _to_int(tag_value(tags, "秘境消耗/") or "", 0),
            "coop": tag_value(tags, "是否可联机/") == "是",
            "questOnly": tag_value(tags, "是否为任务本/") == "是",
            "entry": (parsed or {}).get("entry", ""),
            "description": (parsed or {}).get("description") or item.get("summary", ""),
            "recommendedElements": elements,
            "recommendedReactions": recommend_reactions(elements),
            "reactionHints": reaction_hints(elements),
            "leyLineDisorder": disorder,
            "levels": (parsed or {}).get("levels", []),
            "monsters": (parsed or {}).get("monsters", []),
            "drops": (parsed or {}).get("drops", []),
            "sources": {
                "obcContentId": item["id"],
                "bwiki": wiki_title if parsed else None,
                "bwikiMissing": parsed is None,
            },
        }

        # BWiki 缺页：用观测枢详情补怪物与地脉异常
        if parsed is None and detail:
            record["levels"] = [
                {
                    "index": i + 1,
                    "name": lv.get("name") or "",
                    "adventureRank": 0,
                    "leyLineDisorder": "",
                    "clearCondition": "",
                    "waves": [
                        {"index": w + 1, "monsters": mons}
                        for w, mons in enumerate(lv.get("waves") or [])
                    ],
                    "drops": [],
                    "regularRewards": [],
                }
                for i, lv in enumerate(detail.get("levels") or [])
            ]
            record["monsters"] = [
                m["name"]
                for lv in record["levels"]
                for w in lv["waves"]
                for m in w["monsters"]
                if m.get("name")
            ]
            if detail.get("attrs", {}).get("秘境入口简述"):
                record["description"] = detail["attrs"]["秘境入口简述"]

        record["weekly"] = (
            record["type"] == "weekly"
            or name in WEEKLY_EXTRA
            or (record["resin"] == 60 and "每周" in record["entry"])
        )
        if record["weekly"] and not record["entry"]:
            record["entry"] = "每周仅限一次"

        if parsed is None:
            missing.append(name)
        records.append(record)
        print(f"  {'OK ' if parsed else 'FALLBACK'} {name}  levels={len(record['levels'])} monsters={len(record['monsters'])}")

    # 周本：BWiki 类型 BOSS秘境 / 60 树脂且每周 / 已知名单
    weekly = [
        {
            "name": r["name"],
            "boss": r["boss"],
            "bossSource": r["bossSource"],
            "country": r["country"],
            "resin": r["resin"],
            "entry": r["entry"],
            "description": r["description"],
            "recommendedElements": r["recommendedElements"],
            "recommendedReactions": r["recommendedReactions"],
            "reactionHints": r["reactionHints"],
            "levels": r["levels"],
            "monsters": r["monsters"],
            "drops": r["drops"],
            "sources": r["sources"],
        }
        for r in records
        if r["type"] == "weekly"
        or r["name"] in WEEKLY_EXTRA
        or (r["resin"] == 60 and ("每周" in r["entry"] or "周本" in r["typeText"]))
    ]

    def sort_key(r: dict) -> tuple[int, str]:
        order = {"weekly": 0, "artifact": 1, "talent": 2, "weapon": 3, "character": 4, "quest": 5}
        return (order.get(r["type"], 9), r["name"])

    records.sort(key=sort_key)
    weekly.sort(key=lambda r: r["name"])

    generated = datetime.now(timezone.utc).astimezone().isoformat(timespec="seconds")
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    (OUT_DIR / "domains.json").write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "generatedAt": generated,
                "source": {
                    "list": "米游社观测枢 秘境频道 (channel_id=54)",
                    "detail": "BWiki {{秘境副本}} + 米游社观测枢详情",
                },
                "domains": records,
            },
            ensure_ascii=False,
            indent=1,
        ),
        encoding="utf-8",
    )
    (OUT_DIR / "weekly_bosses.json").write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "generatedAt": generated,
                "bosses": weekly,
            },
            ensure_ascii=False,
            indent=2,
        ),
        encoding="utf-8",
    )

    print(f"\n写入 {len(records)} 个秘境，其中周本 {len(weekly)} 个")
    print(f"BWiki 缺页（已用观测枢兜底）：{len(missing)} -> {', '.join(missing) if missing else '无'}")
    print(f"输出：{OUT_DIR}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
