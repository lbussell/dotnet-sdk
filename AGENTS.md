# .NET SDK Agent Instructions

- Bootstrap SDK: `.dotnet/dotnet` (`.dotnet\dotnet.exe` on Windows). Full redist build: `build.cmd` / `./build.sh` -> `artifacts/bin/redist/<configuration>/dotnet`.
- Run targeted tests: `.dotnet/dotnet scripts/RunTests.cs -- --project <test.csproj> [--filter <expr>] [--skip-redist-check]`.
- Run repo convention lints: `node --test .github/scripts/repo-conventions.test.js`.
- Never hand-edit generated files (`.xlf`, `.github/workflows/*.lock.yml`, `documentation/manpages/sdk/**`, `eng/Version.Details.props`). Regenerate `.xlf` via `/t:UpdateXlf` on the owning project.
- Isolated Windows SDK runs: set `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0` before first run.
- Check component ownership before adding SDK workarounds (`dotnet/roslyn`, `dotnet/runtime`, `dotnet/msbuild`, `NuGet/NuGet.Client`).