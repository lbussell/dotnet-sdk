# dotnet watch notes

- Keep the `hotreload/<tfm>` layout in `src/Dotnet.Watch/Watch/RuntimeDependencies.props` in sync with `GetStartupHookPath` in `src/Dotnet.Watch/Watch/AppModels/HotReloadAppModel.cs`; a mismatch silently stops the agent from loading.
- The Blazor Gateway proxy route targets only the loopback browser-tools provider with the encrypted subprotocol; never add YARP to user apps.
- The provider never serves code; the browser-tools private key and shared secret never reach MSBuild properties, app assets, or logs.
- Share activation state between Blazor initializers through the runtime config object, not `globalThis`; initializer load order is unspecified.
- Do not add build-time `index.html` rewriting; static HTML hosts require user-provided activation.
- Keep the `globalThis.__DOTNET_WATCH_HOT_RELOAD_AGENT` rendezvous helpers in `src/WasmSdk/Sdk/HotReload/Microsoft.NET.Sdk.WebAssembly.HotReload.lib.module.js.template` and `src/StaticWebAssetsSdk/Targets/HotReload/HotReload-browser-tools.js` in sync.
- Do not restore response rewriting, app-hosted browser scripts, or parallel legacy endpoints.
- When manually testing watch or Blazor WASM with a rebuilt redist SDK, delete the sample's `obj` and `bin` first; stale runtime assets silently disable Hot Reload.
