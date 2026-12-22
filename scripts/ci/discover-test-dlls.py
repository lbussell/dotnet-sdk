#!/usr/bin/env python3
"""Discover compiled test assembly paths under artifacts/bin for all manifest test projects."""

import argparse
import glob
import json
import os
import sys


def find_assembly(repo: str, proj_rel: str, config: str, is_windows: bool) -> dict:
    asm = os.path.splitext(os.path.basename(proj_rel))[0]
    bin_dir = os.path.join(repo, "artifacts", "bin")

    candidates = [
        os.path.join(bin_dir, "redist", config, f"{asm}.dll"),
    ]
    candidates.extend(
        sorted(glob.glob(os.path.join(bin_dir, asm, config, "net1*", f"{asm}.dll")), reverse=True)
    )
    candidates.extend(
        sorted(glob.glob(os.path.join(bin_dir, asm, config, "net1*", "*", f"{asm}.dll")), reverse=True)
    )
    candidates.extend(
        sorted(glob.glob(os.path.join(bin_dir, "Tests", asm, config, "**", f"{asm}.dll"), recursive=True), reverse=True)
    )
    candidates.extend(
        sorted(glob.glob(os.path.join(bin_dir, asm, config, "**", f"{asm}.dll"), recursive=True))
    )

    core_dll = None
    for c in candidates:
        if os.path.isfile(c):
            norm = os.path.relpath(c, repo).replace("\\", "/")
            if "/net472/" in norm or "/ref/" in norm:
                continue
            core_dll = norm
            break

    netfx_exe = None
    if is_windows:
        fx_cands = sorted(glob.glob(os.path.join(bin_dir, asm, config, "net472", f"{asm}.exe")))
        fx_cands.extend(sorted(glob.glob(os.path.join(bin_dir, asm, config, "net472", "*", f"{asm}.exe"))))
        for c in fx_cands:
            if os.path.isfile(c):
                netfx_exe = os.path.relpath(c, repo).replace("\\", "/")
                break

    return {"core": core_dll, "netfx": netfx_exe}


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo-root", default=".")
    ap.add_argument("--manifest", default="eng/ci/test-impact-manifest.json")
    ap.add_argument("--config", default="Release")
    ap.add_argument("--os", choices=["linux", "windows", "macos"], required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--strict", action="store_true")
    args = ap.parse_args()

    repo = os.path.abspath(args.repo_root)
    manifest_path = os.path.join(repo, args.manifest) if not os.path.isabs(args.manifest) else args.manifest
    with open(manifest_path, "r", encoding="utf-8") as f:
        manifest = json.load(f)

    is_windows = args.os == "windows"
    mapping = {}
    missing = []

    for proj_rel, cfg in sorted(manifest["testProjects"].items()):
        if cfg.get("optIn", False) or cfg.get("optInCategory"):
            continue
        platforms = [p.lower() for p in cfg.get("platforms", ["linux", "windows", "macos"])]
        if args.os not in platforms:
            continue
        found = find_assembly(repo, proj_rel, args.config, is_windows)
        if found["core"] or found["netfx"]:
            mapping[proj_rel] = found
        else:
            missing.append(proj_rel)

    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(mapping, f, indent=2, sort_keys=True)

    print(f"[discover-test-dlls] Mapped {len(mapping)} test projects for {args.os} ({len(missing)} missing)")
    if missing:
        for m in missing:
            print(f"  MISSING: {m}", file=sys.stderr)
        if args.strict:
            return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
