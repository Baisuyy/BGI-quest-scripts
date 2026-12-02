"""把五星武器图标抓到游戏一览的随包资源里。

BWiki 的武器页面没有图标属性，但每把武器页都用到 `文件:无背景-武器-<名>.png`，
这是 256×256 的透明底武器图，正好垫在卡池卡的方框里。之前直接请求
`Special:FilePath/<武器名>.png` 会 404，是因为那只是「带背景方图」，名字对不上，
而且不带 Referer 容易被 WAF 挡成 567。

名单走 SMW：`[[分类:武器]][[稀有度::5]]`，77 把，一次拿全。
"""

from __future__ import annotations

import io
import json
import time
import urllib.parse
import urllib.request
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parents[2]
OUT_DIR = ROOT / "BetterGenshinImpact" / "Core" / "GameOverview" / "Assets" / "weapons"
INDEX = ROOT / "BetterGenshinImpact" / "Core" / "GameOverview" / "Assets" / "weapons.json"

API = "https://wiki.biligame.com/ys/api.php"
UA = ("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 "
      "(KHTML, like Gecko) Chrome/122.0 Safari/537.36")
REFERER = "https://wiki.biligame.com/ys/"

# 透明底武器立绘是斜着放的，直接缩会留一圈空白，先按 alpha 裁到内容再补边
PAD_RATIO = 0.06
SIZE = 128
DELAY = 3.0


def http_get(url: str, timeout: int = 30) -> bytes:
    request = urllib.request.Request(url, headers={"User-Agent": UA, "Referer": REFERER})
    with urllib.request.urlopen(request, timeout=timeout) as response:
        return response.read()


def fetch_names() -> list[str]:
    query = "[[分类:武器]][[稀有度::5]]|?名称|limit=300"
    url = f"{API}?action=ask&format=json&query={urllib.parse.quote(query)}"
    payload = json.loads(http_get(url))
    results = payload.get("query", {}).get("results", {})
    names = [item.get("fulltext") or key for key, item in results.items()]
    return sorted({n for n in names if n})


def trim_to_content(image: Image.Image) -> Image.Image:
    """按 alpha 裁掉透明边，再把内容等比缩放、居中补成方形。"""
    rgba = image.convert("RGBA")
    bbox = rgba.getbbox()
    if bbox:
        rgba = rgba.crop(bbox)

    side = max(rgba.size)
    canvas = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    canvas.paste(rgba, ((side - rgba.width) // 2, (side - rgba.height) // 2), rgba)

    inner = int(side * (1 - PAD_RATIO * 2))
    canvas = canvas.resize((inner, inner), Image.LANCZOS)
    framed = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    framed.paste(canvas, ((side - inner) // 2, (side - inner) // 2), canvas)
    return framed.resize((SIZE, SIZE), Image.LANCZOS)


def fetch_png(name: str) -> tuple[bytes, bool] | None:
    """先找透明底立绘；个别老武器没有这个文件，退到带背景的方图。"""
    for template, transparent in ((f"无背景-武器-{name}", True), (name, False)):
        url = f"https://wiki.biligame.com/ys/Special:FilePath/{urllib.parse.quote(template)}.png"
        try:
            raw = http_get(url)
        except Exception:  # noqa: BLE001 - 404 是常态，换下一个
            continue

        # WAF 拦截会返回 567 + HTML，长度也不小，必须验 PNG 魔数
        if raw.startswith(b"\x89PNG"):
            return raw, transparent

    return None


def download(name: str) -> bool | None:
    """True = 本次下载成功，False = 失败，None = 已有文件跳过。"""
    file = OUT_DIR / f"{name}.png"
    if file.exists() and file.stat().st_size > 1024:
        return None

    fetched = fetch_png(name)
    if fetched is None:
        print(f"  [x] {name}: BWiki 没有可用图片")
        return False

    raw, transparent = fetched
    try:
        image = Image.open(io.BytesIO(raw))
        # 透明底那张要按 alpha 裁边再补方形；带背景的方图直接缩
        out = trim_to_content(image) if transparent else image.convert("RGB").resize((SIZE, SIZE), Image.LANCZOS)
        out.save(file, "PNG", optimize=True)
    except Exception as error:  # noqa: BLE001
        print(f"  [x] {name}: 处理失败 {error}")
        return False

    return True


def main() -> None:
    OUT_DIR.mkdir(parents=True, exist_ok=True)
    names = fetch_names()
    print(f"五星武器 {len(names)} 把")

    ok, failed = [], []
    for index, name in enumerate(names, 1):
        result = download(name)
        if result is None:
            ok.append(name)     # 已有文件，不重复请求也不等
            continue

        if result:
            ok.append(name)
            print(f"[{index}/{len(names)}] {name}")
        else:
            failed.append(name)
        time.sleep(DELAY)

    # 索引只记成功的，和磁盘保持一致
    INDEX.write_text(
        json.dumps({"size": SIZE, "weapons": sorted(ok)}, ensure_ascii=False, indent=2) + "\n",
        encoding="utf-8")

    total = sum((OUT_DIR / f"{n}.png").stat().st_size for n in ok)
    print(f"完成 {len(ok)}/{len(names)}，共 {total / 1024:.0f} KB")
    if failed:
        print("失败：" + "、".join(failed))


if __name__ == "__main__":
    main()
