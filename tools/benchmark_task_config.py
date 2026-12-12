"""Repeatable read-only task-configuration benchmark; no controller or client."""
import argparse
import json
import math
from pathlib import Path
import statistics
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT/'agent'))
from task_catalog import _configuration, execution_plan


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--runs', type=int, default=20)
    parser.add_argument('--root', type=Path, default=ROOT)
    parser.add_argument('--entry', help='Benchmark one execution plan, including recording inspection')
    parser.add_argument('--name', help='Disambiguate tasks sharing an entry')
    parser.add_argument('--overrides', type=Path, help='JSON pipeline override object')
    args = parser.parse_args()
    if not 1 <= args.runs <= 1000:
        parser.error('runs must be between 1 and 1000')
    root = args.root.resolve()
    interface, nodes = _configuration(root)
    if args.entry:
        options = json.loads(args.overrides.read_bytes()) if args.overrides else {}
        names = [task['name'] for task in interface['task']
                 if task['entry'] == args.entry and (not args.name or task['name'] == args.name)]
        if len(names) != 1:
            parser.error('specify a unique --entry and --name')
    elif args.name or args.overrides:
        parser.error('--name and --overrides require --entry')
    times, cpu = [], []
    for _ in range(args.runs):
        start, process = time.perf_counter(), time.process_time()
        if args.entry:
            execution_plan(root, names[0], args.entry, overrides=options, report_unbound=True)
        else:
            _configuration(root)
        times.append((time.perf_counter()-start)*1000)
        cpu.append((time.process_time()-process)*1000)
    print(json.dumps(dict(runs=args.runs, nodes=len(nodes), tasks=len(interface.get('task',[])),
        entry=args.entry, median_ms=statistics.median(times), min_ms=min(times), max_ms=max(times),
        p95_ms=sorted(times)[math.ceil(.95*len(times))-1], median_cpu_ms=statistics.median(cpu)), indent=2))
