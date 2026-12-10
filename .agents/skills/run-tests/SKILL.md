---
name: run-tests
description: >-
  Select and run dotnet/sdk tests with scripts/RunTests.cs. Use whenever you choose, run,
  or rerun local tests (a project, class, method, or completed-change validation). Never
  when the user says not to run tests yet.
license: MIT
---

# Run tests

## Choose projects

1. If changed paths match a scope's `TriggerPaths` in `test/ConditionalTests.props`, list its
   projects with `.\.dotnet\dotnet run scripts\EvaluateConditionalTestScopes.cs -- --repo-root . --list-test-projects <Scope>`.
   A `GlobalTriggerPaths` match means narrowing is unsafe; validate broadly.
2. Otherwise run the project that owns the behavior, one project per run:

| Area | Project directory under `test/` |
| --- | --- |
| CLI commands, parsing, help, workloads | `dotnet.Tests` |
| CLI utilities | `Microsoft.DotNet.Cli.Utils.Tests` |
| Build targets, NETSDK diagnostics | `Microsoft.NET.Build.Tests` |
| Build tasks | `Microsoft.NET.Build.Tasks.Tests` |
| Publish, Pack, Restore | `Microsoft.NET.{Publish,Pack,Restore}.Tests` |
| SDK resolution | `Microsoft.DotNet.MSBuildSdkResolver.Tests` |
| Containers; registry/runtime behavior | `Microsoft.NET.Build.Containers.{UnitTests,IntegrationTests}` |
| `dotnet watch` | `dotnet-watch.Tests` |
| Static Web Assets, Web, Razor, Blazor WebAssembly SDKs | `Microsoft.NET.Sdk.{StaticWebAssets,Web,Razor,BlazorWebAssembly}.Tests` |

Each directory holds `<name>.csproj`. Keep this table disjoint from `test/ConditionalTests.props`
scopes. Run the full suite (`build.cmd -test`) only when the user asks.

## Keep the SDK under test current

Building a test project does not update `artifacts/bin/redist`. After production changes,
deploy them with incremental-test (managed CLI), validate-static-web-asset-change (Static
Web Assets), or a full build before trusting results. Pass `--skip-redist-check` only for
projects that never use the redist layout, such as NetAnalyzers tests.

## Useful options

`--repeat N` reruns after one build (flake checks); `--framework <tfm>` and
`--configuration Release` pick another build; `--test-binlogs` keeps binlogs of MSBuild
invocations made by tests. If the retained TRX, binlogs, and output cannot explain a
failure, use report-ai-enablement-gap.