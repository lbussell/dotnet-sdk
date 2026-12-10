---
name: update-docs
description: >-
  Keep agent and contributor guidance true after a change. Use at the end of tasks that
  change behavior, move files, or establish a rule, to fix AGENTS.md files, skills, agents,
  documentation, help snapshots, and .xlf files.
license: MIT
---

# Update docs

- Fix or delete any `AGENTS.md`, skill, `.github/agents/*.agent.md`, or `documentation/`
  statement your change made false; prefer deleting stale prose to appending.
- A new rule becomes a check (`eng/policy/Test-RepoPolicy.ps1`, a test, or an analyzer).
  Write prose only for judgment a check cannot make: one line in the nearest `AGENTS.md`
  for area rules, or in a skill for procedures.
- `*.agent.md` files hold role and boundaries only; link skills instead of copying them.
- Changed help or completion output: review and commit the updated `*.verified.txt`
  snapshots. Changed `.resx`: commit the `.xlf` files the build regenerated.