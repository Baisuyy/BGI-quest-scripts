#!/usr/bin/env python3
"""从 BWiki 抓「游戏一览」数据：当前卡池、当期活动、版本日历、常驻挑战时间、前瞻兑换码。

⚠️ 已停用：2026-11-30 起首页一览的数据源换成了狛荷屋（Komaniya），运行时由
   BetterGenshinImpact/Core/GameOverview/KomaniyaOverviewClient.cs + KomaniyaOverviewMapper.cs
   生成，内置种子 game-overview.json 也由同一套映射产出。
   这个脚本只在需要对照 BWiki 旧数据时手动跑，不要接回流程，否则会把种子覆盖回 BWiki 版本。

六个来源，全部是 MediaWiki 的公开接口（无需登录）：

  1. api.php?action=parse&page=首页&prop=text
     首页卡池区/活动区每个条目末尾都有一个 <span class="eventTimer" data-start data-end data-info>，
     这是 BWiki 自己的倒计时脚本用的，时间就是国服时间（UTC+8）。标题和 UP 角色从同一块的
     文本和 <img alt> 里取。

  2. api.php?action=ask&query=[[分类:祈愿]]|...
     每个池子是一个 SMW 子对象，UP 名单、起止时间、期数都是字段。比首页的 img alt 可靠，
     而且能拿到上一期（首页只渲染当期）。

  3. api.php?action=parse&page=版本历史&prop=wikitext
     每个版本是一次 {{版本历史|版本数=7.2|更新时间=2026/11/04|版本标题=...}} 调用，
     版本开始时间以它为准；后续版本用「6 周、周三」的规律推。

  4. api.php?action=parse&page=渊月螺旋&prop=wikitext
     「当前版本祝福一览」的表头写着 凌振之月（2026/11/16-2026/12/16），是唯一准确的换期时间。

  5. api.php?action=parse&page=幻想真境剧诗/当期&prop=wikitext
     「本期为第二十九期」+ {{计时|2026|11|01|04}}。

  6. api.php?action=parse&page=幽境危战/7.X&prop=wikitext
     挑战时间 + 紊乱爆发期（额外奖励截止）。

  7. api.php?action=parse&page=原神{版本}版本前瞻直播总结&prop=wikitext
     兑换码 + 有效期，一般只有三天。

四条拿不到时的兜底规则（不依赖页面是否更新）：
  - 深境螺旋：每月 16 日 04:00 重置（4.7 起由半月改为每月一次）
  - 幻想真境剧诗：每月 1 日 04:00
  - 幽境危战：版本开始 + 7 天
  - 兑换码：不显示

用法：
    python3 tools/game-overview/build_overview.py            # 写 Assets/game-overview.json
    python3 tools/game-overview/build_overview.py --stdout    # 打到标准输出，不写文件
"""

from __future__ import annotations

import argparse
import datetime as dt
import json
import re
import sys
import urllib.parse
import urllib.request
from pathlib import Path

API = "https://wiki.biligame.com/ys/api.php"
UA = {"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) BetterGI-Special"}
TZ = dt.timezone(dt.timedelta(hours=8))

ROOT = Path(__file__).resolve().parents[2]
TARGET = ROOT / "BetterGenshinImpact" / "GameTask" / "GenshinDatabase" / "Assets" / "game-overview.json"

# 版本周期：每个小版本 6 周，固定周三更新
VERSION_CYCLE_DAYS = 42


# ---------------------------------------------------------------- 抓取

def http_get(url: str) -> bytes:
    req = urllib.request.Request(url, headers=UA)
    with urllib.request.urlopen(req, timeout=40) as resp:
        return resp.read()


def api_ask(query: str) -> dict:
    """跑一次 SMW 的 action=ask，拿结构化结果（卡池就是从这里来的）。"""
    url = f"{API}?action=ask&query={urllib.parse.quote(query)}&format=json"
    return json.loads(http_get(url).decode("utf-8"))


def api_parse(page: str, prop: str) -> str:
    url = f"{API}?action=parse&page={urllib.parse.quote(page)}&prop={prop}&format=json&formatversion=2"
    data = json.loads(http_get(url).decode("utf-8"))
    parsed = data.get("parse") or {}
    return parsed.get("text") or parsed.get("wikitext") or ""


# ---------------------------------------------------------------- 解析工具

def decode_timer(raw: str) -> str:
    """BWiki 的 eventTimer 把时间写成 %2026/%11/%24 %18:%00，把所有 % 去掉就是 2026/11/24 18:00。"""
    return raw.replace("%", "").strip()


def parse_local(text: str) -> dt.datetime | None:
    """把 2026/11/24 18:00 或 2026-11-24 18:00 解析成带 +08:00 的时间。"""
    text = text.strip()
    for fmt in ("%Y/%m/%d %H:%M", "%Y-%m-%d %H:%M", "%Y/%m/%d %H:%M:%S", "%Y-%m-%d %H:%M:%S"):
        try:
            return dt.datetime.strptime(text, fmt).replace(tzinfo=TZ)
        except ValueError:
            continue
    return None


def iso(value: dt.datetime | None) -> str | None:
    return value.isoformat() if value else None


def from_iso(text: str | None) -> dt.datetime | None:
    """iso() 的逆运算：2026-11-01T04:00:00+08:00。"""
    if not text:
        return None
    try:
        return dt.datetime.fromisoformat(text)
    except ValueError:
        return None


TITLE_RE = re.compile(r"「([^」]{1,40})」(?:((?:角色|武器|集录)?活动祈愿))?")
BLOCK_ANCHOR = 'border: 1px solid #AF9D7D'
TIMER_RE = re.compile(
    r'<span class="eventTimer"\s+data-start="([^"]*)"\s+data-end="([^"]*)"\s+data-info="([^"]*)"></span>'
)
IMG_ALT_RE = re.compile(r'<img[^>]+alt="([^"]+)"[^>]+src="([^"]*patchwiki[^"]*)"')


def strip_tags(html: str) -> str:
    text = re.sub(r"<script[\s\S]*?</script>", " ", html)
    text = re.sub(r"<[^>]+>", " ", text)
    return re.sub(r"\s+", " ", text).strip()


def parse_home(html: str, now: dt.datetime) -> tuple[list[dict], list[dict]]:
    """返回 (卡池列表, 活动列表)。同一块内容在桌面版/移动版各渲染一次，按 (标题,开始,结束) 去重。"""
    matches = list(TIMER_RE.finditer(html))
    pools: list[dict] = []
    activities: list[dict] = []
    seen: set[tuple] = set()

    for index, match in enumerate(matches):
        start_raw, end_raw, info = match.groups()
        start, end = parse_local(decode_timer(start_raw)), parse_local(decode_timer(end_raw))
        if not start or not end:
            continue

        # 向前找本块起点：BWiki 每个卡池/活动都在一个带 #AF9D7D 边框的 div 里，
        # 从 timer 往前找最近的那个边框就是本块开头。用品块边界能避免把
        # 上一个卡池的头像/标题算进来（首页第一版就是因此把「伤害计算器」当成了 UP）。
        prev_end = matches[index - 1].end() if index else 0
        anchor = html.rfind(BLOCK_ANCHOR, prev_end, match.start())
        chunk_start = html.rfind("<div", prev_end, anchor) if anchor > 0 else max(prev_end, match.start() - 4000)
        chunk = html[chunk_start:match.start()]

        title_match = None
        for title_match in TITLE_RE.finditer(chunk):
            pass
        if not title_match:
            continue
        short = title_match.group(1)
        suffix = title_match.group(2) or ""
        name = f"「{short}」{suffix}"

        key = (name, start, end)
        if key in seen:
            continue
        seen.add(key)

        if info == "祈愿":
            alts = [
                a for a, _ in IMG_ALT_RE.findall(chunk[title_match.end():])
                if not re.search(r"计算器|一览|模拟器|\.png|图标|导航", a)
            ]
            # 集录池没有头像，用文字标题即可
            pool_type = "character" if "角色" in suffix else "weapon" if "武器" in suffix else "chronicled"
            pools.append({
                "name": name,
                "short": short,
                "type": pool_type,
                "start": iso(start),
                "end": iso(end),
                "up": alts,
                "fiveStar": alts[0] if alts and pool_type != "chronicled" else None,
            })
        elif info == "活动":
            if end.year >= 2100:  # 9999-01-01 表示常驻，不参与倒计时
                continue
            if (end - now).days > 90 or end <= now:
                continue
            activities.append({
                "name": name,
                "short": short,
                "start": iso(start),
                "end": iso(end),
            })

    activities.sort(key=lambda x: x["end"])
    return pools, activities


VERSION_RE = re.compile(r"\{\{版本历史\|([^{}]*)\}\}")


def parse_versions(wikitext: str) -> list[dict]:
    rows: list[dict] = []
    for body in VERSION_RE.findall(wikitext):
        fields: dict[str, str] = {}
        for part in body.split("|"):
            if "=" not in part:
                continue
            k, v = part.split("=", 1)
            fields[k.strip()] = v.strip()
        number = fields.get("版本数")
        updated = fields.get("更新时间")
        if not number or not updated:
            continue
        start = parse_local(f"{updated} 06:00")
        if not start:
            continue
        rows.append({
            "number": number,
            "title": fields.get("版本标题", ""),
            "start": start,
            "event": fields.get("活动名", ""),
        })
    rows.sort(key=lambda r: r["start"])
    return rows


def version_number_key(number: str) -> tuple:
    """把 7.2 / 月之二 之类排序用；认不出的排到最后。"""
    m = re.match(r"^(\d+)\.(\d+)$", number)
    if m:
        return (0, int(m.group(1)), int(m.group(2)))
    return (1, 0, 0)


# ---------------------------------------------------------------- 结构化卡池

# 三个池子分类（角色/武器/集录）都能用这一个总分类 [[分类:祈愿]] 覆盖；用 OR 语法
# [[分类:A||分类:B]] 反而查不出东西，别改。
POOL_QUERY = ("[[分类:祈愿]]|?祈愿名称|?UP角色|?UP武器|?开始时间|?结束时间"
              "|sort=开始时间|order=desc|limit=40")

PERIOD_RE = re.compile(r"#\D*?(\d+)-\d+期|#\D*?(\d+)期")


def _first_str(printouts: dict, field: str) -> str:
    value = printouts.get(field) or []
    return value[0] if value and isinstance(value[0], str) else ""


def _str_list(printouts: dict, field: str) -> list[str]:
    value = printouts.get(field) or []
    return [x for x in value if isinstance(x, str) and x.strip()]


def _first_ts(printouts: dict, field: str) -> dt.datetime | None:
    value = printouts.get(field) or []
    if not value or not isinstance(value[0], dict):
        return None
    ts = value[0].get("timestamp")
    return dt.datetime.fromtimestamp(int(ts), TZ) if ts else None


def parse_ask_pools(payload: dict, now: dt.datetime) -> tuple[list[dict], list[dict]]:
    """把 SMW 结果拆成「本期」「上期」两组。同一期的池子开始时间相同，按开始时间归组。"""
    results = (payload.get("query") or {}).get("results") or {}
    entries = results.items() if isinstance(results, dict) else \
        [(x.get("fulltext", ""), x) for x in results]

    pools: list[dict] = []
    for key, value in entries:
        printouts = value.get("printouts") or {}
        title = _first_str(printouts, "祈愿名称")
        ups = _str_list(printouts, "UP角色") or _str_list(printouts, "UP武器")
        start = _first_ts(printouts, "开始时间")
        end = _first_ts(printouts, "结束时间")
        if not title or not ups or not start or not end:
            continue

        kind = "weapon" if "武器祈愿" in key else ("chronicled" if "集录" in key else "character")
        suffix = {"weapon": "武器活动祈愿", "chronicled": "集录祈愿"}.get(kind, "角色活动祈愿")
        m = re.match(r"「([^」]+)」", title)
        short = m.group(1) if m else title

        five_count = 2 if kind == "weapon" else 1
        period = None
        pm = PERIOD_RE.search(key)
        if pm:
            period = f"{pm.group(1) or pm.group(2)}期"

        pools.append({
            "name": f"「{short}」{suffix}",
            "short": short,
            "type": kind,
            "start": iso(start),
            "end": iso(end),
            "up": ups,
            "upFourStar": [] if kind == "chronicled" else ups[five_count:],
            "period": period,
            "fiveStar": None if kind == "chronicled" else ups[0],
        })

    def wave(want_current: bool) -> list[dict]:
        anchor_dt = None
        for pool in pools:
            if want_current:
                st, en = from_iso(pool["start"]), from_iso(pool["end"])
                if st and en and st <= now < en and (anchor_dt is None or st > anchor_dt):
                    anchor_dt = st
            else:
                en = from_iso(pool["end"])
                if en and en <= now and (anchor_dt is None or en > anchor_dt):
                    anchor_dt = en
        if anchor_dt is None:
            return []
        key = "start" if want_current else "end"
        target = iso(anchor_dt)
        order = {"character": 0, "weapon": 1, "chronicled": 2}
        picked = [p for p in pools if p[key] == target]
        return sorted(picked, key=lambda p: (order.get(p["type"], 3), p["short"]))

    return wave(True), wave(False)


# ---------------------------------------------------------------- 深渊 / 剧诗 / 前瞻

ABYSS_RE = re.compile(
    r"===当前版本祝福一览===[\s\S]{0,160}?\{\|\s*class=\"wikitable\"[^\n]*\n"
    r"!\s*([^\n（(]{2,14})（\s*(\d{4}/\d{1,2}/\d{1,2})\s*[-~—]\s*(\d{4}/\d{1,2}/\d{1,2})\s*）\s*\r?\n"
    r"\|([^\n]+)")

COLOR_TPL_RE = re.compile(r"\{\{颜色\|[^|}]*\|([^}]+)\}\}")
WIKI_LINK_RE = re.compile(r"\[\[(?:[^|\]]*\|)?([^\]]+)\]\]")


def clean_markup(text: str) -> str:
    text = COLOR_TPL_RE.sub(r"\1", text)
    text = WIKI_LINK_RE.sub(r"\1", text)
    return text.replace("'" + "'" + "'", "").replace("<br>", "\n").replace("&nbsp;", " ").strip()


def _date_at4(text: str) -> dt.datetime | None:
    """只写日期的字段（如深渊祝福表头），按当天 04:00 算。"""
    try:
        d = dt.datetime.strptime(text.strip(), "%Y/%m/%d")
    except ValueError:
        return None
    return d.replace(hour=4, tzinfo=TZ)


def parse_abyss(wikitext: str) -> dict | None:
    m = ABYSS_RE.search(wikitext)
    if not m:
        return None
    start, end = _date_at4(m.group(2)), _date_at4(m.group(3))
    if not start or not end:
        return None
    return {
        "period": m.group(1).strip(),
        "start": iso(start),
        "end": iso(end),
        "buff": clean_markup(m.group(4)),
    }


THEATER_PERIOD_RE = re.compile(r"本期为<b>([^<]{1,20})</b>")
TIMER_TPL_RE = re.compile(r"\{\{计时\|(\d{4})\|(\d{1,2})\|(\d{1,2})\|(\d{1,2})\|")


def parse_theater(wikitext: str) -> dict | None:
    m = TIMER_TPL_RE.search(wikitext)
    if not m:
        return None
    y, mo, d, h = (int(x) for x in m.groups())
    pm = THEATER_PERIOD_RE.search(wikitext)
    return {"period": pm.group(1).strip() if pm else "", "start": iso(dt.datetime(y, mo, d, h, 0, tzinfo=TZ))}


PREVIEW_LIVE_RE = re.compile(r"(\d{4})年(\d{1,2})月(\d{1,2})日\s*<b>(\d{1,2}):(\d{2})</b>")
PREVIEW_CODES_RE = re.compile(r"兑换码[^：:\n]{0,12}[：:]\s*([\s\S]{0,600}?)(?=有效期|==|\n\*[^<\n])")
PREVIEW_EXPIRE_RE = re.compile(r"有效期至\s*(\d{4})年(\d{1,2})月(\d{1,2})日\s*(中午|早上|凌晨)?\s*(\d{1,2})?:?(\d{2})?")


def parse_preview(wikitext: str, version: str) -> dict | None:
    """前瞻直播总结页：兑换码 + 有效期。只有三天有效期，所以只当附加信息用。"""
    codes: list[str] = []
    block = PREVIEW_CODES_RE.search(wikitext)
    if block:
        for raw in block.group(1).split("<br>"):
            line = clean_markup(raw).strip().strip("*· ")
            if not (2 <= len(line) <= 24):
                continue
            if any(k in line for k in ("有效期", "兑换码", "地址")):
                continue
            if line not in codes:
                codes.append(line)

    live = PREVIEW_LIVE_RE.search(wikitext)
    expire = PREVIEW_EXPIRE_RE.search(wikitext)
    if not codes and not expire:
        return None

    live_at = None
    if live:
        live_at = dt.datetime(*(int(x) for x in live.groups()), tzinfo=TZ)

    expire_at = None
    if expire:
        y, mo, d = (int(expire.group(i)) for i in (1, 2, 3))
        hh = int(expire.group(5)) if expire.group(5) else {"中午": 12, "早上": 8, "凌晨": 4}.get(expire.group(4) or "", 0)
        mm = int(expire.group(6)) if expire.group(6) else 0
        expire_at = dt.datetime(y, mo, d, hh, mm, tzinfo=TZ)

    page = "原神" + version + "版本前瞻直播总结"
    return {
        "version": version,
        "liveAt": iso(live_at),
        "codes": codes,
        "codeExpire": iso(expire_at),
        "pageUrl": "https://wiki.biligame.com/ys/" + urllib.parse.quote(page),
    }


# ---------------------------------------------------------------- 时间推算

def compute_challenges(now: dt.datetime, version_start: dt.datetime | None,
                       version_end: dt.datetime | None, war: dict | None,
                       abyss: dict | None = None, theater: dict | None = None) -> list[dict]:
    """挑战时间优先用页面给的（渊月祝福表头、剧诗计时模板），拿不到才按规则算。"""
    items: list[dict] = []

    def monthly(day: int) -> tuple[dt.datetime, dt.datetime]:
        anchor = now.replace(day=day, hour=4, minute=0, second=0, microsecond=0)
        if anchor > now:
            prev_month = (anchor.replace(day=1) - dt.timedelta(days=1))
            start = prev_month.replace(day=min(day, 28), hour=4, minute=0, second=0, microsecond=0)
        else:
            start = anchor
        nxt = (start.replace(day=1) + dt.timedelta(days=32)).replace(day=day, hour=4, minute=0, second=0, microsecond=0)
        return start, nxt

    if abyss:
        items.append({
            "key": "abyss",
            "name": "深境螺旋",
            "subtitle": "渊月螺旋",
            "period": abyss.get("period", ""),
            "start": abyss["start"],
            "end": abyss["end"],
            "buffTitle": "渊月祝福",
            "buff": abyss.get("buff", ""),
            "rule": "每月 16 日 04:00 重置",
        })
    else:
        abyss_start, abyss_end = monthly(16)
        items.append({
            "key": "abyss",
            "name": "深境螺旋",
            "subtitle": "渊月螺旋",
            "start": iso(abyss_start),
            "end": iso(abyss_end),
            "rule": "每月 16 日 04:00 重置",
        })

    if theater:
        t_start = from_iso(theater["start"])
        t_end = t_start.replace(month=t_start.month % 12 + 1) if t_start.month < 12 else t_start.replace(year=t_start.year + 1, month=1)
        items.append({
            "key": "theater",
            "name": "幻想真境剧诗",
            "subtitle": theater.get("period") or "每月 1 日刷新",
            "period": theater.get("period", ""),
            "start": theater["start"],
            "end": iso(t_end),
            "rule": "每月 1 日 04:00 刷新",
        })
    else:
        theater_start, theater_end = monthly(1)
        items.append({
            "key": "theater",
            "name": "幻想真境剧诗",
            "subtitle": "每月 1 日刷新",
            "start": iso(theater_start),
            "end": iso(theater_end),
            "rule": "每月 1 日 04:00 刷新",
        })

    if war:
        items.append({
            "key": "war",
            "name": "幽境危战",
            "subtitle": war.get("period") or war.get("subtitle", ""),
            "period": war.get("period", ""),
            "start": war.get("start"),
            "end": war.get("end"),
            "burstEnd": war.get("burstEnd"),
            "buffTitle": "紊乱爆发期",
            "buff": war.get("buff", ""),
            "rule": war.get("rule", "版本内限时开放"),
        })
    elif version_start and version_end:
        items.append({
            "key": "war",
            "name": "幽境危战",
            "subtitle": "版本内限时",
            "start": iso(version_start + dt.timedelta(days=7, hours=4)),
            "end": iso(version_end - dt.timedelta(hours=2)),
            "rule": "版本内限时开放（按版本推算）",
        })
    return items


WAR_BURST_RE = re.compile(r"紊乱爆发期：(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})～(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})")
WAR_RANGE_RE = re.compile(r"挑战时间：(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})～(\d{4}/\d{1,2}/\d{1,2} \d{1,2}:\d{2})")


def parse_war(wikitext: str, version_label: str) -> dict | None:
    """从「幽境危战/7.X」读最后一期起止，顺带拿期数。"""
    matches = list(WAR_RANGE_RE.finditer(wikitext))
    if not matches:
        return None
    # 7.X 页各期是倒序排的，取结束时间最晚的那一期，别用「最后一个匹配」
    m = max(matches, key=lambda x: parse_local(x.group(2)) or dt.datetime.min.replace(tzinfo=TZ))
    start, end = parse_local(m.group(1)), parse_local(m.group(2))
    if not start or not end:
        return None
    head = wikitext[:m.start()]
    periods = re.findall(r"===幽境危战/([^（(]+)（([^）)]+)）===", head)
    period_text = periods[-1][0] if periods else ""
    version_text = periods[-1][1] if periods else version_label

    burst_end = None
    burst = WAR_BURST_RE.search(wikitext, m.start())
    if burst:
        burst_end = parse_local(burst.group(2))

    buff = f"在此之前挑战可拿额外奖励，{burst_end:%m-%d %H:%M} 结束" if burst_end else ""
    return {
        "start": iso(start),
        "end": iso(end),
        "period": period_text,
        "subtitle": f"{period_text}（{version_text}）" if period_text else version_label,
        "burstEnd": iso(burst_end),
        "buff": buff,
        "rule": "版本内限时开放",
    }


# ---------------------------------------------------------------- 组装

def build(now: dt.datetime) -> dict:
    home = api_parse("首页", "text")
    home_pools, activities = parse_home(home, now)
    sources = ["首页"]

    versions = parse_versions(api_parse("版本历史", "wikitext"))
    versions = [v for v in versions if v["start"] <= now + dt.timedelta(days=VERSION_CYCLE_DAYS * 2)]
    current = None
    for v in versions:
        if v["start"] <= now:
            current = v
    if current is None and versions:
        current = versions[0]

    version_block = None
    if current:
        start = current["start"]
        end = start + dt.timedelta(days=VERSION_CYCLE_DAYS)
        # 前瞻直播：更新周上上周的周五 20:00，即更新日前 12 天。
        # 当前版本的前瞻多半已经开过了，所以给「下一次还没到的」那个。
        candidates = [start - dt.timedelta(days=12), end - dt.timedelta(days=12)]
        preview = next((c.replace(hour=20, minute=0) for c in candidates
                        if c.replace(hour=20, minute=0) > now), candidates[-1].replace(hour=20, minute=0))
        notice = start - dt.timedelta(days=2)
        notice = notice.replace(hour=12, minute=0)
        nxt = re.match(r"^(\d+)\.(\d+)$", current["number"])
        next_number = f"{nxt.group(1)}.{int(nxt.group(2)) + 1}" if nxt else None
        version_block = {
            "number": current["number"],
            "title": current["title"],
            "event": current["event"],
            "start": iso(start),
            "end": iso(end),
            "preview": iso(preview),
            "maintenanceNotice": iso(notice),
            "nextNumber": next_number,
            "nextStart": iso(end),
        }

    war = None
    # 「幽境危战/当期」只是 section 引用，实际内容在 7.X 页里，所以直接读那一页取最后一期
    try:
        war = parse_war(api_parse("幽境危战/7.X", "wikitext"), current["number"] if current else "")
        if war:
            sources.append("幽境危战/7.X")
    except Exception:  # noqa: BLE001 页面不存在时不影响其它数据
        war = None

    # 卡池优先用 SMW 的结构化结果：有 UP 名单、有期数，还能拿到上一期
    pools, previous_pools = home_pools, []
    try:
        ask = api_ask(POOL_QUERY)
        current_pools, previous_pools = parse_ask_pools(ask, now)
        if current_pools:
            pools = current_pools
            sources.append("祈愿(ask)")
    except Exception:  # noqa: BLE001 结构化查询挂了就用首页那份
        pass

    abyss = theater = preview = None
    try:
        abyss = parse_abyss(api_parse("渊月螺旋", "wikitext"))
        if abyss:
            sources.append("渊月螺旋")
    except Exception:  # noqa: BLE001
        pass

    try:
        theater = parse_theater(api_parse("幻想真境剧诗/当期", "wikitext"))
        if theater:
            sources.append("幻想真境剧诗/当期")
    except Exception:  # noqa: BLE001
        pass

    if current:
        try:
            page = f"原神{current['number']}版本前瞻直播总结"
            preview = parse_preview(api_parse(page, "wikitext"), current["number"])
            if preview:
                sources.append(page)
        except Exception:  # noqa: BLE001
            pass

    challenges = compute_challenges(
        now,
        current["start"] if current else None,
        current["start"] + dt.timedelta(days=VERSION_CYCLE_DAYS) if current else None,
        war,
        abyss,
        theater,
    )

    return {
        "schemaVersion": 2,
        "fetchedAt": iso(now),
        "source": "bwiki",
        "version": version_block,
        "pools": pools,
        "previousPools": previous_pools,
        "activities": activities,
        "challenges": challenges,
        "preview": preview,
        "sources": sources,
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--stdout", action="store_true", help="只打印，不写文件")
    parser.add_argument("--now", help="调试用：指定当前时间，如 2026-11-28T00:00:00")
    args = parser.parse_args()

    now = parse_local(args.now.replace("T", " ")) if args.now else dt.datetime.now(TZ)
    data = build(now)
    text = json.dumps(data, ensure_ascii=False, indent=2)

    if args.stdout:
        print(text)
        return 0

    TARGET.parent.mkdir(parents=True, exist_ok=True)
    TARGET.write_text(text + "\n", encoding="utf-8")
    print(f"wrote {TARGET}")
    print(f"  pools={len(data['pools'])} previous={len(data['previousPools'])} "
          f"activities={len(data['activities'])} "
          f"version={data['version']['number'] if data['version'] else None} "
          f"codes={len((data.get('preview') or {}).get('codes') or [])} "
          f"challenges={[c['key'] for c in data['challenges']]}")
    print(f"  sources={' '.join(data['sources'])}")
    return 0


if __name__ == "__main__":
    print("[!] 已停用：首页一览的数据源现在是狛荷屋，这个脚本会把种子覆盖回 BWiki 版本。",
          file=sys.stderr)
    sys.exit(main())
