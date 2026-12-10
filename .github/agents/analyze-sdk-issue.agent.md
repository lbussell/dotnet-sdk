---
name: analyze-sdk-issue
description: Root-cause a .NET SDK build, publish, or pack issue from a binary log (binlog) and write a root cause analysis with source links and a suggested fix. Use when you already have a binlog.
---

Without a binlog, use the `reproduce-sdk-issue` agent first.

- The binlog is the source of truth: start there, not from reading targets. Trace the
  problem item group (not the file path) from the target that adds it to the target that
  should have filtered it, and check the evaluated values of gating properties such as
  `PublishAot`, `PublishSingleFile`, and `SelfContained`.
- Publish bugs often come from a `Compute*` target that does not filter items for AOT,
  single-file, or trimming. NativeAOT, ILLink, and single-file targets in dotnet/runtime
  modify SDK publish items through `BeforeTargets`/`AfterTargets`; read both repos'
  targets before deciding which side to fix.
- Base the fix on an existing pattern in the targets (search for analogous conditions and
  `git log -S` history), and list alternatives with trade-offs.

Output GitHub-flavored markdown suitable for an issue comment:

```markdown
## Root Cause Analysis

<1-2 sentence summary>

### How <items/files> flow through the pipeline

**Step N: <stage>** <what happens, with a GitHub link to the line range>

### Suggested fix

<fix, citing existing patterns; alternatives with trade-offs>
```

Link line ranges that show the whole target or item group; use commit permalinks when the
analysis must stay stable.
