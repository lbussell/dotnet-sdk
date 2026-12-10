# NetAnalyzers notes

- Adding or porting a CA rule: use the `add-net-analyzer` skill. Allocate IDs with `.agents/skills/add-net-analyzer/scripts/NextDiagnosticId.cs`, which also checks branches and open PRs.
- Help-page existence is never verified (the generator runs offline); confirm a new rule's learn.microsoft.com page manually.
- Return pooled collections on every path; prefer `using var x = Pooled*.GetInstance();`.
- If you run `/t:UpdateXlf` manually, target the resx-owning project, not `build.cmd` (MSB4057).
