---
name: author-swa-integration-test
description: 'Write Static Web Assets integration tests that run build, publish, or pack: choose the test asset, base class, scenarios, and manifest to assert on. Not for task unit tests.'
---

- Prefer reusing a project under `test/TestAssets/TestProjects` (search it) and adapting it
  with `WithProjectChanges` over adding a new asset.
- Pack, or pack then restore then build, tests derive from
  `IsolatedNuGetPackageFolderAspNetSdkBaselineTest`.
- Asset properties, invariants, and endpoint rules: `src/StaticWebAssetsSdk/Architecture.md`.
- The build manifest keeps every variant; verify exclusion (group filtering) in
  `staticwebassets.build.endpoints.json`.
- Assert the full chain: the primary asset and its gzip/br alternatives in the build
  manifest, and the plain, `Content-Encoding`-negotiated, and direct `.gz`/`.br` endpoints;
  unrelated assets keep their endpoints.
- Cover each scenario the change affects: build, publish, pack, pack then restore then
  build, project references, incremental rebuild, group filtering.
