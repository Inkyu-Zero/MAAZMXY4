"""Compare repeated DP starts on an isolated sample rotating through seven roles.

Usage: python tools/measure_table_warm.py [number of games]
"""
from __future__ import annotations

import os
import sys
import time
from pathlib import Path
import tempfile
from unittest.mock import patch

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from agent import adventure_logic as logic  # noqa: E402

OLD_THRESHOLD = 400_000  # 旧 EXACT_RESET_THRESHOLD，仅用于对比


def run(rounds: int, old_policy: bool) -> tuple:
    """按角色序跑 rounds 局「第一题」，返回 (总拉表秒数, 逐局明细)。"""
    names = sorted(logic.CHARACTERS)
    order = [names[i % len(names)] for i in range(rounds)]
    logic.reset_exact_memo()
    total = 0.0
    rows = []
    events = logic.load_events()
    with tempfile.TemporaryDirectory(prefix="adventure-bench-") as directory:
        for i, name in enumerate(order):
            if old_policy and logic.exact_stats()[0] > OLD_THRESHOLD:
                logic.reset_exact_memo()
            logic.maybe_reset_exact_memo(name)
            cache = str(Path(directory)/(name + ".pk.gz"))
            with patch.object(logic, "_exact_cache_file", return_value=cache):
                t0 = time.perf_counter()
                logic.choose(events, "冒险前没好武器", dict(logic.CHARACTERS[name]), question=0)
                dt = time.perf_counter() - t0
                if not old_policy:
                    logic.save_exact_cache()
            total += dt
            rows.append((i + 1, name, dt, logic.exact_stats()[0]))
    return total, rows


def main() -> None:
    rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 14
    print(f"角色序：{' -> '.join(sorted(logic.CHARACTERS))} 循环，共 {rounds} 局\n")

    for label, old in (("对照（不写磁盘缓存）", True),
                       ("当前策略（按角色复用磁盘缓存）", False)):
        total, rows = run(rounds, old)
        print(f"=== {label} ===")
        for i, name, dt, st in rows:
            print(f"  第 {i:2d} 局 {name:<3} 拉表 {dt:6.2f}s   表 {st:>9,}")
        print(f"  合计拉表 {total:6.2f}s，平均每局 {total / rounds:5.2f}s\n")

    print(f"EXACT_MAX_STATES = {logic.EXACT_MAX_STATES:,}")


if __name__ == "__main__":
    main()
