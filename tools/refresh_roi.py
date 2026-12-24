"""把 pipeline JSON 里的百分比 roi 展开成像素。

MAA 只认像素坐标，所以给「按比例写、按像素跑」加一层编译：

    "roi": ["17.4%", "55.6%", "55.8%", "18.1%"]
    "roi": "17.4%,55.6%,55.8%,18.1%"

展开成（基准 1147x720）：

    "roi": [199, 400, 640, 130]

用法：

    python tools/refresh_roi.py            # 展开所有 pipeline
    python tools/refresh_roi.py --check    # 检查源文件展开结果与运行资源是否一致
"""
from __future__ import annotations

import argparse
import json
import re
from pathlib import Path

BASE_W = 1147
BASE_H = 720
PERCENT = re.compile(r"^\s*(-?\d+(?:\.\d+)?)\s*%\s*$")


def to_px(value, base: int) -> int:
    """百分比字符串 -> 像素；不是百分比就原样返回。"""
    if isinstance(value, str):
        matched = PERCENT.match(value)
        if matched:
            return int(round(float(matched.group(1)) * base / 100.0))
        return int(value)
    return int(value)


def expand_roi(roi, width: int = BASE_W, height: int = BASE_H):
    """把一个 roi 展开成 [x, y, w, h]；认不出的原样返回。"""
    if isinstance(roi, str):
        parts = [p for p in roi.split(",") if p.strip()]
        if len(parts) != 4:
            return roi              # 节点名 / 锚点名，不是坐标
        roi = parts
    if not isinstance(roi, list) or len(roi) != 4:
        return roi
    if not any(isinstance(v, str) and "%" in v for v in roi):
        return roi                  # 已经是像素，不动
    return [to_px(roi[0], width), to_px(roi[1], height),
            to_px(roi[2], width), to_px(roi[3], height)]


def walk(node, width: int, height: int) -> int:
    """递归处理一个 JSON 树，返回展开了几处。"""
    if isinstance(node, dict):
        changed = 0
        for key, value in list(node.items()):
            if key in ("roi", "target") and not isinstance(value, dict):
                new = expand_roi(value, width, height)
                if new is not value and new != value:
                    node[key] = new
                    changed += 1
            else:
                changed += walk(value, width, height)
        return changed
    if isinstance(node, list):
        return sum(walk(item, width, height) for item in node)
    return 0


def compile_directory(source: Path, destination: Path, check: bool) -> int:
    """Compare parsed values, preserving hand-formatted runtime files on a no-op."""
    differences = 0
    for path in sorted(source.glob("*.json")):
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        walk(data, BASE_W, BASE_H)
        output = destination / path.name
        if output.is_file() and data == json.loads(output.read_text(encoding="utf-8-sig")):
            continue
        differences += 1
        if check:
            print(f"运行资源与坐标源不一致：{output}")
        else:
            output.parent.mkdir(parents=True, exist_ok=True)
            output.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n",
                              encoding="utf8", newline="\n")
    return differences


def write_generated_pipeline(path: Path, nodes: dict) -> None:
    """Keep upstream percentage fields in pipeline_src and emit their runtime pixels."""
    from copy import deepcopy
    source = path.parent.parent / "pipeline_src" / path.name
    if source.is_file():
        def preserve_units(value, previous):
            if isinstance(value, dict) and isinstance(previous, dict):
                for key, item in value.items():
                    old = previous.get(key)
                    if (key in ("roi", "target") and isinstance(item, list) and len(item) == 4
                            and isinstance(old, list) and len(old) == 4):
                        value[key] = [f"{px * 100 / base:.1f}%"
                                      if isinstance(unit, str) and PERCENT.match(unit) and isinstance(px, int) else px
                                      for px, unit, base in zip(item, old, (BASE_W, BASE_H, BASE_W, BASE_H))]
                    else:
                        preserve_units(item, old)
            elif isinstance(value, list) and isinstance(previous, list):
                for item, old in zip(value, previous):
                    preserve_units(item, old)
        nodes = deepcopy(nodes)
        preserve_units(nodes, json.loads(source.read_bytes()))
        source.write_text(json.dumps(nodes, ensure_ascii=False, indent=2) + "\n", encoding="utf8", newline="\n")
        walk(nodes, BASE_W, BASE_H)
    path.write_text(json.dumps(nodes, ensure_ascii=False, indent=2) + "\n", encoding="utf8", newline="\n")


def main() -> int:
    parser = argparse.ArgumentParser(description="百分比 roi -> 像素")
    parser.add_argument("--check", action="store_true", help="只检查，不写回")
    parser.add_argument("--dir", action="append", help="pipeline 目录，可多次指定")
    parsed = parser.parse_args()

    root = Path(__file__).resolve().parent.parent
    # 源是 pipeline_src/（百分比），产物写回 pipeline/（像素，MFA 实际加载的）。
    pairs = [(str(root / "resource" / "base" / "pipeline_src"),
              str(root / "resource" / "base" / "pipeline")),
             (str(root / "assets" / "resource" / "base" / "pipeline_src"),
              str(root / "assets" / "resource" / "base" / "pipeline"))]
    if parsed.dir:
        pairs = [(d, d) for d in parsed.dir]
    differences = sum(compile_directory(Path(src), Path(dest), parsed.check)
                      for src, dest in pairs)
    if parsed.check:
        print(f"资源差异：{differences} 个文件")
        return int(differences != 0)
    print(f"更新了 {differences} 个文件")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
