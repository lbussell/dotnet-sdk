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


ANSI_RE = re.compile(r"\x1b\[[0-9;]*[a-zA-Z]")


def list_tests(dotnet_exe: str, dll_path: str, flt: str | None, env: dict[str, str]) -> list[str]:
    cmd = [dotnet_exe, "exec", dll_path, "--list-tests", "--ignore-exit-code", "8"]
    if flt:
        cmd.extend(["--filter", flt])
    proc = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, env=env)
    if proc.returncode not in (0, 8):
        raise RuntimeError(f"--list-tests failed (rc={proc.returncode}) for {dll_path}:\n{proc.stdout[-1000:]}")
    clean_lines = [ANSI_RE.sub("", ln).rstrip("\r") for ln in proc.stdout.splitlines()]
    tests = []
    in_section = False
    summary_total = None
    for line in clean_lines:
        stripped = line.strip()
        lower = stripped.lower()
        if lower.startswith("test run summary") or lower.startswith("test discovery summary"):
            in_section = False
            continue
        m_tot = re.match(r"^total:\s*(\d+)$", lower)
        if m_tot:
            summary_total = int(m_tot.group(1))
            continue
        m_disc = re.match(r"^discovered\s+(\d+)\s+test", lower)
        if m_disc:
            summary_total = int(m_disc.group(1))
            continue
        if "the following tests are available" in lower:
            in_section = True
            continue
        if in_section:
            if not stripped:
                continue
            if line.startswith(" ") or line.startswith("\t"):
                tests.append(stripped)
            else:
                in_section = False

    if not tests:
        for line in clean_lines:
            stripped = line.strip()
            lower = stripped.lower()
            if lower.startswith("test run summary") or lower.startswith("test discovery summary"):
                break
            if not stripped:
                continue
            if (line.startswith("  ") or line.startswith("\t")) and not any(
                lower.startswith(p)
                for p in ("total:", "failed:", "succeeded:", "passed:", "skipped:", "duration:", "warning ", "info ", "error ")
            ):
                tests.append(stripped)

    if flt is None and len(tests) == 0:
        preview = "\n".join(clean_lines[:50])
        raise RuntimeError(
            f"[bijection] --list-tests parsed 0 tests for {dll_path} (summary_total={summary_total}). Raw output:\n{preview}"
        )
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
    dotnet_root = os.path.dirname(os.path.abspath(args.dotnet_exe))
    list_env = os.environ.copy()
    list_env["DOTNET_ROOT"] = dotnet_root
    list_env["DOTNET_INSTALL_DIR"] = dotnet_root
    list_env["DOTNET_MULTILEVEL_LOOKUP"] = "0"
    for cand in (
        os.path.join(base_root, "test-exec-files"),
        os.path.join(base_root, "artifacts", "test-exec-files"),
        os.path.join(base_root, "TestExecutionDirectoryFiles"),
    ):
        if os.path.isdir(cand):
            list_env["DOTNET_SDK_TEST_EXECUTION_DIRECTORY"] = cand
            list_env["DOTNET_SDK_TEST_ASSETS_DIRECTORY"] = os.path.join(cand, "TestAssets")
            break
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
            fut_all = ex.submit(list_tests, args.dotnet_exe, dll, None, list_env)
            fut_parts = [ex.submit(list_tests, args.dotnet_exe, dll, flt, list_env) for flt in filters]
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
