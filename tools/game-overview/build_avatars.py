#!/usr/bin/env python3
"""下载角色头像，随程序打包。

为什么不在运行时下载：
  1. BWiki 的 `Special:FilePath/<角色名>.png` 有 WAF，短时间连发会返回 567，
     而首页一次就要 3~4 张，很容易整块头像空掉。
  2. 米游社观测枢（官方）的角色频道一次能拿到全部角色和图标，质量 196×196、透明底，
     比 BWiki 的 106×106 更清楚。
  3. 打包进 Assets 后，断网、换池、首次启动都能立刻出图。

数据源：
  https://api-takumi-static.mihoyo.com/common/blackboard/ys_obc/v1/home/content/list?app_sn=ys_obc&channel_id=25

输出：
  BetterGenshinImpact/Core/GameOverview/Assets/avatars/<角色名>.png
  BetterGenshinImpact/Core/GameOverview/Assets/avatars.json

用法：
  python3 tools/game-overview/build_avatars.py
  python3 tools/game-overview/build_avatars.py --refresh   # 忽略已有文件，全部重下
"""

from __future__ import annotations

import argparse
import io
import json
import re
import time
import urllib.request
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
OUT_DIR = ROOT / "BetterGenshinImpact" / "Core" / "GameOverview" / "Assets"
AVATAR_DIR = OUT_DIR / "avatars"
INDEX = OUT_DIR / "avatars.json"

OBC_ROLE_CHANNEL = "https://api-takumi-static.mihoyo.com/common/blackboard/ys_obc/v1/home/content/list?app_sn=ys_obc&channel_id=25"
UA = {"User-Agent": "Mozilla/5.0 (Windows NT 10.0; Win64; x64) BetterGI-avatar-builder"}
SIZE = 128

# 观测枢里带宣传后缀的名字，落到文件名上要干净
NAME_SUFFIX = re.compile(r"【[^】]*】$")


def http_json(url: str) -> dict:
    req = urllib.request.Request(url, headers=UA)
    with urllib.request.urlopen(req, timeout=30) as resp:
        return json.load(resp)


def http_bytes(url: str) -> bytes:
    req = urllib.request.Request(url, headers={**UA, "Referer": "https://wiki.biligame.com/ys/"})
    with urllib.request.urlopen(req, timeout=40) as resp:
        return resp.read()


def clean_name(name: str) -> str:
    return NAME_SUFFIX.sub("", (name or "").strip()).strip()


def resize_png(raw: bytes) -> bytes | None:
    try:
        from PIL import Image
    except ImportError:
        return raw

    try:
        im = Image.open(io.BytesIO(raw))
        im = im.convert("RGBA")
        if im.size != (SIZE, SIZE):
            im = im.resize((SIZE, SIZE), Image.LANCZOS)
        buf = io.BytesIO()
        im.save(buf, "PNG", optimize=True)
        return buf.getvalue()
    except Exception:
        return None


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--refresh", action="store_true", help="已有文件也重下")
    args = parser.parse_args()

    data = http_json(OBC_ROLE_CHANNEL)
    items = (data.get("data") or {}).get("list") or []
    if not items:
        print("观测枢返回为空，检查接口是否变了")
        return 1

    roles = []
    for entry in items:
        for item in entry.get("list") or []:
            name = clean_name(item.get("title"))
            icon = item.get("icon")
            if not name or not icon:
                continue
            roles.append((name, icon))

    # 同名去重，后出现的（正式版）覆盖预告
    dedup: dict[str, str] = {}
    for name, icon in roles:
        dedup[name] = icon

    AVATAR_DIR.mkdir(parents=True, exist_ok=True)

    index: dict[str, dict] = {}
    downloaded = skipped = failed = 0

    for i, (name, icon) in enumerate(sorted(dedup.items()), 1):
        safe = re.sub(r'[\\/:*?"<>|]', "_", name)
        file = AVATAR_DIR / f"{safe}.png"

        if file.exists() and file.stat().st_size > 1024 and not args.refresh:
            index[name] = {"file": file.name, "source": "cache"}
            skipped += 1
            continue

        try:
            raw = http_bytes(icon)
            if len(raw) < 1024:
                raise ValueError(f"too small: {len(raw)}")

            png = resize_png(raw)
            if png is None:
                raise ValueError("not an image")

            file.write_bytes(png)
            index[name] = {"file": file.name, "source": icon}
            downloaded += 1
            print(f"[{i:3d}] {name} {len(png) // 1024}KB")
            time.sleep(0.15)
        except Exception as exc:
            failed += 1
            print(f"[{i:3d}] {name} 失败：{exc}")

    INDEX.write_text(
        json.dumps(
            {
                "schemaVersion": 1,
                "generatedAt": time.strftime("%Y-%m-%dT%H:%M:%S+08:00"),
                "size": SIZE,
                "source": OBC_ROLE_CHANNEL,
                "roles": index,
            },
            ensure_ascii=False,
            indent=2,
        )
        + "\n",
        encoding="utf-8",
    )

    total = sum(f.stat().st_size for f in AVATAR_DIR.glob("*.png")) / 1024 / 1024
    print(f"\n完成：新增 {downloaded}，复用 {skipped}，失败 {failed}，共 {len(index)} 张 / {total:.1f}MB")
    return 0 if failed == 0 else 2


if __name__ == "__main__":
    raise SystemExit(main())
