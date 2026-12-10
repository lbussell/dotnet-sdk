---
name: validate-static-web-asset-change
description: Patch a built SDK with Static Web Assets task or target changes and validate them on an isolated sample project. Use after changing src/StaticWebAssetsSdk.
---

1. Build `src/StaticWebAssetsSdk/Tasks` (output under
   artifacts/bin/*/Sdks/Microsoft.NET.Sdk.StaticWebAssets/tasks/*) and copy what changed
   into `<dotnet-root>/sdk/<version>/Sdks/Microsoft.NET.Sdk.StaticWebAssets/`: the tasks
   DLL to `tasks/<tfm>/`, `Targets/**` to `targets/`, `Sdk/**` to `Sdk/`. Patch the redist
   SDK; it has no workload packs, so for Blazor WebAssembly samples install an SDK into
   artifacts/test-sdk with dotnet-install and patch that instead.
2. Isolate the sample folder from the repo: an empty `Directory.Build.targets`, a
   `Directory.Build.props` setting `ManagePackageVersionsCentrally` to `false`, a
   `NuGet.config` that clears sources and adds nuget.org, and a `global.json` pinning the
   patched SDK (`version` from `dotnet --list-sdks`, `paths` set to its absolute root,
   `rollForward: disable`, `allowPrerelease: true`). Running the redist `dotnet` alone
   does not select its SDK, because the repo `global.json` redirects to `.dotnet`.
3. `dotnet new` the project there and build or publish with `-bl`. Confirm
   `dotnet --version` and the task assembly path in the binlog, then check the assets,
   endpoints, and manifests.
