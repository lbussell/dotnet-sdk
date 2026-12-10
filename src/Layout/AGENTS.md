# Layout notes

- Validate package or layout changes with a full `build.cmd`; building `redist.csproj` alone can consume stale components.
- Bundled component versions come from `eng/Version.Details.xml` through `$(<Name>PackageVersion)`; never hardcode a version in `Bundled*.targets`.
- Targeting packs needed only by offline tests belong in `src/Layout/redist/targets/OverlaySdkOnLKG.targets`, not `BundledLayoutPackage`; keep their versions aligned with `src/Layout/redist/targets/GenerateBundledVersions.targets`.
- Workload devserver runtimes track `VersionFeature110ForWorkloads`, which may be newer than the test targeting packs (`Net110PackageVersion`).
- Official signing must preserve each apphost's `SigningIdentifier` and entitlements. The `aspnetcoretools` ad hoc signing is temporary; permanent signing belongs in ASP.NET Core publishing, and the SDK never replaces a producer's official signature.
- Never serialize file timestamps into apphost fingerprints; layout copy producers use `SkipUnchangedFiles`.
- Never hand-edit incremental-layout state files; deletions come from ownership rules, not recorded state.
- Test manifest stale-file cleanup by invoking `LayoutManifests` directly; a full installer build wipes the destination and hides bugs.
- When changing a bundled output's source or destination, update both expected and existing inventories and add stale, missing, and unowned cases to `test/sdk-tasks.Tests/IncrementalLayoutTests.cs`.
- List every archive input in both the archive and combined manifests; the combined manifest decides whether the archive target runs.
- Never write test outputs into the redist staging tree; they leak into the SDK and invalidate warm builds.
