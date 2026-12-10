# Containers notes

- Send realm token requests only through the realm handler, never `base.SendAsync`; tests inject `realmHandlerFactory`.
- Propagate `OperationCanceledException` from runtime probes; never map cancellation to "runtime unavailable" or insecure-registry fallbacks.
- Credential-redirect tests must exercise the real realm transport; fake handlers cannot prove redirect protection.
