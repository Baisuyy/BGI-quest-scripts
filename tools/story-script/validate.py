#!/usr/bin/env python3
"""剧情脚本静态校验器。

用法：
    python3 tools/story-script/validate.py <文件或目录> [...]

只检查格式，不联网、不启动游戏。错误返回码 1，仅有警告返回 0。
"""

from __future__ import annotations

import json
import re
import sys
from pathlib import Path

STEP_TYPES = {"teleport", "talk", "fight", "interact", "wait", "move"}
REGIONS = {"蒙德", "璃月", "稻妻", "须弥", "枫丹", "纳塔", "挪德卡莱", "至冬"}
ID_RE = re.compile(r"^[a-z][a-z0-9_]{2,63}$")
TOP_KEYS = {"schemaVersion", "info", "steps"}
INFO_KEYS = {
    "id", "name", "type", "version", "bgi_version",
    "region", "min_adventure_rank", "tags", "note",
}
COMMON_KEYS = {"type", "comment", "timeout_sec", "retry", "optional"}
STEP_KEYS = {
    "teleport": {"point", "x", "y"},
    "talk": {"option", "skip", "end_marker"},
    "fight": {"strategy", "party", "rounds"},
    "interact": {"key", "hold_ms", "wait_sec"},
    "wait": {"task_text", "timeout_sec"},
    "move": {"x", "y", "tolerance"},
}


class Report:
    def __init__(self, path: Path):
        self.path = path
        self.errors: list[str] = []
        self.warnings: list[str] = []

    def error(self, where: str, msg: str) -> None:
        self.errors.append(f"{where}: {msg}")

    def warn(self, where: str, msg: str) -> None:
        self.warnings.append(f"{where}: {msg}")

    def dump(self) -> None:
        for e in self.errors:
            print(f"ERROR  {self.path}  {e}")
        for w in self.warnings:
            print(f"WARN   {self.path}  {w}")


def is_number(v) -> bool:
    return isinstance(v, (int, float)) and not isinstance(v, bool)


def check_int(r: Report, where: str, value, lo: int, hi: int) -> None:
    if not isinstance(value, int) or isinstance(value, bool) or not (lo <= value <= hi):
        r.error(where, f"应为 {lo}–{hi} 的整数，实际 {value!r}")


def validate(path: Path) -> Report:
    r = Report(path)
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except Exception as e:  # noqa: BLE001
        r.error("$", f"JSON 解析失败：{e}")
        return r

    if not isinstance(data, dict):
        r.error("$", "根节点必须是对象")
        return r

    extra = set(data) - TOP_KEYS
    if extra:
        r.error("$", f"未知字段 {sorted(extra)}")

    if data.get("schemaVersion") != 1:
        r.error("$.schemaVersion", "必须为 1")

    info = data.get("info")
    if not isinstance(info, dict):
        r.error("$.info", "缺失或不是对象")
        return r

    for key in ("id", "name", "type"):
        if not info.get(key):
            r.error(f"$.info.{key}", "必填")

    if isinstance(info.get("id"), str) and not ID_RE.match(info["id"]):
        r.error("$.info.id", "需匹配 ^[a-z][a-z0-9_]{2,63}$（小写字母开头，不能有连字符）")

    if info.get("type") != "story":
        r.error("$.info.type", "必须为 story")

    if "region" in info and info["region"] not in REGIONS:
        r.error("$.info.region", f"必须是 {sorted(REGIONS)} 之一")

    if "min_adventure_rank" in info:
        check_int(r, "$.info.min_adventure_rank", info["min_adventure_rank"], 0, 60)

    extra_info = set(info) - INFO_KEYS
    if extra_info:
        r.error("$.info", f"未知字段 {sorted(extra_info)}")

    steps = data.get("steps")
    if not isinstance(steps, list) or not (1 <= len(steps) <= 200):
        r.error("$.steps", "必须是非空数组，且不超过 200 步")
        return r

    for i, step in enumerate(steps):
        where = f"$.steps[{i}]"
        if not isinstance(step, dict):
            r.error(where, "步骤必须是对象")
            continue
        stype = step.get("type")
        if stype not in STEP_TYPES:
            r.error(where, f"未知步骤类型 {stype!r}，允许 {sorted(STEP_TYPES)}")
            continue

        allowed = COMMON_KEYS | STEP_KEYS[stype] | {"timeout_sec"}
        extra_step = set(step) - allowed
        if extra_step:
            r.error(where, f"{stype} 不支持字段 {sorted(extra_step)}")

        if "timeout_sec" in step:
            check_int(r, where + ".timeout_sec", step["timeout_sec"], 5, 3600)
        if "retry" in step:
            check_int(r, where + ".retry", step["retry"], 0, 3)
        if "optional" in step and not isinstance(step["optional"], bool):
            r.error(where + ".optional", "必须是布尔值")

        has_x, has_y = "x" in step, "y" in step
        for axis in ("x", "y"):
            if axis in step and not is_number(step[axis]):
                r.error(f"{where}.{axis}", "必须是数字")

        if stype == "teleport":
            if not step.get("point") and not (has_x and has_y):
                r.error(where, "teleport 需要 point 或同时给 x/y")
            if step.get("point") and (has_x or has_y):
                r.warn(where, "同时给了 point 和坐标，执行时以 point 为准")
        elif stype == "move":
            if not (has_x and has_y):
                r.error(where, "move 必须同时给 x 和 y")
            if "tolerance" in step and is_number(step["tolerance"]) and not (0 <= step["tolerance"] <= 50):
                r.error(where + ".tolerance", "范围 0–50")
        elif stype == "talk":
            if step.get("skip") is False and not step.get("option"):
                r.warn(where, "skip=false 且没有 option，会完全依赖全局自动剧情配置")
            if step.get("option") and len(step["option"]) > 100:
                r.error(where + ".option", "超过 100 字")
        elif stype == "fight":
            if "rounds" in step:
                check_int(r, where + ".rounds", step["rounds"], 1, 20)
        elif stype == "interact":
            if "hold_ms" in step:
                check_int(r, where + ".hold_ms", step["hold_ms"], 20, 3000)
        elif stype == "wait":
            if not step.get("task_text") and "timeout_sec" not in step:
                r.error(where, "wait 至少要给 task_text 或 timeout_sec，否则等于空等")
            if "task_text" in step and len(step["task_text"]) > 80:
                r.error(where + ".task_text", "超过 80 字，OCR 匹配会更难")

    return r


def iter_files(target: Path):
    if target.is_dir():
        yield from sorted(target.rglob("*.json"))
    else:
        yield target


def main(argv: list[str]) -> int:
    if not argv:
        print(__doc__)
        return 2

    errors = 0
    warnings = 0
    files = 0
    for arg in argv:
        target = Path(arg)
        if not target.exists():
            print(f"ERROR  {target}  不存在")
            errors += 1
            continue
        for path in iter_files(target):
            files += 1
            report = validate(path)
            report.dump()
            errors += len(report.errors)
            warnings += len(report.warnings)

    print(f"\n检查 {files} 个文件：{errors} 个错误，{warnings} 个警告")
    return 1 if errors else 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
