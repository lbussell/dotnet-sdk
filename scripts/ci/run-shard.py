#!/usr/bin/env python3
"""Cross-platform test shard executor for unified GitHub Actions PR validation.

Executes either:
  - A specific shard id from PlanTestShards.cs JSON (--shard-id shard-01), OR
  - All in-place runs from PlanTestShards.cs JSON (--in-place).

Runs tests directly via `dotnet exec <dll>` (or `<exe>` for net472 on Windows) inside an
isolated test execution directory outside `.git`, with clean environment hygiene, warm/offline
NuGet caches, TRX parsing, and machine-readable JSON summaries.
"""

import argparse
import json
import os
import platform
import shlex
import shutil
import subprocess
import sys
import time
import xml.etree.ElementTree as ET
from collections import defaultdict


# Pure unit test assemblies + suites proven 100% offline-clean with no external feed calls
PURE_OFFLINE_ASSEMBLIES = {
    "Microsoft.CodeAnalysis.NetAnalyzers.UnitTests",
    "Microsoft.NET.Build.Containers.UnitTests",
    "Microsoft.DotNet.Cli.CoreUtils.Tests",
    "Microsoft.DotNet.Cli.Resources.Generator.Tests",
    "Microsoft.DotNet.Cli.Utils.Tests",
    "Microsoft.DotNet.MSBuildSdkResolver.Tests",
    "Microsoft.Win32.Msi.Tests",
    "ArgumentForwarding.Tests",
    "System.CommandLine.StaticCompletions.Tests",
}


def parse_dur(s: str) -> float:
    if not s:
        return 0.0
    parts = s.split(":")
    return int(parts[0]) * 3600 + int(parts[1]) * 60 + float(parts[2])


def parse_trx(trx_path: str) -> dict:
    info = {
        "total": 0,
        "passed": 0,
        "failed": 0,
        "skipped": 0,
        "failures": [],
        "class_durations": {},
    }
    if not os.path.isfile(trx_path):
        return info
    root = ET.parse(trx_path).getroot()
    ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
    c = root.find(".//t:Counters", ns)
    if c is not None:
        info["total"] = int(c.attrib.get("total", "0"))
        info["passed"] = int(c.attrib.get("passed", "0"))
        info["failed"] = int(c.attrib.get("failed", "0"))
        info["skipped"] = int(c.attrib.get("notExecuted", "0"))

    defs = {}
    for ut in root.findall(".//t:UnitTest", ns):
        tm = ut.find("t:TestMethod", ns)
        if tm is not None:
            defs[ut.attrib.get("id")] = tm.attrib.get("className", "").split(",")[0].split(".")[-1]

    by_cls = defaultdict(float)
    for r in root.findall(".//t:UnitTestResult", ns):
        name = r.attrib.get("testName", "")
        outcome = r.attrib.get("outcome", "")
        cls = defs.get(r.attrib.get("testId"), "Unknown")
        by_cls[cls] += parse_dur(r.attrib.get("duration", ""))
        if outcome == "Failed":
            msg_el = r.find(".//t:Message", ns)
            msg = (msg_el.text or "").strip().replace("\n", " ")[:300] if msg_el is not None else ""
            info["failures"].append({"class": cls, "test": name, "message": msg})

    info["class_durations"] = {k: round(v, 2) for k, v in sorted(by_cls.items(), key=lambda x: -x[1])[:15]}
    return info


def prepare_nuget_config(
    exec_dir: str,
    test_nuget_dir: str | None,
    template_dir: str,
    offline: bool,
    fallback_source: str | None = None,
) -> None:
    if offline and test_nuget_dir and os.path.isdir(test_nuget_dir):
        extra_src = f'    <add key="ro-fallback" value="{fallback_source}" />\n' if fallback_source and os.path.isdir(fallback_source) else ""
        cfg = (
            '<?xml version="1.0" encoding="utf-8"?>\n'
            "<configuration>\n"
            "  <packageSources>\n"
            "    <clear />\n"
            f'    <add key="frozen-test-cache" value="{test_nuget_dir}" />\n'
            f"{extra_src}"
            f'    <add key="testpackages" value="{os.path.join(exec_dir, "Testpackages")}" />\n'
            "  </packageSources>\n"
            "</configuration>\n"
        )
        with open(os.path.join(exec_dir, "NuGet.config"), "w", encoding="utf-8") as f:
            f.write(cfg)
        return

    hybrid = os.path.join(template_dir, "NuGet.hybrid.config")
    if os.path.isfile(hybrid):
        with open(hybrid, "r", encoding="utf-8") as f:
            text = f.read()
        lines = [ln for ln in text.splitlines() if 'key="frozen-test-cache"' not in ln]
        out = "\n".join(lines).replace("__TEST_EXEC_DIR__", exec_dir) + "\n"
        if fallback_source and os.path.isdir(fallback_source):
            out = out.replace(
                "<clear />",
                f'<clear />\n    <add key="ro-fallback" value="{fallback_source}" />',
                1,
            )
        with open(os.path.join(exec_dir, "NuGet.config"), "w", encoding="utf-8") as f:
            f.write(out)


def build_clean_env(
    os_name: str,
    dotnet_root: str,
    exec_dir: str,
    test_nuget_dir: str | None,
    desktop_msbuild: str | None,
) -> dict[str, str]:
    if os_name == "linux":
        home = os.path.join(exec_dir, ".home")
        os.makedirs(home, exist_ok=True)
        env = {
            "HOME": home,
            "USER": "ubuntu",
            "PATH": f"{dotnet_root}:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin",
            "DOTNET_ROOT": dotnet_root,
            "DOTNET_INSTALL_DIR": dotnet_root,
            "DOTNET_CLI_HOME": os.path.join(exec_dir, ".dotnet"),
            "DOTNET_SDK_TEST_EXECUTION_DIRECTORY": exec_dir,
            "DOTNET_SDK_TEST_ASSETS_DIRECTORY": os.path.join(exec_dir, "TestAssets"),
            "DOTNET_SDK_TEST_REPO_TEMPLATE_PACKAGES": os.path.join(exec_dir, "template_feed"),
            "DOTNET_SDK_TEST_TEMPLATE_SAMPLES_DIR": os.path.join(exec_dir, "TemplateSamples"),
            "VSTEST_ARTIFACTS_BASE_DIRECTORY": os.path.join(exec_dir, "vstest-artifacts"),
            "DOTNET_MULTILEVEL_LOOKUP": "0",
            "DOTNET_ADD_GLOBAL_TOOLS_TO_PATH": "0",
            "DOTNET_SYSTEM_NET_SECURITY_NOREVOCATIONCHECKBYDEFAULT": "true",
            "NUGET_ENABLE_EXPERIMENTAL_HTTP_RETRY": "true",
            "NUGET_EXPERIMENTAL_MAX_NETWORK_TRY_COUNT": "6",
            "NUGET_EXPERIMENTAL_NETWORK_RETRY_DELAY_MILLISECONDS": "1000",
        }
        if test_nuget_dir:
            env["NUGET_PACKAGES"] = test_nuget_dir
        return env

    env = os.environ.copy()
    for leak in (
        "GITHUB_ACTIONS",
        "CI",
        "DOTNET_NOLOGO",
        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE",
        "DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR",
        "MSBUILDSDKRESOLVER_FOLDER",
        "DOTNET_CLI_TELEMETRY_OPTOUT",
    ):
        env.pop(leak, None)
    sep = ";" if os_name == "windows" else ":"
    env["PATH"] = f"{dotnet_root}{sep}{env.get('PATH', '')}"
    env["DOTNET_ROOT"] = dotnet_root
    env["DOTNET_INSTALL_DIR"] = dotnet_root
    env["DOTNET_CLI_HOME"] = os.path.join(exec_dir, ".dotnet")
    env["DOTNET_SDK_TEST_EXECUTION_DIRECTORY"] = exec_dir
    env["DOTNET_SDK_TEST_ASSETS_DIRECTORY"] = os.path.join(exec_dir, "TestAssets")
    env["DOTNET_SDK_TEST_REPO_TEMPLATE_PACKAGES"] = os.path.join(exec_dir, "template_feed")
    env["DOTNET_SDK_TEST_TEMPLATE_SAMPLES_DIR"] = os.path.join(exec_dir, "TemplateSamples")
    env["DOTNET_MULTILEVEL_LOOKUP"] = "0"
    env["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "0"
    env["DOTNET_SYSTEM_NET_SECURITY_NOREVOCATIONCHECKBYDEFAULT"] = "true"
    env["NUGET_ENABLE_EXPERIMENTAL_HTTP_RETRY"] = "true"
    env["NUGET_EXPERIMENTAL_MAX_NETWORK_TRY_COUNT"] = "6"
    env["NUGET_EXPERIMENTAL_NETWORK_RETRY_DELAY_MILLISECONDS"] = "1000"
    if test_nuget_dir:
        env["NUGET_PACKAGES"] = test_nuget_dir
    if desktop_msbuild:
        env["DOTNET_SDK_TEST_MSBUILD_PATH"] = desktop_msbuild
        for cfg_cand in ("Release", "Debug"):
            res_dir = os.path.join(os.path.dirname(os.path.dirname(os.path.dirname(dotnet_root))), "Microsoft.DotNet.MSBuildSdkResolver", cfg_cand, "net472")
            if os.path.isdir(res_dir):
                env["DOTNET_SDK_TEST_MSBUILDSDKRESOLVER_FOLDER"] = res_dir
                break
    return env


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--plan-json", required=True)
    ap.add_argument("--test-dlls-json", required=True)
    ap.add_argument("--base-root", required=True, help="Root containing artifacts/bin")
    ap.add_argument("--dotnet-root", required=True, help="Path to built redist dotnet root")
    ap.add_argument("--test-exec-template", required=True)
    ap.add_argument("--test-exec-dir", required=True)
    ap.add_argument("--test-nuget-dir", default=None)
    ap.add_argument("--fallback-nuget-source", default=None, help="Optional read-only local NuGet source (e.g. macOS RO APFS DMG)")
    ap.add_argument("--results-dir", required=True)
    ap.add_argument("--summary-out", required=True)
    ap.add_argument("--shard-id", default=None)
    ap.add_argument("--in-place", action="store_true")
    ap.add_argument("--run-netfx", action="store_true", help="Run net472 native exe when available")
    ap.add_argument("--desktop-msbuild", default=None, help="Path to VS Desktop MSBuild.exe for TestFullMSBuild=true")
    ap.add_argument("--skip-archive-tests", action="store_true")
    ap.add_argument("--non-root-user", default=None, help="Linux non-root user (e.g. ubuntu) to exec tests as")
    ap.add_argument("--offline-only", action="store_true", help="Force offline NuGet.config for all runs")
    ap.add_argument("--assembly-timeout", type=int, default=360, help="Per-assembly timeout in seconds (default: 360)")
    args = ap.parse_args()

    os_name = {"Linux": "linux", "Windows": "windows", "Darwin": "macos"}[platform.system()]
    with open(args.plan_json, "r", encoding="utf-8") as f:
        plan = json.load(f)
    with open(args.test_dlls_json, "r", encoding="utf-8") as f:
        dlls = json.load(f)

    runs = []
    if args.shard_id:
        for s in plan.get("matrix", {}).get("include", []):
            if s.get("id") == args.shard_id:
                runs = s.get("runs", [])
                break
        if not runs:
            print(f"[run-shard] Shard '{args.shard_id}' not found in plan!", file=sys.stderr)
            return 1
    elif args.in_place:
        if plan.get("matrix", {}).get("include"):
            for s in plan["matrix"]["include"]:
                runs.extend(s.get("runs", []))
        else:
            for proj in plan.get("eligibleProjects", []):
                asm = os.path.splitext(os.path.basename(proj))[0]
                runs.append({"project": proj, "assemblyName": asm, "label": asm, "filter": None})
    else:
        print("[run-shard] Specify --shard-id or --in-place", file=sys.stderr)
        return 1

    t_all = time.perf_counter()
    exec_dir = os.path.abspath(args.test_exec_dir)
    results_dir = os.path.abspath(args.results_dir)
    shutil.rmtree(exec_dir, ignore_errors=True)
    shutil.rmtree(results_dir, ignore_errors=True)
    os.makedirs(os.path.join(exec_dir, ".dotnet"), exist_ok=True)
    os.makedirs(os.path.join(exec_dir, ".home"), exist_ok=True)
    os.makedirs(os.path.join(exec_dir, ".nuget"), exist_ok=True)
    os.makedirs(os.path.join(exec_dir, "vstest-artifacts"), exist_ok=True)
    os.makedirs(results_dir, exist_ok=True)
    if os_name == "linux":
        os.chmod(os.path.join(exec_dir, "vstest-artifacts"), 0o700)

    if os.path.isdir(args.test_exec_template):
        shutil.copytree(args.test_exec_template, exec_dir, dirs_exist_ok=True, symlinks=True)

    # Overlay fresh $(TestLayoutDir) outputs (Container/{packaging,ProjectFiles,package} & testpackages)
    # built during incremental MSBuild or carried in pr-delta.tar.zst
    base_root_abs = os.path.abspath(args.base_root)
    for cfg_cand in ("Release", "Debug"):
        testing_dir = os.path.join(base_root_abs, "artifacts", "tmp", cfg_cand, "testing")
        if os.path.isdir(testing_dir):
            c_dir = os.path.join(testing_dir, "Container")
            if os.path.isdir(c_dir):
                shutil.copytree(c_dir, os.path.join(exec_dir, "Container"), dirs_exist_ok=True)
            tp_dir = os.path.join(testing_dir, "testpackages")
            if os.path.isdir(tp_dir):
                shutil.copytree(tp_dir, os.path.join(exec_dir, "Testpackages"), dirs_exist_ok=True)
            break

    dotnet_root = os.path.abspath(args.dotnet_root)
    for gj_path in (
        os.path.join(exec_dir, "global.json"),
        os.path.join(base_root_abs, "artifacts", "bin", "global.json"),
    ):
        if os.path.isdir(os.path.dirname(gj_path)):
            with open(gj_path, "w", encoding="utf-8") as f:
                json.dump({"sdk": {"paths": [dotnet_root + os.sep]}}, f)

    if args.test_nuget_dir and os.path.isdir(args.test_nuget_dir):
        pkg_link = os.path.join(exec_dir, ".nuget", "packages")
        if not os.path.exists(pkg_link):
            try:
                os.symlink(os.path.abspath(args.test_nuget_dir), pkg_link)
            except OSError:
                pass

    if os_name == "linux" and args.non_root_user:
        subprocess.check_call(["chown", "-R", f"{args.non_root_user}:{args.non_root_user}", exec_dir, results_dir])

    dotnet_exe = os.path.join(dotnet_root, "dotnet.exe" if os_name == "windows" else "dotnet")
    base_root = os.path.abspath(args.base_root)

    warm_env = build_clean_env(os_name, dotnet_root, exec_dir, args.test_nuget_dir, args.desktop_msbuild)
    subprocess.run(
        [dotnet_exe, "new", "--debug:ephemeral-hive"],
        env=warm_env,
        cwd=exec_dir,
        stdout=subprocess.DEVNULL,
        stderr=subprocess.DEVNULL,
    )

    summary = {
        "shard_id": args.shard_id or "in-place",
        "os": os_name,
        "full_framework": bool(args.desktop_msbuild or args.run_netfx),
        "total": 0,
        "passed": 0,
        "failed": 0,
        "skipped": 0,
        "wall_s": 0.0,
        "runs": [],
        "failures": [],
    }
    overall_rc = 0

    for idx, run in enumerate(runs):
        proj = run["project"]
        asm = run.get("assemblyName") or os.path.splitext(os.path.basename(proj))[0]
        label = run.get("label", asm)
        flt = run.get("filter") or ""

        if args.skip_archive_tests and asm == "EndToEnd.Tests":
            excl = "FullyQualifiedName!~EndToEnd.Tests.GivenSdkArchives."
            flt = f"({flt})&{excl}" if flt else excl

        entry = dlls.get(proj)
        if not entry:
            print(f"[run-shard] ERROR: No pre-built assembly mapped for {proj}", file=sys.stderr)
            overall_rc = 1
            summary["failures"].append({"class": asm, "test": "<missing-dll>", "message": f"No DLL mapped for {proj}"})
            continue

        use_netfx = args.run_netfx and entry.get("netfx")
        if use_netfx:
            target_path = os.path.join(base_root, entry["netfx"])
            cmd = [target_path]
        elif entry.get("core"):
            target_path = os.path.join(base_root, entry["core"])
            cmd = [dotnet_exe, "exec", target_path]
        else:
            print(f"[run-shard] Skipping {proj} (no matching TFM binary for mode)", file=sys.stderr)
            continue

        if not os.path.isfile(target_path):
            print(f"[run-shard] ERROR: Binary not found at {target_path}", file=sys.stderr)
            overall_rc = 1
            summary["failures"].append({"class": asm, "test": "<missing-file>", "message": target_path})
            continue

        use_offline = args.offline_only or (asm in PURE_OFFLINE_ASSEMBLIES)
        prepare_nuget_config(exec_dir, args.test_nuget_dir, args.test_exec_template, offline=use_offline, fallback_source=args.fallback_nuget_source)

        trx_name = f"run-{idx:02d}-{asm}.trx"
        trx_path = os.path.join(results_dir, trx_name)
        cmd.extend(["--report-trx", "--report-trx-filename", trx_name, "--results-directory", results_dir, "--ignore-exit-code", "8"])
        if flt:
            cmd.extend(["--filter", flt])

        env = build_clean_env(os_name, dotnet_root, exec_dir, args.test_nuget_dir, args.desktop_msbuild)
        t0 = time.perf_counter()
        print(f"\n=== [{idx+1}/{len(runs)}] {asm} ({label}) | offline={use_offline} | netfx={bool(use_netfx)} ===", flush=True)

        timed_out = False
        try:
            if os_name == "linux" and args.non_root_user:
                script_path = os.path.join(results_dir, f"exec-{idx:02d}.sh")
                with open(script_path, "w", encoding="utf-8", newline="\n") as sf:
                    sf.write("#!/usr/bin/env bash\nset -uo pipefail\n")
                    sf.write("exec env -i \\\n")
                    for k, v in env.items():
                        sf.write(f"  {k}={shlex.quote(v)} \\\n")
                    sf.write("  " + " ".join(shlex.quote(a) for a in cmd) + "\n")
                os.chmod(script_path, 0o755)
                proc = subprocess.run(
                    ["su", "-s", "/bin/bash", args.non_root_user, "-c", script_path],
                    cwd=exec_dir,
                    timeout=args.assembly_timeout,
                )
            else:
                proc = subprocess.run(cmd, env=env, cwd=exec_dir, timeout=args.assembly_timeout)
            rc = proc.returncode
        except subprocess.TimeoutExpired:
            timed_out = True
            rc = 124
            print(f"  TIMEOUT after {args.assembly_timeout}s in {asm} ({label})", file=sys.stderr, flush=True)

        dt = time.perf_counter() - t0
        trx_info = parse_trx(trx_path)
        if timed_out:
            trx_info["failed"] += 1
            trx_info["failures"].append({"class": asm, "test": "<timeout>", "message": f"Exceeded {args.assembly_timeout}s timeout"})
        if rc != 0:
            overall_rc = rc

        summary["total"] += trx_info["total"]
        summary["passed"] += trx_info["passed"]
        summary["failed"] += trx_info["failed"]
        summary["skipped"] += trx_info["skipped"]
        summary["failures"].extend(trx_info["failures"])
        summary["runs"].append({
            "project": proj,
            "assembly": asm,
            "label": label,
            "wall_s": round(dt, 2),
            "exit_code": rc,
            "total": trx_info["total"],
            "passed": trx_info["passed"],
            "failed": trx_info["failed"],
            "skipped": trx_info["skipped"],
            "top_classes": trx_info["class_durations"],
        })
        print(
            f"  -> exit={rc} wall={dt:.1f}s total={trx_info['total']} "
            f"passed={trx_info['passed']} failed={trx_info['failed']} skipped={trx_info['skipped']}"
        )
        for fl in trx_info["failures"][:10]:
            print(f"  FAIL {fl['class']}.{fl['test']}: {fl['message']}")

    summary["wall_s"] = round(time.perf_counter() - t_all, 2)
    os.makedirs(os.path.dirname(os.path.abspath(args.summary_out)), exist_ok=True)
    with open(args.summary_out, "w", encoding="utf-8") as f:
        json.dump(summary, f, indent=2)

    print(
        f"\n[run-shard] DONE shard={summary['shard_id']} wall={summary['wall_s']}s "
        f"total={summary['total']} passed={summary['passed']} failed={summary['failed']} skipped={summary['skipped']} rc={overall_rc}"
    )
    return overall_rc


if __name__ == "__main__":
    sys.exit(main())
