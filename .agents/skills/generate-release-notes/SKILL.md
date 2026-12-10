---
name: generate-release-notes
description: Draft .NET SDK release notes for the user-visible changes between a base (previous release) and a head branch, with community contributor thanks. Use when asked to create or draft SDK release notes.
---

1. List the PRs in the range: `git log --first-parent --oneline <base>..<head>` (PRs land as
   merge commits carrying `(#N)`). Drop localization-only, dependency-flow
   (`dotnet-maestro[bot]`), backflow, and infra- or test-only PRs.
2. For each PR read the title, body, labels, linked issues, and
   `gh api repos/dotnet/sdk/pulls/<n> --jq .author_association`.
3. Keep only user-visible changes: CLI behavior and options, analyzers, MSBuild
   properties, items and targets, templates.
4. Sections: CLI command improvements (one `###` per `dotnet` command), Code analyzers
   (table: ID linked to docs, description, PR), New .NET SDK capabilities (MSBuild, with
   XML examples), Other changes, Community contributors.
5. Each entry: what changed, why it matters, a usage example, and links to the PR and to
   any spec under `documentation/specs`.
6. Thank authors whose association is not `MEMBER` or `OWNER` inline in their entry, and
   list all such authors in the range alphabetically under Community contributors,
   excluding bots (`*[bot]`, Copilot).
7. Title it `# .NET SDK in .NET <version> - Release Notes`, add an intro and a table of
   contents, and end with a link to What's new in .NET <version>. Published SDK release
   notes live in dotnet/core, so ask the user where to save the file.
