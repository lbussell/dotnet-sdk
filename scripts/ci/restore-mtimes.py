#!/usr/bin/env python3
"""Normalize or restore git tracked file mtimes for true MSBuild incremental builds."""

import argparse
import json
import os
import subprocess
import sys
import time


def git_lines(args: list[str], cwd: str) -> list[str]:
    out = subprocess.check_output(["git", *args], cwd=cwd)
    return [line.decode("utf-8", errors="surrogateescape") for line in out.split(b"\x00") if line]


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--mode", choices=["normalize", "restore"], required=True)
    ap.add_argument("--repo-root", default=".")
    ap.add_argument("--state", required=True)
    ap.add_argument("--base-epoch", type=int, default=None)
    ap.add_argument("--base-sha", default=None)
    args = ap.parse_args()

    repo = os.path.abspath(args.repo_root)
    t0 = time.perf_counter()

    if args.mode == "normalize":
        epoch = args.base_epoch if args.base_epoch is not None else int(time.time()) - 300
        base_sha = args.base_sha or subprocess.check_output(
            ["git", "rev-parse", "HEAD"], cwd=repo, text=True
        ).strip()
        tracked = git_lines(["ls-files", "-z"], repo)
        ns = epoch * 1_000_000_000
        count = 0
        for rel in tracked:
            full = os.path.join(repo, rel)
            if os.path.exists(full) and not os.path.islink(full):
                try:
                    os.utime(full, ns=(ns, ns))
                    count += 1
                except OSError:
                    pass
        os.makedirs(os.path.dirname(os.path.abspath(args.state)), exist_ok=True)
        state = {
            "base_sha": base_sha,
            "base_epoch": epoch,
            "normalized_files": count,
        }
        with open(args.state, "w", encoding="utf-8") as f:
            json.dump(state, f, indent=2)
        print(
            f"[mtime] Normalized {count} tracked files to epoch={epoch} (base_sha={base_sha[:10]}) "
            f"in {(time.perf_counter() - t0)*1000:.1f}ms"
        )
        return 0

    with open(args.state, "r", encoding="utf-8") as f:
        state = json.load(f)

    base_sha = state["base_sha"]
    epoch = int(state["base_epoch"])
    ns = epoch * 1_000_000_000

    for sample in state.get("sample_outputs", []):
        sp = os.path.join(repo, sample["path"])
        if os.path.exists(sp):
            actual_ns = os.stat(sp).st_mtime_ns
            expected_ns = int(sample["mtime_ns"])
            diff_ns = actual_ns - expected_ns
            print(f"[mtime] Sample {sample['path']}: exact_match={diff_ns == 0} (diff_ns={diff_ns})")

    changed: set[str] = set()
    try:
        subprocess.check_call(
            ["git", "cat-file", "-e", f"{base_sha}^{{commit}}"],
            cwd=repo,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        changed.update(git_lines(["diff", "--name-only", "-z", base_sha, "HEAD"], repo))
    except subprocess.CalledProcessError:
        print(f"[mtime] WARNING: base_sha {base_sha} not in local git history; falling back to HEAD~1..HEAD")
        changed.update(git_lines(["diff", "--name-only", "-z", "HEAD~1", "HEAD"], repo))

    changed.update(git_lines(["diff", "--name-only", "-z"], repo))
    changed.update(git_lines(["diff", "--cached", "--name-only", "-z"], repo))

    tracked = git_lines(["ls-files", "-z"], repo)
    now_ns = time.time_ns()
    reset_count = 0
    fresh_count = 0
    for rel in tracked:
        full = os.path.join(repo, rel)
        if not os.path.exists(full) or os.path.islink(full):
            continue
        try:
            if rel in changed:
                os.utime(full, ns=(now_ns, now_ns))
                fresh_count += 1
            else:
                os.utime(full, ns=(ns, ns))
                reset_count += 1
        except OSError:
            pass

    print(
        f"[mtime] Restored {reset_count} untouched files -> epoch={epoch}, "
        f"kept {fresh_count} changed files fresh (base={base_sha[:10]}) "
        f"in {(time.perf_counter() - t0)*1000:.1f}ms"
    )
    for p in sorted(changed)[:20]:
        print(f"  changed: {p}")
    if len(changed) > 20:
        print(f"  ... (+{len(changed) - 20} more)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
