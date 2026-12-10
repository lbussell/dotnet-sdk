---
name: swa-troubleshooting
description: 'Triage Static Web Assets test and build failures: baseline drift, pack (nupkg) content assertion mismatches, metadata propagation bugs, and Blazor WebAssembly test breaks.'
---

- Baseline mismatch: use the `swa-baseline-regeneration` skill.
- Pack layout branches on `_UseJsonManifestPackaging` in
  `src/StaticWebAssetsSdk/Targets/Microsoft.NET.Sdk.StaticWebAssets.Pack.targets`: .NET 11+
  packs a JSON manifest plus `.targets`, older TFMs pack `.props`. Assert exactly what the
  branch for the test's TFM produces. Older-TFM pack tests guard backward compatibility;
  never rewrite their assertions to the new layout.
- When the data model changes, update consuming tasks to read item metadata (for example
  `ContentRoot`) instead of recomputing it from paths.
- Changes to discovery, fingerprinting, or hashing often break
  `test/Microsoft.NET.Sdk.BlazorWebAssembly.Tests`; run and update it too.
