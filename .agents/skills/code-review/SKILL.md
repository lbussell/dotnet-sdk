---
name: code-review
description: "Review a dotnet/sdk pull request or local diff and report only problems: bugs, broken contracts, missing regression tests. Use when asked to review a PR, a branch, or uncommitted changes. No style nits or praise."
---

# Code review

Report only problems with a concrete mechanism, a file and line, and evidence. No style,
praise, or optional suggestions. Judge the change against the root `AGENTS.md` and the
nearest area `AGENTS.md` of each changed path. Do not flag what
`pwsh eng/policy/Test-RepoPolicy.ps1`, the build (warnings are errors), or analyzers
already catch.

## Get the changes

- PR: the number or URL the user gave, or the open PR for the current branch
  (`gh pr view`). Prefer checking out the branch with `gh pr checkout` so you can read
  surrounding code; ask first, and tell the user before stashing uncommitted work. Do not
  repeat existing review comments.
- Local: `git diff`, `--staged`, `HEAD`, or `<merge-base>...HEAD`; ask if unclear.

Read whole changed files: target order, metadata flow, and invariants live outside the hunk.

## Assess

1. From the code alone, decide what changed, why, whether this is the right mechanism
   (could an existing SDK mechanism do it), and what can break. Only then read the
   description and linked issues, as unverified claims; do not soften a finding because
   the description sounds reasonable.
2. Review hardest where users feel it: CLI, MSBuild tasks and targets, templates, Static
   Web Assets and Web SDKs, version and dependency flow.
3. When new code reimplements an existing SDK component, compare both (accepted input,
   ordering, normalization, defaults) and cite both. When it writes something another
   component reads, check that the reader agrees, including order and defaults.
4. Keep probing after the first pass: other config shapes, offline or authenticated feeds,
   empty, malformed, or duplicate input, cross-platform paths, scale, alternate spellings
   and casing of one input (`-c Debug` vs `-p:Configuration=Debug`, `True` vs `true`),
   multi-TFM and mixed-TFM solutions, design-time builds, and later commands (`run`,
   `test`, `publish`, `workload update`).
5. For pack or publish changes compare per-platform output before and after. Check that
   the change needs no simultaneous merge in another repo, respects the minimum MSBuild
   version, and targets the right servicing branch.

## Tests

- For each behavior change, find the test that fails without it; many tests can still
  miss the necessary one. Require it for bug fixes and behavior changes, not for docs,
  renames, or behavior-preserving refactors.
- Target and metadata changes need integration tests through build, pack, publish, or
  restore; a task unit test does not cover cross-target risk. Template changes need
  approval tests for each option or language combination the code treats differently.
- A new snapshot, approval, or baseline only proves the output changed. Look for a
  behavioral assertion, and confirm a large baseline diff is intended.

## What to flag, in priority order

1. Missing regression tests.
2. MSBuild semantics: lost item metadata, absolute vs relative vs package-root paths,
   untraced target-order changes.
3. CLI contracts: help and arity, errors that do not say what to do, user strings outside `.resx`.
4. Template parity and option combinations.
5. String order where semantic version order is needed; servicing, source-build, backflow.
6. Shared state across parallel tasks, MSBuild node assumptions, missing cancellation or
   cleanup, quadratic algorithms on large graphs.
7. Duplicate asset or endpoint identity; path comparisons that ignore the OS.
8. Refactors that change contracts (throw becomes default, removed validation or override,
   `SingleOrDefault` becomes `FirstOrDefault`); undisposed `IDisposable`s.
9. Workarounds without an issue link; comments the code no longer matches; agent or
   contributor docs the change makes wrong.
10. Whitespace-only edits in files the PR otherwise does not need; unintended `.xlf`
    translation resets in merge PRs.

Moved or extracted code is new code: diff old against new for removed overrides,
validation, metadata, and target order, and label existing defects "pre-existing". When a
type or target is removed, check every caller. Never assert that an API is missing or
deprecated from memory; verify it or mark Low confidence. Do not demand abstractions
without a second use case.

## Report

Present a numbered list, most important first. For each: ❌ error (bug, security, broken
contract or invariant, missing regression test for a behavior change) or ⚠️ warning;
confidence High/Medium/Low (Low only when genuinely unsure, never to hedge a verified
problem); what you verified and what you did not; file and line. Convention findings are
warnings unless they break behavior, a contract, data exposure, or test validity.
Formatting is never an error. Then ask which findings to post; never post on your own.
Local review stops here.

## Post (PR review only)

- Create a pending review, add one `LINE` or `FILE` comment (side `RIGHT`) per selected
  finding, and submit as `COMMENT`. Use `APPROVE` or `REQUEST_CHANGES` only when asked.
  Before approving with comments, check `gh pr view <n> --json autoMergeRequest`; if
  auto-merge is on, warn that the PR may merge before the author reads the comments and
  offer `COMMENT` instead. If nothing was selected, post nothing.
- Under a human account, add a visible note (for example `> [!NOTE]`) that the content is
  AI-generated.
- One problem per comment, with the exact location and how you verified it. Suggested code
  must compile and match the file's style. For a repeated problem, comment once and list
  the other locations. When unsure, escalate to a human rather than approve: a wrong
  "looks good" costs more than an unnecessary escalation.
