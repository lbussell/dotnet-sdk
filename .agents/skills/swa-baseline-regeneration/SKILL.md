---
name: swa-baseline-regeneration
description: 'Regenerate Static Web Assets baseline JSON after an intended build output change, when a test fails with "the generated manifest should match the expected baseline".'
---

Baselines are embedded in the test assembly. Regenerate, then rerun without the variable
(`RunTests.cs` rebuilds the test project, embedding the new files):

```powershell
$env:ASPNETCORE_TEST_BASELINES = 'true'
.\.dotnet\dotnet scripts\RunTests.cs -- --project test\Microsoft.NET.Sdk.StaticWebAssets.Tests\Microsoft.NET.Sdk.StaticWebAssets.Tests.csproj --filter "FullyQualifiedName~<Class>"
Remove-Item Env:\ASPNETCORE_TEST_BASELINES
# Rerun the same command to validate.
```

Every change in the JSON diff must follow from your change.
`src/RazorSdk/update-test-baselines.ps1` covers all `BaselineTest`s in the SWA and Blazor
WebAssembly test projects but uses `--no-build -c Release`: build Release before running it
and again before `-Validate`.
