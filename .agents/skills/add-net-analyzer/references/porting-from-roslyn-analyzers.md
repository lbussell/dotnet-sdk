# Porting from dotnet/roslyn-analyzers

`$NA` is `src/Microsoft.CodeAnalysis.NetAnalyzers`; upstream paths are prefixed `roslyn-analyzers/`.

- Read upstream source at `ref=main` or the PR merge SHA; the default branch `archive` has no `src/`.
- `roslyn-analyzers/src/NetAnalyzers/{Core,CSharp,VisualBasic}/` maps to
  `$NA/src/Microsoft.CodeAnalysis{,.CSharp,.VisualBasic}.NetAnalyzers/`,
  `roslyn-analyzers/src/NetAnalyzers/UnitTests/` to `$NA/tests/Microsoft.CodeAnalysis.NetAnalyzers.UnitTests/`,
  and `roslyn-analyzers/src/{Utilities,Test.Utilities}/` to `$NA/{src/Utilities,tests/Test.Utilities}/`.
  The layout below each root is unchanged.
- `roslyn-analyzers/src/Utilities.UnitTests/` did not migrate; ported Utilities changes have no test home.
- The upstream rule ID is probably taken; re-allocate it and rename every occurrence.
- Upstream tests are xUnit; convert them to MSTest. xUnit `TheoryData<...>` maps to the
  `Test.Utilities.TheoryData<...>` shim, usable with `[DynamicData]`.