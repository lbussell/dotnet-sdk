# Tasks notes

- Resolve filesystem operands through the injected `TaskEnvironment` without changing outputs or diagnostics; audit shared helpers too.
- Share expensive task state through `TaskObjectCache` with complete keys; cached values must be concurrency-safe and need no engine disposal. No process-wide dictionaries of per-project locks.
- New NETSDK messages: run `GivenThatWeHaveErrorCodes`; it enforces code allocation and the trailing guard comment in `src/Tasks/Common/Resources/Strings.resx`.
- Shipping targets use `$(NETCoreAppMaximumVersion)` for moving latest-TFM checks, but keep fixed TFM feature cutoffs tied to the version that introduced the feature ([#18815](https://github.com/dotnet/sdk/pull/18815)).
- Do not confuse the SDK's own runtime version with the app's target framework.
- Compare `$(TargetFrameworkIdentifier)`/`$(TargetFrameworkVersion)` with MSBuild version functions; never parse TFM strings.
- Prefer supported MSBuild properties over underscore-prefixed private ones from other components ([#37139](https://github.com/dotnet/sdk/pull/37139)).
- Before renaming or reordering SDK props, targets, or task parameters, search their imports and tests.
