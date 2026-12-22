#!/usr/bin/env python3
"""Verify exact MTP --list-tests bijection across all split shards (0 missing, 0 duplicated)."""

import argparse
import concurrent.futures
import json
import os
import re
import subprocess
import sys
import time
from collections import defaultdict


def list_tests(dotnet_exe: str, dll_path: str, flt: str | None) -> list[str]:
    cmd = [dotnet_exe, "exec", dll_path, "--list-tests", "--ignore-exit-code", "8"]
    if flt:
        cmd.extend(["--filter", flt])
    proc = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if proc.returncode not in (0, 8):
        raise RuntimeError(f"--list-tests failed (rc={proc.returncode}) for {dll_path}:\n{proc.stdout[-1000:]}")
    tests = []
    in_list = False
    for line in proc.stdout.splitlines():
        if "The following Tests are available:" in line:
            in_list = True
            continue
        if in_list:
            if not line.strip() or line.startswith("Test run summary:") or line.startswith("total:"):
                in_list = False
                continue
            if line.startswith("    "):
                tests.append(line.strip())
    return tests


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--plan-json", required=True)
    ap.add_argument("--test-dlls-json", required=True)
    ap.add_argument("--base-root", required=True)
    ap.add_argument("--dotnet-exe", required=True)
    args = ap.parse_args()

    t0 = time.perf_counter()
    with open(args.plan_json, "r", encoding="utf-8") as f:
        plan = json.load(f)
    with open(args.test_dlls_json, "r", encoding="utf-8") as f:
        dlls = json.load(f)

    by_proj: dict[str, list[str | None]] = defaultdict(list)
    for s in plan.get("matrix", {}).get("include", []):
        for r in s.get("runs", []):
            by_proj[r["project"]].append(r.get("filter"))

    # Only need to verify projects split across >1 filtered run
    split_projs = {p: flts for p, flts in by_proj.items() if len(flts) > 1 or any(flts)}
    if not split_projs:
        print("[bijection] No filtered/split assemblies in plan; 100% coverage trivial.")
        return 0

    base_root = os.path.abspath(args.base_root)
    failures = 0

    for proj, filters in sorted(split_projs.items()):
        entry = dlls.get(proj, {})
        rel = entry.get("core")
        if not rel:
            continue
        dll = os.path.join(base_root, rel)
        if not os.path.isfile(dll):
            print(f"[bijection] ERROR: missing DLL {dll}", file=sys.stderr)
            failures += 1
            continue

        with concurrent.futures.ThreadPoolExecutor(max_workers=min(8, len(filters) + 1)) as ex:
            fut_all = ex.submit(list_tests, args.dotnet_exe, dll, None)
            fut_parts = [ex.submit(list_tests, args.dotnet_exe, dll, flt) for flt in filters]
            all_tests = fut_all.result()
            part_lists = [f.result() for f in fut_parts]

        # Count occurrences (handling duplicate display names across theories safely via multiset)
        from collections import Counter
        c_all = Counter(all_tests)
        c_parts = Counter()
        for pl in part_lists:
            c_parts.update(pl)

        missing = c_all - c_parts
        extra = c_parts - c_all
        asm = os.path.basename(dll)
        if missing or extra:
            print(
                f"[bijection] FAIL {asm}: total={len(all_tests)} vs sum_shards={sum(len(x) for x in part_lists)} "
                f"(missing={sum(missing.values())}, duplicated={sum(extra.values())})",
                file=sys.stderr,
            )
            for k in list(missing.keys())[:10]:
                print(f"  MISSING: {k}", file=sys.stderr)
            for k in list(extra.keys())[:10]:
                print(f"  DUPLICATED: {k}", file=sys.stderr)
            failures += 1
        else:
            print(f"[bijection] PASS {asm}: {len(all_tests)} == {sum(len(x) for x in part_lists)} across {len(filters)} shard run(s) (0 missing, 0 dup)")

    print(f"[bijection] Audited {len(split_projs)} split assembly(ies) in {time.perf_counter() - t0:.2f}s")
    return 1 if failures else 0


if __name__ == "__main__":
    sys.exit(main())
