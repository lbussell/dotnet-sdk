#!/usr/bin/env bash
# PrepareOfflineTestNuGet.sh
# Maintainable helper for baking, packing, unpacking, and configuring a frozen
# offline NuGet package cache for dotnet/sdk integration test suites.
#
# Subcommands:
#   init-test-root  Configure artifacts/tmp/<Config>/testing (global.json, props, NuGet.config)
#   capture         Harvest external NuGet packages from global cache + isolated test caches
#   merge           Merge multiple captured package directories into one deduplicated cache
#   pack            Compress frozen cache into a .tar.zst archive with size/package telemetry
#   unpack          Restore a .tar.zst archive into target cache directory with timing telemetry

set -euo pipefail

usage() {
  cat <<'EOF'
Usage: PrepareOfflineTestNuGet.sh <subcommand> [options]

Subcommands:
  init-test-root
      --repo-root <dir>          Repository root (default: $PWD)
      --config <Debug|Release>   Build configuration (default: Debug)
      --mode <offline|hybrid|stock>
                                 NuGet.config mode (default: offline)
      --cache-dir <dir>          Frozen NuGet package store (default: <repo>/artifacts/.nuget/packages)
      --test-packages-dir <dir>  Local testpackages directory (default: <repo>/artifacts/tmp/<config>/testing/testpackages)
      --props-file <file>        Directory.Build.props template (default: test/Common/Empty.props)
      --targets-file <file>      Directory.Build.targets template (default: test/Common/Empty.targets)
      --preserve-testing         Do not wipe existing test directories inside artifacts/tmp/<config>/testing

  capture
      --repo-root <dir>          Repository root (default: $PWD)
      --config <Debug|Release>   Build configuration (default: Debug)
      --global-packages <dir>    Primary NuGet global packages folder (default: <repo>/artifacts/.nuget/packages)
      --test-root <dir>          Test execution directory to scan for isolated NuGet caches
                                 (default: <repo>/artifacts/tmp/<config>/testing)
      --out-dir <dir>            Destination directory for captured packages (required)

  merge
      --dest-dir <dir>           Merged destination directory (required)
      <src-dir> [<src-dir> ...]  One or more captured directories to merge

  pack
      --src-dir <dir>            Source frozen package directory (required)
      --archive <path.tar.zst>   Output .tar.zst archive path (required)
      --level <1..19>            Zstd compression level (default: 3)

  unpack
      --archive <path.tar.zst>   Input .tar.zst archive path (required)
      --dest-dir <dir>           Destination directory (required)
EOF
}

if [ $# -lt 1 ]; then
  usage >&2
  exit 1
fi

subcommand="$1"
shift

cmd_init_test_root() {
  local repo_root="$PWD"
  local config="Debug"
  local mode="offline"
  local cache_dir=""
  local test_packages_dir=""
  local props_file=""
  local targets_file=""
  local preserve_testing="false"

  while [ $# -gt 0 ]; do
    case "$1" in
      --repo-root) repo_root="$2"; shift 2 ;;
      --config) config="$2"; shift 2 ;;
      --mode) mode="$2"; shift 2 ;;
      --cache-dir) cache_dir="$2"; shift 2 ;;
      --test-packages-dir) test_packages_dir="$2"; shift 2 ;;
      --props-file) props_file="$2"; shift 2 ;;
      --targets-file) targets_file="$2"; shift 2 ;;
      --preserve-testing) preserve_testing="true"; shift ;;
      *) echo "Unknown option for init-test-root: $1" >&2; exit 1 ;;
    esac
  done

  repo_root="$(cd "$repo_root" && pwd)"
  local test_root="$repo_root/artifacts/tmp/$config/testing"
  local redist_dotnet="$repo_root/artifacts/bin/redist/$config/dotnet"
  [ -n "$cache_dir" ] || cache_dir="$repo_root/artifacts/.nuget/packages"
  [ -n "$test_packages_dir" ] || test_packages_dir="$test_root/testpackages"
  [ -n "$props_file" ] || props_file="$repo_root/test/Common/Empty.props"
  [ -n "$targets_file" ] || targets_file="$repo_root/test/Common/Empty.targets"

  if [ ! -d "$redist_dotnet" ]; then
    echo "ERROR: Redist SDK not found at $redist_dotnet" >&2
    exit 1
  fi

  # Preserve testpackages if it lives inside test_root and we are wiping test_root
  local saved_test_packages=""
  if [ "$preserve_testing" != "true" ]; then
    if [ -d "$test_packages_dir" ] && [[ "$test_packages_dir" == "$test_root"* ]]; then
      saved_test_packages="$(mktemp -d)"
      mv "$test_packages_dir" "$saved_test_packages/testpackages"
    fi
    rm -rf "$test_root"
  fi

  mkdir -p "$test_root" "$cache_dir" "$repo_root/artifacts/bin"
  rm -rf "$repo_root/artifacts/.nuget/NuGetFallbackFolder"

  if [ -n "$saved_test_packages" ]; then
    mkdir -p "$(dirname "$test_packages_dir")"
    mv "$saved_test_packages/testpackages" "$test_packages_dir"
    rmdir "$saved_test_packages"
  fi

  # Write global.json in both artifacts/bin and test_root pointing to this workspace's redist SDK
  for gj in "$repo_root/artifacts/bin/global.json" "$test_root/global.json"; do
    cat > "$gj" <<EOF
{
  "sdk": {
    "paths": [
      "$redist_dotnet"
    ]
  }
}
EOF
  done

  cp "$props_file" "$test_root/Directory.Build.props"
  cp "$targets_file" "$test_root/Directory.Build.targets"
  cp "$repo_root/test/Common/.editorconfig" "$test_root/.editorconfig"

  python3 - "$mode" "$repo_root/NuGet.config" "$test_root/NuGet.config" "$cache_dir" "$test_packages_dir" <<'PY'
import os, sys, xml.etree.ElementTree as ET

mode, stock_cfg, out_cfg, cache_dir, test_pkgs_dir = sys.argv[1:6]
has_test_pkgs = os.path.isdir(test_pkgs_dir)

# Same internal/transport feeds removed by test/HelixTasks/PrepareHelixNuGetConfig.cs
remove_sources = {
    "dotnet6-transport", "dotnet6-internal-transport",
    "dotnet7-transport", "dotnet7-internal-transport",
    "dotnet8-transport", "dotnet8-internal-transport",
    "dotnet9-transport", "dotnet9-internal-transport",
    "dotnet10-transport", "dotnet10-internal-transport",
    "richnav", "vs-impl",
    "dotnet-libraries-transport", "dotnet-tools-transport",
    "dotnet-libraries", "dotnet-eng",
    "dotnet-under-test", "testpackages",
}

if mode == "offline":
    root = ET.Element("configuration")
    sources = ET.SubElement(root, "packageSources")
    ET.SubElement(sources, "clear")
    ET.SubElement(sources, "add", key="frozen-test-cache", value=cache_dir)
    if has_test_pkgs:
        ET.SubElement(sources, "add", key="testpackages", value=test_pkgs_dir)
    mapping = ET.SubElement(root, "packageSourceMapping")
    ET.SubElement(mapping, "clear")
    ET.indent(root, space="  ")
    ET.ElementTree(root).write(out_cfg, encoding="utf-8", xml_declaration=True)
elif mode in ("hybrid", "stock"):
    tree = ET.parse(stock_cfg)
    root = tree.getroot()
    sources = root.find("packageSources")
    if sources is None:
        sources = ET.SubElement(root, "packageSources")

    existing = list(sources)
    sources.clear()
    ET.SubElement(sources, "clear")
    if mode == "hybrid":
        ET.SubElement(sources, "add", key="frozen-test-cache", value=cache_dir)
    if has_test_pkgs:
        ET.SubElement(sources, "add", key="testpackages", value=test_pkgs_dir)

    for el in existing:
        if el.tag == "clear":
            continue
        key = el.attrib.get("key", "")
        if key.lower() in remove_sources:
            continue
        sources.append(el)

    # Clear packageSourceMapping so local frozen-test-cache/testpackages can serve all packages
    for psm in list(root.findall("packageSourceMapping")):
        root.remove(psm)
    mapping = ET.SubElement(root, "packageSourceMapping")
    ET.SubElement(mapping, "clear")

    ET.indent(root, space="  ")
    tree.write(out_cfg, encoding="utf-8", xml_declaration=True)
else:
    raise SystemExit(f"Unsupported mode: {mode}")
PY

  echo "[init-test-root] mode=$mode test_root=$test_root cache_dir=$cache_dir test_packages=$( [ -d "$test_packages_dir" ] && echo present || echo absent )"
}

cmd_capture() {
  local repo_root="$PWD"
  local config="Debug"
  local global_packages=""
  local test_root=""
  local out_dir=""

  while [ $# -gt 0 ]; do
    case "$1" in
      --repo-root) repo_root="$2"; shift 2 ;;
      --config) config="$2"; shift 2 ;;
      --global-packages) global_packages="$2"; shift 2 ;;
      --test-root) test_root="$2"; shift 2 ;;
      --out-dir) out_dir="$2"; shift 2 ;;
      *) echo "Unknown option for capture: $1" >&2; exit 1 ;;
    esac
  done

  if [ -z "$out_dir" ]; then
    echo "ERROR: --out-dir is required for capture" >&2
    exit 1
  fi

  repo_root="$(cd "$repo_root" && pwd)"
  [ -n "$global_packages" ] || global_packages="$repo_root/artifacts/.nuget/packages"
  [ -n "$test_root" ] || test_root="$repo_root/artifacts/tmp/$config/testing"
  mkdir -p "$out_dir"

  python3 - "$global_packages" "$test_root" "$out_dir" <<'PY'
import json, os, shutil, sys
from pathlib import Path

global_pkgs = Path(sys.argv[1]).resolve()
test_root = Path(sys.argv[2]).resolve()
out_dir = Path(sys.argv[3]).resolve()

# Discover all package-version directories containing .nupkg.metadata (both global & isolated caches)
search_roots = []
if global_pkgs.is_dir():
    search_roots.append(("global", global_pkgs))
if test_root.is_dir():
    search_roots.append(("isolated", test_root))

captured = {}
skipped_local = set()
isolated_added = 0

def copy_pkg_dir(src_ver_dir: Path, dst_ver_dir: Path):
    if dst_ver_dir.exists():
        # If destination already has a .nupkg, keep existing copy
        if any(dst_ver_dir.glob("*.nupkg")):
            return False
        shutil.rmtree(dst_ver_dir)
    dst_ver_dir.parent.mkdir(parents=True, exist_ok=True)
    shutil.copytree(
        src_ver_dir,
        dst_ver_dir,
        symlinks=False,
        ignore=shutil.ignore_patterns("*.tmp", "*.lock", ".lock*"),
    )
    return True

for kind, root in search_roots:
    for dirpath, dirnames, filenames in os.walk(root):
        if ".nupkg.metadata" not in filenames:
            continue
        # Don't descend into package internals once we hit a package-version root
        dirnames[:] = []
        ver_dir = Path(dirpath)
        pkg_dir = ver_dir.parent
        pkg_id = pkg_dir.name.lower()
        pkg_ver = ver_dir.name.lower()

        # Verify at least one .nupkg exists (required for local v3 feed restores)
        if not any(f.endswith(".nupkg") for f in filenames):
            continue

        meta_path = ver_dir / ".nupkg.metadata"
        source = ""
        try:
            with open(meta_path, "r", encoding="utf-8") as f:
                meta = json.load(f)
            source = str(meta.get("source", "") or "")
        except Exception:
            source = ""

        # Skip ephemeral packages packed by tests under test_root so they never contaminate the cache
        source_norm = source.replace("\\", "/")
        test_root_norm = str(test_root).replace("\\", "/")
        if source_norm.startswith(test_root_norm) or "/TestPackages/" in source_norm or "/testpackages" in source_norm.lower():
            skipped_local.add(f"{pkg_id}/{pkg_ver}")
            continue

        # Accept online sources or already-restored global packages (which may come from frozen cache)
        is_online = source.startswith("http://") or source.startswith("https://")
        is_from_frozen = "frozen-test-cache" in source_norm or str(global_pkgs).replace("\\", "/") in source_norm
        if not (is_online or is_from_frozen or kind == "global"):
            skipped_local.add(f"{pkg_id}/{pkg_ver} ({source})")
            continue

        key = (pkg_id, pkg_ver)
        dst_ver_dir = out_dir / pkg_id / pkg_ver
        if key not in captured:
            copied = copy_pkg_dir(ver_dir, dst_ver_dir)
            captured[key] = kind
            if copied and kind == "isolated":
                isolated_added += 1

unique_ids = {k[0] for k in captured}
total_bytes = 0
per_pkg_bytes = {}
for dirpath, _, filenames in os.walk(out_dir):
    for fn in filenames:
        fp = os.path.join(dirpath, fn)
        try:
            sz = os.path.getsize(fp)
        except OSError:
            continue
        total_bytes += sz
        rel = os.path.relpath(fp, out_dir)
        top = rel.split(os.sep, 1)[0]
        per_pkg_bytes[top] = per_pkg_bytes.get(top, 0) + sz

print(f"[capture] unique_packages={len(unique_ids)} package_versions={len(captured)} isolated_added={isolated_added} skipped_local={len(skipped_local)} total_size={total_bytes/1024/1024:.1f} MB")
if skipped_local:
    sample = sorted(skipped_local)[:15]
    print(f"[capture] Skipped ephemeral/local packages ({len(skipped_local)}): {', '.join(sample)}")
print("[capture] Top 15 largest packages:")
for pkg, sz in sorted(per_pkg_bytes.items(), key=lambda x: -x[1])[:15]:
    print(f"  {sz/1024/1024:7.1f} MB  {pkg}")
PY
}

cmd_merge() {
  local dest_dir=""
  local sources=()

  while [ $# -gt 0 ]; do
    case "$1" in
      --dest-dir) dest_dir="$2"; shift 2 ;;
      *) sources+=("$1"); shift ;;
    esac
  done

  if [ -z "$dest_dir" ] || [ ${#sources[@]} -eq 0 ]; then
    echo "ERROR: merge requires --dest-dir <dir> and at least one <src-dir>" >&2
    exit 1
  fi

  mkdir -p "$dest_dir"
  python3 - "$dest_dir" "${sources[@]}" <<'PY'
import os, shutil, sys
from pathlib import Path

dest = Path(sys.argv[1]).resolve()
srcs = [Path(s).resolve() for s in sys.argv[2:]]

added = 0
already = 0
for src in srcs:
    if not src.is_dir():
        continue
    for pkg_dir in src.iterdir():
        if not pkg_dir.is_dir():
            continue
        for ver_dir in pkg_dir.iterdir():
            if not ver_dir.is_dir():
                continue
            dst_ver = dest / pkg_dir.name.lower() / ver_dir.name.lower()
            if dst_ver.exists():
                already += 1
                continue
            dst_ver.parent.mkdir(parents=True, exist_ok=True)
            shutil.copytree(ver_dir, dst_ver, symlinks=False)
            added += 1

pkgs = [d for d in dest.iterdir() if d.is_dir()]
vers = sum(1 for p in pkgs for v in p.iterdir() if v.is_dir())
total_bytes = sum(
    os.path.getsize(os.path.join(dp, fn))
    for dp, _, fns in os.walk(dest)
    for fn in fns
)
print(f"[merge] sources={len(srcs)} added={added} deduped={already} total_packages={len(pkgs)} total_versions={vers} total_size={total_bytes/1024/1024:.1f} MB")
PY
}

cmd_pack() {
  local src_dir=""
  local archive=""
  local level="3"

  while [ $# -gt 0 ]; do
    case "$1" in
      --src-dir) src_dir="$2"; shift 2 ;;
      --archive) archive="$2"; shift 2 ;;
      --level) level="$2"; shift 2 ;;
      *) echo "Unknown option for pack: $1" >&2; exit 1 ;;
    esac
  done

  if [ -z "$src_dir" ] || [ -z "$archive" ]; then
    echo "ERROR: pack requires --src-dir and --archive" >&2
    exit 1
  fi

  mkdir -p "$(dirname "$archive")"
  local start_ms end_ms elapsed_ms
  start_ms=$(date +%s%3N)

  local raw_bytes pkg_count ver_count
  raw_bytes=$(du -sb "$src_dir" | awk '{print $1}')
  pkg_count=$(find "$src_dir" -mindepth 1 -maxdepth 1 -type d | wc -l)
  ver_count=$(find "$src_dir" -mindepth 2 -maxdepth 2 -type d | wc -l)

  tar -C "$src_dir" -cf - . | zstd -T0 "-${level}" -q -f -o "$archive"

  end_ms=$(date +%s%3N)
  elapsed_ms=$((end_ms - start_ms))
  local zst_bytes
  zst_bytes=$(stat -c%s "$archive")

  python3 - "$pkg_count" "$ver_count" "$raw_bytes" "$zst_bytes" "$elapsed_ms" "$archive" <<'PY'
import sys
pkgs, vers, raw, zst, ms, path = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]), int(sys.argv[5]), sys.argv[6]
ratio = (zst / raw * 100.0) if raw > 0 else 0.0
print(f"[pack] archive={path} packages={pkgs} versions={vers} raw={raw/1024/1024:.1f} MB zst={zst/1024/1024:.1f} MB ({ratio:.1f}%) elapsed={ms/1000:.2f}s")
PY
}

cmd_unpack() {
  local archive=""
  local dest_dir=""

  while [ $# -gt 0 ]; do
    case "$1" in
      --archive) archive="$2"; shift 2 ;;
      --dest-dir) dest_dir="$2"; shift 2 ;;
      *) echo "Unknown option for unpack: $1" >&2; exit 1 ;;
    esac
  done

  if [ -z "$archive" ] || [ -z "$dest_dir" ]; then
    echo "ERROR: unpack requires --archive and --dest-dir" >&2
    exit 1
  fi

  mkdir -p "$dest_dir"
  local start_ms end_ms elapsed_ms
  start_ms=$(date +%s%3N)
  zstd -d -T0 -q -c "$archive" | tar -C "$dest_dir" -xf -
  end_ms=$(date +%s%3N)
  elapsed_ms=$((end_ms - start_ms))

  local pkg_count ver_count raw_bytes
  pkg_count=$(find "$dest_dir" -mindepth 1 -maxdepth 1 -type d | wc -l)
  ver_count=$(find "$dest_dir" -mindepth 2 -maxdepth 2 -type d | wc -l)
  raw_bytes=$(du -sb "$dest_dir" | awk '{print $1}')
  python3 - "$pkg_count" "$ver_count" "$raw_bytes" "$elapsed_ms" "$dest_dir" <<'PY'
import sys
pkgs, vers, raw, ms, dest = int(sys.argv[1]), int(sys.argv[2]), int(sys.argv[3]), int(sys.argv[4]), sys.argv[5]
print(f"[unpack] dest={dest} packages={pkgs} versions={vers} size={raw/1024/1024:.1f} MB elapsed={ms/1000:.2f}s")
PY
}

case "$subcommand" in
  init-test-root) cmd_init_test_root "$@" ;;
  capture)        cmd_capture "$@" ;;
  merge)          cmd_merge "$@" ;;
  pack)           cmd_pack "$@" ;;
  unpack)         cmd_unpack "$@" ;;
  -h|--help)      usage ;;
  *) echo "Unknown subcommand: $subcommand" >&2; usage >&2; exit 1 ;;
esac
