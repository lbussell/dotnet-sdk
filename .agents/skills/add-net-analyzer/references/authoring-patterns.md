# Analyzer and code fix patterns

## Analyzer

- Look up types with `WellKnownTypeProvider` (names in `src/Microsoft.CodeAnalysis.NetAnalyzers/src/Utilities/Compiler/WellKnownTypeNames.cs`),
  not `Compilation.GetTypeByMetadataName`. Pass a `DiagnosticCategory` constant, not a string.
- Compare symbols with `SymbolEqualityComparer.Default`, never `ToDisplayString()` or `Name`
  (RS1024 is suppressed here).
- Map arguments with `GetArgumentForParameterAtIndex`, never `Arguments[i]`: `IOperation`
  orders arguments syntactically in C# and by parameter in VB.
- Prefer symbol-start/end actions to compilation-end; compilation-end diagnostics never
  appear live in the IDE.
- New `.editorconfig` options: reuse existing names and document them in `src/Microsoft.CodeAnalysis.NetAnalyzers/docs/analyzer-configuration.md`.

## Code fix

- Report every bad shape; register a fix only for shapes it can rewrite. A fix that leaves
  the document unchanged is a no-op lightbulb.
- Share one eligibility helper between analyzer and fixer. Error-recovery binding does not
  guarantee argument count or shape, and `Debug.Assert` is not validation.
- Offer a fix when it usually yields valid code; imperfect edge cases are acceptable.
- `equivalenceKey` is a `nameof`, not a string literal.
- `BatchFixer` merges text diffs and drops every edit of a fix whose diff is nested in,
  overlaps, or inserts at the same position as another; cleanup can widen a diff beyond
  your edit. When diagnostics can nest or collide, derive from
  `SyntaxEditorBasedCodeFixProvider`.
- Chained `SeparatedSyntaxList.Remove(node)` silently no-ops after the first call; `RemoveAt`
  by descending index.

## Tests

- With a fixer, write every test as a code-fix test, including no-fix cases for each
  context where the rewrite would be invalid, a trivia case, and the negatives you designed.
- Cover nested (`Add(x, Add(y, z))`), named or reordered argument, and
  match-inside-another-expression shapes.
- One scenario and one language per test method; use data rows only for pure permutations.
- An `Expected '1' iterations but found '2'` failure is a real fix-all bug. A passing
  multi-diagnostic test proves nothing until `NumberOfFixAllIterations = 2` makes it fail.
  Line-ending mismatches in test literals mimic fix-all failures; read the message.