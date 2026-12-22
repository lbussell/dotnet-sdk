#!/usr/bin/env python3
"""Stage Helix-equivalent TestExecutionDirectoryFiles + hybrid/offline NuGet configs."""

import argparse
import os
import shutil
import sys


HYBRID_NUGET = """<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="testpackages" value="__TEST_EXEC_DIR__/Testpackages" />
    <add key="dotnet-public" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json" />
    <add key="dotnet12" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet12/nuget/v3/index.json" />
    <add key="dotnet12-transport" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet12-transport/nuget/v3/index.json" />
    <add key="dotnet11" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet11/nuget/v3/index.json" />
    <add key="dotnet11-transport" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet11-transport/nuget/v3/index.json" />
    <add key="dotnet10" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet10/nuget/v3/index.json" />
    <add key="dotnet9" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet9/nuget/v3/index.json" />
    <add key="dotnet8" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet8/nuget/v3/index.json" />
    <add key="dotnet8-workloads" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet8-workloads/nuget/v3/index.json" />
    <add key="dotnet7" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet7/nuget/v3/index.json" />
    <add key="dotnet6" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet6/nuget/v3/index.json" />
    <add key="dotnet-tools" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-tools/nuget/v3/index.json" />
    <add key="test-tools" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/test-tools/nuget/v3/index.json" />
  </packageSources>
</configuration>
"""


def copy_if_exists(src: str, dst: str) -> None:
    if os.path.isdir(src):
        shutil.copytree(src, dst, dirs_exist_ok=True, symlinks=True)
    elif os.path.isfile(src):
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copy2(src, dst)


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--repo-root", default=".")
    ap.add_argument("--config", default="Release")
    ap.add_argument("--out", required=True)
    args = ap.parse_args()

    repo = os.path.abspath(args.repo_root)
    out = os.path.abspath(args.out)
    shutil.rmtree(out, ignore_errors=True)
    os.makedirs(os.path.join(out, "Testpackages"), exist_ok=True)

    dirs_to_copy = [
        ("test/TestAssets", "TestAssets"),
        ("template_feed", "template_feed"),
        ("documentation/TemplateEngine/Samples", "TemplateSamples"),
        (f"artifacts/tmp/{args.config}/testing/testpackages", "Testpackages"),
        (f"artifacts/tmp/{args.config}/testing/Container", "Container"),
        ("test/Microsoft.NET.Build.Tasks.Tests/LockFiles", "LockFiles"),
    ]
    for src_rel, dst_rel in dirs_to_copy:
        copy_if_exists(os.path.join(repo, src_rel), os.path.join(out, dst_rel))

    files_to_copy = [
        (f"artifacts/tmp/{args.config}/testing/global.json", "global.json"),
        ("test/Common/Empty.props", "Directory.Build.props"),
        ("test/Common/Empty.targets", "Directory.Build.targets"),
        ("test/Common/.editorconfig", ".editorconfig"),
        ("testAsset.props", "testAsset.props"),
        ("eng/Versions.props", "eng/Versions.props"),
        ("eng/Version.Details.props", "eng/Version.Details.props"),
        ("eng/ManualVersions.props", "eng/ManualVersions.props"),
        ("scripts/EvaluateConditionalTestScopes.cs", "scripts/EvaluateConditionalTestScopes.cs"),
        ("test/ConditionalTests.targets", "test/ConditionalTests.targets"),
        ("src/Layout/redist/targets/BundledTemplates.targets", "Layout/BundledTemplates.targets"),
        ("src/Layout/redist/targets/BundledManifests.targets", "Layout/BundledManifests.targets"),
        ("src/Layout/redist/targets/GenerateLayout.targets", "Layout/GenerateLayout.targets"),
        ("src/Layout/redist/targets/GenerateBundledVersions.targets", "Layout/GenerateBundledVersions.targets"),
        ("src/Layout/redist/targets/GenerateInstallerLayout.targets", "Layout/GenerateInstallerLayout.targets"),
        ("src/Layout/redist/targets/GenerateMSIs.targets", "Layout/GenerateMSIs.targets"),
        ("src/Layout/redist/msbuild-entitlements.plist", "Layout/msbuild-entitlements.plist"),
        ("src/Layout/redist/roslyn-entitlements.plist", "Layout/roslyn-entitlements.plist"),
        ("src/Layout/redist/dnx", "Layout/dnx"),
        ("src/Layout/redist/dnx.cmd", "Layout/dnx.cmd"),
        ("src/Workloads/Manifests/Directory.Build.targets", "Layout/Workloads/Manifests/Directory.Build.targets"),
        ("src/Workloads/Manifests/manifest-packages.csproj", "Layout/Workloads/Manifests/manifest-packages.csproj"),
    ]
    for src_rel, dst_rel in files_to_copy:
        copy_if_exists(os.path.join(repo, src_rel), os.path.join(out, dst_rel))

    with open(os.path.join(out, "NuGet.hybrid.config"), "w", encoding="utf-8", newline="\n") as f:
        f.write(HYBRID_NUGET)

    print(f"[stage-test-exec-files] Staged TestExecutionDirectoryFiles -> {out}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
