# Agent skills

The `skill-format` check in `eng/policy/Test-RepoPolicy.ps1` validates layout and frontmatter.

- `description` is all an agent sees before loading: say what the skill does and when to use it.
- Document only repo-specific facts not derivable from code; put deterministic steps in `scripts/`.