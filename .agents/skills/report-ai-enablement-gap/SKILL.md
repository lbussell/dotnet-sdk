---
name: report-ai-enablement-gap
description: >-
  Report missing test or diagnostic support that blocks verification or failure
  investigation: missing test hooks, inaccessible runtime state, missing build or CI
  artifacts, or output that cannot explain a failure.
license: MIT
---

# Report an AI-enablement gap

- Do not build the missing infrastructure unless the task requires it; drop temporary
  diagnostics from the final change.
- In the handoff, state the signal you needed, what was missing, any workaround, and the
  evidence (file, command, or log). Link a matching issue, or draft one for the
  `Area-AIEngineering` label. File issues only when asked.