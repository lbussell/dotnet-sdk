# Resolvers notes

- Validate resolver changes in both hosts: net472 (Visual Studio, `MSBuild.exe`) and .NET MSBuild.
- hostfxr P/Invoke signatures are a runtime contract: keep them back-compatible and coordinate changes with dotnet/runtime.
- Resolver tests keep the working directory and mock SDK roots outside the repo; an ancestor `global.json` or `sdk.paths` leaks in, and an empty `global.json` behaves differently from none.
