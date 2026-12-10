---
name: incremental-test
description: >-
  Deploy rebuilt SDK assemblies into the existing redist layout without a full build, then
  run dotnet.Tests against them. Use after editing CLI or SDK source covered by dotnet.Tests.
---

# Incremental test

1. Build each changed project: `build.cmd -projects <csproj>`.
2. Copy `artifacts\bin\<Project>\Debug\<tfm>\<Assembly>.dll` (and changed
   `<culture>\*.resources.dll`) over the same file in
   `artifacts\bin\redist\Debug\dotnet\sdk\<version>\`. Only overwrite files already there;
   new or moved assemblies need a full build.
3. Run `test/dotnet.Tests/dotnet.Tests.csproj` with `scripts\RunTests.cs` and a filter.