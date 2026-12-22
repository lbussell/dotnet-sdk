#!/usr/bin/env python3
"""Generate base binary manifest and pack minimal PR delta tar.zst for fast fan-out."""

import argparse
import hashlib
import json
import os
import shutil
import subprocess
import sys
import tempfile
import time


def should_skip_dir(rel_dir: str, config: str) -> bool:
    norm = rel_dir.replace("\\", "/")
    if norm in (
        f"redist/{config}/dotnet-installer",
        f"redist/{config}/12.0.100-dev",
    ):
        return True
    if norm.startswith(f"redist/{config}/net"):
        return True
    return False


def sha256_file(path: str) -> str:
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def walk_bin(bin_root: str, config: str):
    for dp, dirs, files in os.walk(bin_root):
        rel_dp = os.path.relpath(dp, bin_root).replace("\\", "/")
        if rel_dp == ".":
            rel_dp = ""
        kept = []
        for d in sorted(dirs):
            cand = f"{rel_dp}/{d}" if rel_dp else d
            if not should_skip_dir(cand, config):
                kept.append(d)
        dirs[:] = kept
        for fn in sorted(files):
            full = os.path.join(dp, fn)
            rel = f"artifacts/bin/{rel_dp}/{fn}" if rel_dp else f"artifacts/bin/{fn}"
            yield full, rel


def mode_manifest(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    repo = os.path.abspath(args.repo_root)
    bin_root = os.path.join(repo, "artifacts", "bin")
    manifest = {}
    total_bytes = 0
    for full, rel in walk_bin(bin_root, args.config):
        st = os.lstat(full)
        if os.path.islink(full):
            manifest[rel] = [0, st.st_mtime_ns, "SYMLINK:" + os.readlink(full)]
        else:
            total_bytes += st.st_size
            digest = sha256_file(full) if args.hash else ""
            manifest[rel] = [st.st_size, st.st_mtime_ns, digest]

    gj = os.path.join(repo, "artifacts", "tmp", args.config, "testing", "global.json")
    if os.path.isfile(gj):
        st = os.stat(gj)
        manifest[f"artifacts/tmp/{args.config}/testing/global.json"] = [
            st.st_size,
            st.st_mtime_ns,
            sha256_file(gj) if args.hash else "",
        ]

    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(manifest, f)

    print(
        f"[delta] Recorded manifest: {len(manifest)} files "
        f"({total_bytes/1024/1024:.1f} MB) in {time.perf_counter() - t0:.2f}s"
    )
    return 0


def mode_pack(args: argparse.Namespace) -> int:
    t0 = time.perf_counter()
    repo = os.path.abspath(args.repo_root)
    bin_root = os.path.join(repo, "artifacts", "bin")

    with open(args.manifest, "r", encoding="utf-8") as f:
        base_manifest: dict = json.load(f)

    changed_rels: list[str] = []
    changed_bytes = 0
    scanned = 0

    def check_file(full: str, rel: str):
        nonlocal scanned, changed_bytes
        scanned += 1
        st = os.lstat(full)
        prev = base_manifest.get(rel)
        if os.path.islink(full):
            cur_link = "SYMLINK:" + os.readlink(full)
            if prev is None or prev[2] != cur_link:
                changed_rels.append(rel)
            return

        if prev is not None and prev[0] == st.st_size and prev[1] == st.st_mtime_ns:
            return

        if prev is not None and prev[0] == st.st_size and prev[2] and not prev[2].startswith("SYMLINK:"):
            if sha256_file(full) == prev[2]:
                return

        changed_rels.append(rel)
        changed_bytes += st.st_size

    for full, rel in walk_bin(bin_root, args.config):
        check_file(full, rel)

    # Also carry any changed $(TestLayoutDir) Container/ or testpackages/ outputs in pr-delta
    for sub in ("Container", "testpackages"):
        sub_root = os.path.join(repo, "artifacts", "tmp", args.config, "testing", sub)
        if os.path.isdir(sub_root):
            for dp, _, files in os.walk(sub_root):
                for fn in sorted(files):
                    full = os.path.join(dp, fn)
                    rel = os.path.relpath(full, repo).replace("\\", "/")
                    check_file(full, rel)

    extra_staged = []
    for spec in args.extra_file or []:
        if "=" in spec:
            src, dst_rel = spec.split("=", 1)
        else:
            src = spec
            dst_rel = os.path.basename(spec)
        extra_staged.append((os.path.abspath(src), dst_rel))

    t_scan = time.perf_counter() - t0
    t_pack0 = time.perf_counter()

    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with tempfile.TemporaryDirectory() as tmpdir:
        filelist_path = os.path.join(tmpdir, "files.txt")
        with open(filelist_path, "w", encoding="utf-8", newline="\n") as fl:
            for r in changed_rels:
                fl.write(r + "\n")

        meta_dir = os.path.join(repo, ".delta-meta")
        if extra_staged:
            os.makedirs(meta_dir, exist_ok=True)
            with open(filelist_path, "a", encoding="utf-8", newline="\n") as fl:
                for src, dst_rel in extra_staged:
                    dst = os.path.join(meta_dir, dst_rel)
                    os.makedirs(os.path.dirname(dst), exist_ok=True)
                    shutil.copy2(src, dst)
                    fl.write(f".delta-meta/{dst_rel}\n")

        try:
            tar_cmd = ["tar", "--format=pax", "-cf", "-", "-C", repo, "-T", filelist_path]
            zstd_cmd = ["zstd", "-T0", "-3", "-f", "-o", os.path.abspath(args.out)]
            env = os.environ.copy()
            env["COPYFILE_DISABLE"] = "1"
            p_tar = subprocess.Popen(tar_cmd, stdout=subprocess.PIPE, env=env)
            p_zstd = subprocess.Popen(zstd_cmd, stdin=p_tar.stdout, env=env)
            assert p_tar.stdout is not None
            p_tar.stdout.close()
            rc_z = p_zstd.wait()
            rc_t = p_tar.wait()
            if rc_t != 0 or rc_z != 0:
                print(f"[delta] ERROR: tar rc={rc_t}, zstd rc={rc_z}", file=sys.stderr)
                return 1
        finally:
            if os.path.isdir(meta_dir):
                shutil.rmtree(meta_dir, ignore_errors=True)

    out_mb = os.path.getsize(args.out) / (1024 * 1024)
    print(
        f"[delta] Scanned {scanned} files in {t_scan:.2f}s -> {len(changed_rels)} changed "
        f"({changed_bytes/1024/1024:.2f} MB raw -> {out_mb:.2f} MB .tar.zst) "
        f"packed in {time.perf_counter() - t_pack0:.2f}s"
    )
    return 0


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--mode", choices=["manifest", "pack"], required=True)
    ap.add_argument("--repo-root", default=".")
    ap.add_argument("--config", default="Release")
    ap.add_argument("--manifest", default=None)
    ap.add_argument("--out", required=True)
    ap.add_argument("--hash", action="store_true")
    ap.add_argument("--extra-file", action="append", default=[])
    args = ap.parse_args()
    return mode_manifest(args) if args.mode == "manifest" else mode_pack(args)


if __name__ == "__main__":
    sys.exit(main())
