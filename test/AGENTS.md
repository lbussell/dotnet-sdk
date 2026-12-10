# Test notes

- Tests that run the SDK or in-process MSBuild derive from `SdkTest`; get locations from `SdkTestContext.Current`, never hardcoded or by walking up directories.
- In test code the TFM is `ToolsetInfo.CurrentTargetFramework`; in test assets it is `$(CurrentTargetFramework)`.
- Prefer `TestProject` and existing assets; add XML edits or new assets only when helpers cannot express the scenario.
- Each test must exercise the code path it claims to cover; hard-code expected values, never compute them with the code under test.
- Assert exceptions with `Assert.ThrowsExactly` or `.Should().Throw<T>()`, not try/catch with a forced failure.
- No arbitrary short timeouts; never weaken assertions to tolerate nondeterminism.
- Give each data-row case a distinct asset identifier so reruns pass.
- Raise `MSTestParallelizeScope` only after a shared-state audit, and justify the scope in a csproj comment.
- Parallel-safety fixes: remove shared state first (`WithEnvironmentVariable`, distinct asset identifier), then `[ResourceLock]`, and `[DoNotParallelize]` last with a comment saying why a lock cannot cover it.
- Path, asset, or Helix-payload changes: validate in a simulated Helix layout (`documentation/project-docs/repro-helix-failure.md`).
- A whole-project local run does not replace the full `build.cmd -test` suite for broad changes.
