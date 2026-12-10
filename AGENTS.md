# Agent Instructions

`dotnet/sdk` builds the `dotnet` CLI and the SDK's MSBuild tasks, targets, templates,
and resolvers. Rules that can be checked are checked by code; this file holds only what
the checks cannot catch.

## Build and test

- `build.cmd` (Windows) or `./build.sh` restores the bootstrap SDK into `.dotnet/` and
  lays down the SDK under test at `artifacts/bin/redist/<Configuration>/dotnet`. Product
  tests exercise that layout, so make sure it contains your change before trusting them.
- Build one project with `build.cmd -projects <path-to-csproj>` (no `-restore`/`-build`).
- Run tests with `.\.dotnet\dotnet scripts\RunTests.cs -- --project <csproj> [--filter <expr>]`
  (see `--help`). It keeps the TRX and binlog; hand-written `dotnet test` can silently run
  nothing.
- Before finishing, run `pwsh eng/policy/Test-RepoPolicy.ps1 -BaseRef <base-commit>`; CI enforces it.

## Judgment the checks cannot make

- Find the component that owns a behavior before changing it. Runtime, Roslyn, MSBuild,
  NuGet.Client, and the VS project system own their behavior; do not work around them
  here, and do not infer ownership from a diagnostic ID.
- Study the closest existing implementation and its tests first. Mirror the change in
  sibling implementations, template variants, and shared test assets when they exist.
- CLI options and help, MSBuild properties, items, targets and task parameters, NETSDK
  diagnostics, templates, layout contents, and `PublicAPI` files are public contracts.
  Call out any intended user-visible change in your handoff.
- Edit the source, not the output: `.resx` not `.xlf` (a local build regenerates the
  `.xlf`), dotnet/docs not `documentation/manpages`, the gh-aw `.md` not the `.lock.yml`,
  Arcade not `eng/common`.
- Keep changes focused: do not reformat untouched code or run repo-wide `dotnet format`.
- With a temporary `DOTNET_CLI_HOME`, set `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=0` before the
  first `dotnet` call, or first-run setup edits the Windows user PATH.
- When you fix a recurring agent mistake, add a check in `eng/policy`, a test, or an
  analyzer rather than more prose.

Area notes live in the nearest `AGENTS.md`; procedures live in `.agents/skills`.
