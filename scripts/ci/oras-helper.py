#!/usr/bin/env python3
"""Parallel ORAS blob streaming download & extraction helper for Windows and macOS."""

import argparse
import concurrent.futures
import json
import os
import subprocess
import sys
import time


def fetch_blob_stream(oras: str, repo: str, digest: str, target_dir: str, out_file: str | None, long_window: int | None):
    t0 = time.perf_counter()
    zstd_cmd = ["zstd", "-dc"]
    if long_window:
        zstd_cmd.append(f"--long={long_window}")

    p_oras = subprocess.Popen(
        [oras, "blob", "fetch", f"{repo}@{digest}", "--output", "-"],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
    )
    if out_file:
        os.makedirs(os.path.dirname(os.path.abspath(out_file)), exist_ok=True)
        with open(out_file, "wb") as fout:
            p_zstd = subprocess.Popen(zstd_cmd, stdin=p_oras.stdout, stdout=fout, stderr=subprocess.PIPE)
            assert p_oras.stdout is not None
            p_oras.stdout.close()
            _, zerr = p_zstd.communicate()
            _, oerr = p_oras.communicate()
            if p_oras.returncode != 0 or p_zstd.returncode != 0:
                raise RuntimeError(
                    f"Stream failed for {digest}: oras={p_oras.returncode} ({oerr.decode(errors='ignore')}), "
                    f"zstd={p_zstd.returncode} ({zerr.decode(errors='ignore')})"
                )
        return time.perf_counter() - t0

    os.makedirs(target_dir, exist_ok=True)
    p_zstd = subprocess.Popen(zstd_cmd, stdin=p_oras.stdout, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    assert p_oras.stdout is not None
    p_oras.stdout.close()
    p_tar = subprocess.Popen(["tar", "-xpf", "-", "-C", target_dir], stdin=p_zstd.stdout, stderr=subprocess.PIPE)
    assert p_zstd.stdout is not None
    p_zstd.stdout.close()
    _, terr = p_tar.communicate()
    _, zerr = p_zstd.communicate()
    _, oerr = p_oras.communicate()
    if p_oras.returncode != 0 or p_zstd.returncode != 0 or p_tar.returncode != 0:
        raise RuntimeError(
            f"Stream-extract failed for {digest}: oras={p_oras.returncode} ({oerr.decode(errors='ignore')}), "
            f"zstd={p_zstd.returncode} ({zerr.decode(errors='ignore')}), "
            f"tar={p_tar.returncode} ({terr.decode(errors='ignore')})"
        )
    return time.perf_counter() - t0


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--oras", default="oras")
    ap.add_argument("--repo", required=True)
    ap.add_argument("--tags", nargs="+", required=True)
    ap.add_argument("--target-dir", default=".")
    ap.add_argument("--dmg-dir", default=None, help="Directory to write any .dmg.zst blobs instead of untarring")
    ap.add_argument("--skip-dmg", action="store_true", help="Skip .dmg.zst blobs (e.g. macOS test shards)")
    ap.add_argument("--long-window", type=int, default=29)
    args = ap.parse_args()

    t_all = time.perf_counter()
    jobs = []
    total_bytes = 0

    for tag in args.tags:
        raw = subprocess.check_output([args.oras, "manifest", "fetch", f"{args.repo}:{tag}"], text=True)
        manifest = json.loads(raw)
        for layer in manifest.get("layers", []):
            title = layer.get("annotations", {}).get("org.opencontainers.image.title", layer["digest"][:12])
            if args.skip_dmg and title.endswith(".dmg.zst"):
                continue
            size = int(layer.get("size", 0))
            total_bytes += size
            out_file = None
            if args.dmg_dir and title.endswith(".dmg.zst"):
                out_file = os.path.join(args.dmg_dir, title[:-4])
            jobs.append((title, layer["digest"], size, out_file))

    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, len(jobs))) as ex:
        futs = {
            ex.submit(
                fetch_blob_stream,
                args.oras,
                args.repo,
                digest,
                os.path.abspath(args.target_dir),
                out_file,
                args.long_window,
            ): (title, size)
            for title, digest, size, out_file in jobs
        }
        for fut in concurrent.futures.as_completed(futs):
            title, size = futs[fut]
            dt = fut.result()
            mb = size / (1024 * 1024)
            print(f"[oras-stream] {title}: {mb:.1f} MB in {dt:.2f}s ({mb/max(dt,0.01):.1f} MB/s)")

    dt_all = time.perf_counter() - t_all
    tot_mb = total_bytes / (1024 * 1024)
    print(f"[oras-stream] TOTAL: {tot_mb:.1f} MB across {len(jobs)} blob(s) in {dt_all:.2f}s ({tot_mb/max(dt_all,0.01):.1f} MB/s)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
