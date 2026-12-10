---
name: add-dotnet-aot-command
description: >-
  Add, enable, or review a dotnet CLI command in the Native AOT CLI (src/Cli/dotnet-aot):
  eligibility and managed fallback, AotSourceFiles.props/AotDependencies.props closure,
  AOT/managed parity, native tests, the dn harness, and binary size. Not for trim
  warnings alone or pure managed CLI work.
license: MIT
---

# Add or review a Native AOT CLI command

Goal: the managed CLI contract stays identical, AOT falls back before any observable effect,
and native artifacts prove it. Read `src/Cli/dotnet-aot/DESIGN.md` first, and
`src/Cli/dotnet-aot/SdkRootResolution.md` when code resolves SDK-relative paths.

## Contracts

- Link shared managed sources and resources; never copy parser, command, or resource logic
  into AOT-only code. Do not re-add sources of assemblies `dotnet-aot.csproj` already references.
- Eligibility is an allowlist: unknown options, ambiguous operands, and dynamic parser
  extensions fall back.
- Every fallback check completes before output, telemetry, file or cache mutation,
  restore/build, or process launch. If eligibility needs effectful work, split probe and
  execute or buffer output; never catch and replay after work starts.
- Preserve resolution precedence among built-ins, tools, projects, explicit and positional
  files, and shorthands.
- Prefer an existing API, then shared source, then the smallest `CLI_AOT` guard; the managed
  path must stay unchanged. Fall back locally with `CommandNotAvailableInAotException`.
- In the AOT bubble `AppContext.BaseDirectory` is the muxer root and `Assembly.Location` is
  empty: resolve SDK paths with `SdkPaths.SdkDirectory` (out-of-repo code reads the
  `Microsoft.DotNet.Sdk.Root` AppContext value first).
- Package and project references never go in `src/Cli/dotnet-aot/AotSourceFiles.props`.
- New dependencies: apply the DESIGN.md size-and-trimming contracts; check reflection,
  static state, native libraries, and size.
- dotnet-aot is a shared library inside the host process: verify native-library and
  process-global interactions on each affected OS.
- Completions: once input selects a command, fall back before output so managed providers run.
- ExternalAll resource preflight is an eligibility predicate. External-resource test layouts
  need owner assemblies and culture dirs under the versioned SDK dir, or neutral fallback
  hides bugs.

## Workflow

1. Measure managed behavior first (exit code, stdout/stderr, files, cache, child
   processes, command/file collisions); do not infer it from code.
2. Search `test/dotnet-aot.Tests` for exclusion asserts before enabling a command.
3. Diff both preprocessor views of every edited shared file and rerun its managed tests.
4. Tests must observe which path ran; mutate the eligibility predicate and confirm the test fails.
5. After closure changes, clean and rebuild `src/Cli/dotnet-aot/dotnet-aot.csproj` and
   `test/dotnet-aot.Tests/dotnet-aot.Tests.csproj`; stale intermediates hide missing includes.
6. Managed or in-process tests are not native evidence. Build redist, then run
   `test/dotnet-aot.Tests/run-aot-tests.ps1 -Trx` on each affected OS; required `dn`
   integration tests must not be skipped. ILC can report trim warnings Roslyn missed; use the
   dotnet-aot-compat skill from dotnet/skills.
7. Parity: `src/Cli/dn/run-dn.ps1 -Command "<args>" -Mode Compare`, adding
   `-Layout Separated` for SDK-relative paths. Compare diffs output only; check exit code and
   side effects yourself. Run redist muxers outside the checkout, because `global.json`
   sdk paths select the bootstrap `.dotnet`.

## Review and report

Flag fallback after any effect, copied managed logic, unknown inputs handled in AOT,
flat-layout SDK-root claims, and claims without matching native evidence. Report supported
and unsupported shapes, the commit point, new dependency roots, checks actually run (with
skip counts), parity results, and the native library size delta with its largest rooted
dependencies.