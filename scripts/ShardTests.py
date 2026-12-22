#!/usr/bin/env python3
"""
ShardTests.py - Duration-balanced MSTest/MTP test sharder + TRX harvester with
mathematical completeness verification (zero dropped or duplicated tests).

Subcommands:
  plan       Inspect a compiled test DLL, partition tests across N shards using
             empirical durations (or case counts when cold), verify 100% disjoint
             coverage against MTP's own `--list-tests`, and emit a GHA matrix JSON.
  parse-trx  Parse one or more .trx files across shards/suites and emit per-class
             and per-method duration JSON + markdown summary.
"""

import argparse
import glob
import json
import os
import re
import subprocess
import sys
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from datetime import datetime, timezone
from pathlib import Path

ANSI_RE = re.compile(r"\x1b\[[0-9;?]*[A-Za-z]")


def strip_ansi(s):
    return ANSI_RE.sub("", s)


def run_cmd(cmd, cwd=None, env=None):
    proc = subprocess.run(
        cmd,
        cwd=cwd,
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        text=True,
    )
    return proc.returncode, proc.stdout, proc.stderr


def list_mtp_tests(dotnet_bin, dll_path, filter_expr=None):
    """Run MTP `--list-tests` and return the ordered list of discovered test names."""
    cmd = [dotnet_bin, "exec", dll_path, "--list-tests"]
    if filter_expr:
        cmd += ["--filter", filter_expr]
    rc, out, err = run_cmd(cmd)
    # Exit code 8 means zero tests matched (acceptable when checking empty filter, handled by caller)
    if rc not in (0, 8):
        raise RuntimeError(
            f"--list-tests failed (rc={rc}) for filter={filter_expr!r}\nSTDOUT:\n{out[-2000:]}\nSTDERR:\n{err[-2000:]}"
        )

    clean_lines = [strip_ansi(l).rstrip("\r\n") for l in out.splitlines()]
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

    # Fallback for MTP output formats that omit the "The following Tests are available:" header
    # and print indented test lines directly before the summary.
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

    if filter_expr is None and len(tests) == 0:
        preview = "\n".join(clean_lines[:60])
        raise RuntimeError(
            f"--list-tests parsed 0 tests for {dll_path} (summary_total={summary_total}). Raw output:\n{preview}"
        )
    if summary_total is not None and len(tests) != summary_total and summary_total > 0:
        print(
            f"[list_mtp_tests] note: parsed {len(tests)} lines vs summary total={summary_total} (filter={bool(filter_expr)})",
            file=sys.stderr,
        )
    return tests


def inspect_assembly(dotnet_bin, inspector_cs, dll_path):
    cmd = [dotnet_bin, "run", inspector_cs, "--", dll_path]
    rc, out, err = run_cmd(cmd)
    if rc != 0:
        raise RuntimeError(
            f"InspectTestAssembly failed (rc={rc}):\nSTDOUT:\n{out}\nSTDERR:\n{err}"
        )
    # Strip any non-JSON preamble before the first '{'
    idx = out.find("{")
    if idx == -1:
        raise RuntimeError(f"No JSON found in InspectTestAssembly output:\n{out}")
    return json.loads(out[idx:])


def load_durations(path):
    if not path or not os.path.isfile(path):
        return {}, {}
    with open(path, "r", encoding="utf-8") as f:
        data = json.load(f)
    class_durs = {}
    method_durs = {}
    for suite_info in data.get("suites", {}).values():
        for cls_name, cinfo in suite_info.get("classes", {}).items():
            # Use span_s when available (actual wall-clock) or sum_dur_s
            class_durs[cls_name] = float(cinfo.get("sum_dur_s", cinfo.get("span_s", 0.0)))
        for m_fqn, minfo in suite_info.get("methods", {}).items():
            method_durs[m_fqn] = float(minfo.get("sum_dur_s", 0.0))
    return class_durs, method_durs


def cmd_plan(args):
    dotnet_bin = args.dotnet
    dll_path = os.path.abspath(args.assembly)
    repo_root = os.path.abspath(args.repo_root)
    inspector_cs = os.path.join(repo_root, "scripts", "InspectTestAssembly.cs")
    suite_name = args.suite or Path(dll_path).stem

    split_classes = {s.strip() for s in (args.split_classes or "").split(",") if s.strip()}
    online_classes = {s.strip() for s in (args.online_classes or "").split(",") if s.strip()}
    online_methods = {s.strip() for s in (args.online_methods or "").split(",") if s.strip()}
    node_classes = {s.strip() for s in (args.node_classes or "").split(",") if s.strip()}

    # Automatically split any class that has method-level online overrides
    for om in online_methods:
        if "." in om:
            split_classes.add(om.rsplit(".", 1)[0])

    # Parse --split-display entries like "CommonTemplatesTests.FeaturesSupport=console+net8.0|console+!net8.0|classlib+netstandard|classlib+!netstandard"
    split_display = {}
    for entry in (args.split_display or "").split(","):
        entry = entry.strip()
        if not entry or "=" not in entry:
            continue
        key, tokens = entry.split("=", 1)
        split_display[key.strip()] = [t.strip() for t in tokens.split("|") if t.strip()]

    def build_clause(prop, spec):
        parts = []
        for sub in spec.split("+"):
            sub = sub.strip()
            if not sub:
                continue
            if sub.startswith("!"):
                parts.append(f"{prop}!~{sub[1:]}")
            else:
                parts.append(f"{prop}~{sub}")
        return "&".join(parts)

    class_durs, method_durs = load_durations(args.durations)

    print(f"[plan:{suite_name}] Inspecting metadata for {dll_path}", file=sys.stderr)
    meta = inspect_assembly(dotnet_bin, inspector_cs, dll_path)

    print(f"[plan:{suite_name}] Discovering ground-truth tests via MTP --list-tests", file=sys.stderr)
    baseline_tests = list_mtp_tests(dotnet_bin, dll_path)
    baseline_counter = Counter(baseline_tests)
    print(f"[plan:{suite_name}] Ground-truth test count: {len(baseline_tests)} across {len(meta['classes'])} classes", file=sys.stderr)

    # Build schedulable work units: either a whole class or individual methods of split_classes
    offline_units = []
    online_units = []

    for cls in meta["classes"]:
        full_name = cls["fullName"]
        short_name = cls["shortName"]
        cls_is_online = full_name in online_classes or short_name in online_classes
        needs_node = full_name in node_classes or short_name in node_classes
        should_split = full_name in split_classes or short_name in split_classes

        if should_split:
            for m in cls["methods"]:
                m_fqn = f"{full_name}.{m['name']}"
                short_m = f"{short_name}.{m['name']}"
                is_online = cls_is_online or (m_fqn in online_methods) or (short_m in online_methods)
                est = method_durs.get(m_fqn)
                if est is None or est <= 0:
                    est = float(m["estimatedCases"]) * 8.0

                disp_tokens = split_display.get(m_fqn) or split_display.get(short_m)
                if disp_tokens:
                    # Probe which MSTest/MTP filter property matches DynamicData parameter values
                    baseline_m = list_mtp_tests(dotnet_bin, dll_path, filter_expr=f"FullyQualifiedName={m_fqn}")
                    chosen_prop = None
                    probe_counts = []
                    for prop in ("DisplayName", "Name", "FullyQualifiedName"):
                        probe_counts = [
                            len(list_mtp_tests(dotnet_bin, dll_path, filter_expr=f"(FullyQualifiedName={m_fqn}&{build_clause(prop, tok)})"))
                            for tok in disp_tokens
                        ]
                        if all(c > 0 for c in probe_counts) and sum(probe_counts) == len(baseline_m):
                            chosen_prop = prop
                            print(
                                f"[plan:{suite_name}] Split {short_m} via {prop}~{disp_tokens} -> counts={probe_counts} (total={len(baseline_m)})",
                                file=sys.stderr,
                            )
                            break
                    if chosen_prop:
                        total_c = max(1, sum(probe_counts))
                        for tok, cnt in zip(disp_tokens, probe_counts):
                            filt = f"(FullyQualifiedName={m_fqn}&{build_clause(chosen_prop, tok)})"
                            unit = {
                                "id": f"{m_fqn}[{tok}]",
                                "filter": filt,
                                "weight": est * (cnt / total_c),
                                "needs_node": needs_node,
                                "class": full_name,
                            }
                            (online_units if is_online else offline_units).append(unit)
                        continue
                    else:
                        print(
                            f"[plan:{suite_name}] Could not partition {short_m} by tokens {disp_tokens}; keeping whole method",
                            file=sys.stderr,
                        )

                # Use exact FullyQualifiedName= match so prefix names never double-match!
                filt = f"FullyQualifiedName={m_fqn}"
                unit = {
                    "id": m_fqn,
                    "filter": filt,
                    "weight": est,
                    "needs_node": needs_node,
                    "class": full_name,
                }
                (online_units if is_online else offline_units).append(unit)
        else:
            # Class-level filter: trailing '.' prevents prefix collisions like Foo matching FooBar.
            # Note: nested classes use '+' in CLR metadata, which matches MSTest FullyQualifiedName.
            filt = f"FullyQualifiedName~{full_name}."
            est = class_durs.get(full_name) or class_durs.get(short_name)
            if est is None or est <= 0:
                est = sum(float(m["estimatedCases"]) for m in cls["methods"]) * 5.0
            unit = {
                "id": full_name,
                "filter": filt,
                "weight": est,
                "needs_node": needs_node,
                "class": full_name,
            }
            (online_units if cls_is_online else offline_units).append(unit)

    total_shards = max(1, args.shards)
    reserve_online_shard = bool(online_units) and args.mode == "offline"
    offline_shard_count = max(1, total_shards - (1 if reserve_online_shard else 0))

    # If not reserving an online shard (e.g. bake/stock/hybrid mode), schedule all units together
    if not reserve_online_shard:
        offline_units.extend(online_units)
        online_units = []

    # Longest-Processing-Time-First (LPT) greedy bin packing
    bins = [{"units": [], "weight": 0.0, "nuget_mode": args.mode} for _ in range(offline_shard_count)]
    for u in sorted(offline_units, key=lambda x: (-x["weight"], x["id"])):
        lightest = min(bins, key=lambda b: b["weight"])
        lightest["units"].append(u)
        lightest["weight"] += u["weight"]

    if online_units:
        bins.append({
            "units": sorted(online_units, key=lambda x: (-x["weight"], x["id"])),
            "weight": sum(u["weight"] for u in online_units),
            "nuget_mode": "hybrid",
        })

    # Drop empty bins if shard count exceeded unit count
    bins = [b for b in bins if b["units"]]

    shards = []
    combined_counter = Counter()

    for idx, b in enumerate(bins, start=1):
        filter_expr = "|".join(u["filter"] for u in b["units"])
        needs_node = any(u["needs_node"] for u in b["units"])
        listed = list_mtp_tests(dotnet_bin, dll_path, filter_expr=filter_expr)
        shard_counter = Counter(listed)
        combined_counter += shard_counter

        shard_obj = {
            "suite": suite_name,
            "assembly": os.path.relpath(dll_path, repo_root),
            "shard_index": idx,
            "shard_total": len(bins),
            "label": f"{suite_name}-s{idx}of{len(bins)}",
            "nuget_mode": b["nuget_mode"],
            "needs_node": needs_node,
            "expected_tests": len(listed),
            "estimated_weight_s": round(b["weight"], 2),
            "unit_count": len(b["units"]),
            "filter": filter_expr,
        }
        shards.append(shard_obj)
        print(
            f"[plan:{suite_name}] shard {idx}/{len(bins)}: mode={b['nuget_mode']} node={needs_node} "
            f"units={len(b['units'])} tests={len(listed)} est={b['weight']:.1f}s filter_len={len(filter_expr)}",
            file=sys.stderr,
        )

    # Mathematical completeness assertion: 100% bijection with unfiltered --list-tests!
    missing = baseline_counter - combined_counter
    extra = combined_counter - baseline_counter
    if missing or extra:
        raise RuntimeError(
            f"[plan:{suite_name}] COMPLETENESS CHECK FAILED!\n"
            f"  baseline={len(baseline_tests)} combined={sum(combined_counter.values())}\n"
            f"  missing ({sum(missing.values())}): {list(missing.elements())[:15]}\n"
            f"  extra   ({sum(extra.values())}): {list(extra.elements())[:15]}"
        )

    print(
        f"[plan:{suite_name}] VERIFIED 100% BIJECTION: {sum(combined_counter.values())}/{len(baseline_tests)} tests covered across {len(shards)} shards (0 missing, 0 duplicates).",
        file=sys.stderr,
    )

    plan_doc = {
        "suite": suite_name,
        "assembly": os.path.relpath(dll_path, repo_root),
        "total_discovered_tests": len(baseline_tests),
        "shards": shards,
    }

    if args.out:
        os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
        with open(args.out, "w", encoding="utf-8") as f:
            json.dump(plan_doc, f, indent=2)
    else:
        print(json.dumps(plan_doc, indent=2))


def parse_ts(s):
    if not s:
        return None
    s = s.replace("Z", "+00:00")
    if "." in s:
        head, rest = s.split(".", 1)
        tz_pos = max(rest.find("+"), rest.find("-"))
        if tz_pos != -1:
            frac, tz = rest[:tz_pos], rest[tz_pos:]
        else:
            frac, tz = rest, ""
        frac = (frac + "000000")[:6]
        s = f"{head}.{frac}{tz}"
    return datetime.fromisoformat(s)


def parse_dur(s):
    if not s:
        return 0.0
    parts = s.split(":")
    if len(parts) != 3:
        return 0.0
    days = 0
    h_part = parts[0]
    if "." in h_part:
        d_str, h_part = h_part.split(".", 1)
        days = int(d_str)
    return days * 86400 + int(h_part) * 3600 + int(parts[1]) * 60 + float(parts[2])


def cmd_parse_trx(args):
    trx_files = []
    for pattern in args.inputs:
        matches = sorted(glob.glob(pattern, recursive=True))
        trx_files.extend(matches)
    if not trx_files:
        print("No TRX files matched.", file=sys.stderr)
        sys.exit(1)

    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    suites = defaultdict(lambda: {
        "shards": [],
        "total": 0,
        "passed": 0,
        "failed": 0,
        "skipped": 0,
        "sum_dur_s": 0.0,
        "max_shard_wall_s": 0.0,
        "classes": defaultdict(lambda: {
            "count": 0, "passed": 0, "failed": 0, "skipped": 0,
            "sum_dur_s": 0.0, "max_test_s": 0.0, "starts": [], "ends": [],
        }),
        "methods": defaultdict(lambda: {
            "count": 0, "passed": 0, "failed": 0, "skipped": 0,
            "sum_dur_s": 0.0, "max_test_s": 0.0,
        }),
        "failures": [],
    })

    for trx_path in trx_files:
        tree = ET.parse(trx_path)
        root = tree.getroot()
        stem = Path(trx_path).stem

        # Infer suite from shard label `<suite>-s<idx>of<N>` if present
        suite_name = stem.rsplit("-s", 1)[0] if "-s" in stem else stem

        # Read optional sibling meta.json written by runner for exact wall-clock
        meta_path = Path(trx_path).with_suffix(".meta.json")
        shard_meta = {}
        if meta_path.is_file():
            with open(meta_path, "r", encoding="utf-8") as mf:
                shard_meta = json.load(mf)
            suite_name = shard_meta.get("suite", suite_name)

        s = suites[suite_name]

        test_defs = {}
        for ut in root.findall(".//t:UnitTest", ns):
            tid = ut.attrib.get("id")
            tm = ut.find("t:TestMethod", ns)
            if tm is not None:
                cls_full = tm.attrib.get("className", "").split(",")[0].strip()
                m_name = tm.attrib.get("name", "").strip()
            else:
                cls_full, m_name = "Unknown", "Unknown"
            test_defs[tid] = (cls_full, m_name)

        counters = root.find(".//t:Counters", ns)
        c_total = int(counters.attrib.get("total", 0)) if counters is not None else 0
        c_passed = int(counters.attrib.get("passed", 0)) if counters is not None else 0
        c_failed = int(counters.attrib.get("failed", 0)) if counters is not None else 0
        c_skipped = int(counters.attrib.get("notExecuted", 0)) if counters is not None else 0

        times = root.find(".//t:Times", ns)
        trx_wall_s = 0.0
        if times is not None:
            st = parse_ts(times.attrib.get("start"))
            en = parse_ts(times.attrib.get("finish"))
            if st and en:
                trx_wall_s = max(0.0, (en - st).total_seconds())

        wall_s = float(shard_meta.get("wall_s", trx_wall_s))
        shard_sum_dur = 0.0

        for r in root.findall(".//t:UnitTestResult", ns):
            tid = r.attrib.get("testId")
            cls_full, m_name = test_defs.get(tid, ("Unknown", "Unknown"))
            outcome = r.attrib.get("outcome", "")
            dur = parse_dur(r.attrib.get("duration", ""))
            st = parse_ts(r.attrib.get("startTime", ""))
            en = parse_ts(r.attrib.get("endTime", ""))
            shard_sum_dur += dur

            c = s["classes"][cls_full]
            c["count"] += 1
            c["sum_dur_s"] += dur
            c["max_test_s"] = max(c["max_test_s"], dur)
            if st:
                c["starts"].append(st)
            if en:
                c["ends"].append(en)

            m_fqn = f"{cls_full}.{m_name}"
            m = s["methods"][m_fqn]
            m["count"] += 1
            m["sum_dur_s"] += dur
            m["max_test_s"] = max(m["max_test_s"], dur)

            if outcome == "Passed":
                c["passed"] += 1
                m["passed"] += 1
            elif outcome == "Failed":
                c["failed"] += 1
                m["failed"] += 1
                msg_el = r.find(".//t:Message", ns)
                msg = (msg_el.text or "").strip().replace("\n", " ")[:320] if msg_el is not None else ""
                s["failures"].append({
                    "shard": stem,
                    "class": cls_full,
                    "method": m_name,
                    "testName": r.attrib.get("testName", ""),
                    "duration_s": round(dur, 2),
                    "message": msg,
                })
            else:
                c["skipped"] += 1
                m["skipped"] += 1

        s["total"] += c_total
        s["passed"] += c_passed
        s["failed"] += c_failed
        s["skipped"] += c_skipped
        s["sum_dur_s"] += shard_sum_dur
        s["max_shard_wall_s"] = max(s["max_shard_wall_s"], wall_s)
        s["shards"].append({
            "label": stem,
            "nuget_mode": shard_meta.get("nuget_mode", "unknown"),
            "exit_code": shard_meta.get("exit_code", 0 if c_failed == 0 else 1),
            "wall_s": round(wall_s, 2),
            "trx_wall_s": round(trx_wall_s, 2),
            "sum_dur_s": round(shard_sum_dur, 2),
            "eff_parallelism": round(shard_sum_dur / wall_s, 2) if wall_s > 0 else 0.0,
            "total": c_total,
            "passed": c_passed,
            "failed": c_failed,
            "skipped": c_skipped,
        })

    # Finalize JSON structure
    out_suites = {}
    for suite_name, s in sorted(suites.items()):
        classes_out = {}
        for cls_full, c in sorted(s["classes"].items(), key=lambda kv: -kv[1]["sum_dur_s"]):
            span_s = (max(c["ends"]) - min(c["starts"])).total_seconds() if c["starts"] and c["ends"] else 0.0
            classes_out[cls_full] = {
                "count": c["count"],
                "passed": c["passed"],
                "failed": c["failed"],
                "skipped": c["skipped"],
                "sum_dur_s": round(c["sum_dur_s"], 2),
                "span_s": round(span_s, 2),
                "max_test_s": round(c["max_test_s"], 2),
                "eff_parallelism": round(c["sum_dur_s"] / span_s, 2) if span_s > 0 else 0.0,
            }

        methods_out = {}
        for m_fqn, m in sorted(s["methods"].items(), key=lambda kv: -kv[1]["sum_dur_s"]):
            methods_out[m_fqn] = {
                "count": m["count"],
                "passed": m["passed"],
                "failed": m["failed"],
                "skipped": m["skipped"],
                "sum_dur_s": round(m["sum_dur_s"], 2),
                "max_test_s": round(m["max_test_s"], 2),
            }

        out_suites[suite_name] = {
            "shard_count": len(s["shards"]),
            "max_shard_wall_s": round(s["max_shard_wall_s"], 2),
            "sum_shard_wall_s": round(sum(sh["wall_s"] for sh in s["shards"]), 2),
            "sum_test_dur_s": round(s["sum_dur_s"], 2),
            "total": s["total"],
            "passed": s["passed"],
            "failed": s["failed"],
            "skipped": s["skipped"],
            "shards": sorted(s["shards"], key=lambda x: x["label"]),
            "classes": classes_out,
            "methods": methods_out,
            "failures": s["failures"],
        }

    result = {
        "generated_at_utc": datetime.now(timezone.utc).isoformat().replace("+00:00", "Z"),
        "suites": out_suites,
    }

    if args.out:
        os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
        with open(args.out, "w", encoding="utf-8") as f:
            json.dump(result, f, indent=2)

    # Print readable report
    print("=== Mega-Suite TRX Summary ===")
    for suite_name, s in out_suites.items():
        print(
            f"\nSuite: {suite_name} | shards={s['shard_count']} | max_shard={s['max_shard_wall_s']:.1f}s "
            f"| sum_wall={s['sum_shard_wall_s']:.1f}s | total={s['total']} pass={s['passed']} "
            f"fail={s['failed']} skip={s['skipped']}"
        )
        for sh in s["shards"]:
            print(
                f"  {sh['label']}: mode={sh['nuget_mode']} wall={sh['wall_s']:.1f}s "
                f"sum_dur={sh['sum_dur_s']:.1f}s par={sh['eff_parallelism']:.2f}x "
                f"total={sh['total']} pass={sh['passed']} fail={sh['failed']} skip={sh['skipped']} rc={sh['exit_code']}"
            )
        print("  Top 10 slowest classes (by sum_dur_s):")
        for cls_full, c in list(s["classes"].items())[:10]:
            short = cls_full.split(".")[-1]
            print(
                f"    {short}: count={c['count']} sum={c['sum_dur_s']:.1f}s span={c['span_s']:.1f}s "
                f"par={c['eff_parallelism']:.2f}x fail={c['failed']}"
            )
        if s["failures"]:
            print(f"  FAILURES ({len(s['failures'])}):")
            for fl in s["failures"][:25]:
                print(f"    [{fl['shard']}] {fl['class'].split('.')[-1]}.{fl['testName']}: {fl['message']}")


def main():
    p = argparse.ArgumentParser()
    sub = p.add_subparsers(dest="cmd", required=True)

    p_plan = sub.add_parser("plan")
    p_plan.add_argument("--dotnet", required=True)
    p_plan.add_argument("--assembly", required=True)
    p_plan.add_argument("--repo-root", default=".")
    p_plan.add_argument("--suite", default="")
    p_plan.add_argument("--shards", type=int, required=True)
    p_plan.add_argument("--mode", choices=["offline", "hybrid", "stock"], default="offline")
    p_plan.add_argument("--durations", default="")
    p_plan.add_argument("--split-classes", default="")
    p_plan.add_argument("--split-display", default="")
    p_plan.add_argument("--online-classes", default="")
    p_plan.add_argument("--online-methods", default="")
    p_plan.add_argument("--node-classes", default="")
    p_plan.add_argument("--out", default="")

    p_trx = sub.add_parser("parse-trx")
    p_trx.add_argument("inputs", nargs="+")
    p_trx.add_argument("--out", default="")

    args = p.parse_args()
    if args.cmd == "plan":
        cmd_plan(args)
    elif args.cmd == "parse-trx":
        cmd_parse_trx(args)


if __name__ == "__main__":
    main()
