# Static Web Assets notes

Read `src/StaticWebAssetsSdk/Architecture.md` for the data model, invariants, lifecycle, and target order.

- Convert `ITaskItem` inputs to typed SWA objects (`StaticWebAsset`, `StaticWebAssetEndpoint`) at task entry; convert back only for `[Output]` properties.
- Use the `StaticWebAsset.SourceTypes`/`AssetKinds`/`AssetModes`/`AssetRoles` constants, not string literals, and `OSPath.PathComparer` for path-keyed collections.
- Control browser-tools asset export with `AssetMode` and the shared manifest-mode filter; never add browser-tools-specific filtering.
- Do not add a second Hot Reload agent initializer; the browser-tools rendezvous carries the SDK agent's apply functions.
- `pendingUpdates` exists only for client-owned early Web activation; retain replayed and live updates until runtime readiness without blocking SSR refresh.
- Browser-tools UI stays CSP-safe: Shadow DOM and constructable stylesheets; no inline styles, nonces, or `unsafe-inline`.
