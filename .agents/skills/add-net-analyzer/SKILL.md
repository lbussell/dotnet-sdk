---
name: add-net-analyzer
description: >-
  Add, port, or change a CA#### code analysis rule (analyzer, code fix, tests) under
  src/Microsoft.CodeAnalysis.NetAnalyzers, including ports from dotnet/roslyn-analyzers.
  Not for NETSDK, CS/BC, IDE, or CONTAINER diagnostics.
license: MIT
---

# Add or port a CA rule

Start with `src/Microsoft.CodeAnalysis.NetAnalyzers/AGENTS.md`. Load
[authoring-patterns.md](references/authoring-patterns.md) when writing the analyzer, fixer,
or tests, and [porting-from-roslyn-analyzers.md](references/porting-from-roslyn-analyzers.md)
for ports.

- Allocate the ID with `.\.dotnet\dotnet .agents\skills\add-net-analyzer\scripts\NextDiagnosticId.cs <Category>`
  and apply the range edit it prints; exit code 1 means open PRs went unchecked.
- `<Name>CodeFixTitle` names the action, not the problem. A fix that cannot trivially
  preserve semantics suffixes its title with `(may change semantics)`.
- Never edit `AnalyzerReleases.Shipped.md`; release tooling moves rows.
- Definition of done (real-codebase false-positive triage, the dotnet/docs page):
  `src/Microsoft.CodeAnalysis.NetAnalyzers/docs/netcore-getting-started.md`.