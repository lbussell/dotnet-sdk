# CLI notes

Commands span `src/Cli/Microsoft.DotNet.Cli.Definitions` (AOT-safe command tree; keep heavy dependencies out), `src/Cli/dotnet` (handlers), and `src/Cli/dotnet-aot` (follow the size and trimming contracts in `src/Cli/dotnet-aot/DESIGN.md`).

## Cancellation

- Process-launch and forwarding helpers take a required caller-supplied `CancellationToken`; no tokenless overloads or optional token parameters.
- `ProcessReaper` owns child signal forwarding and cleanup; do not add competing termination handlers.
- Rollback never uses the cancelled forward token and rethrows the original exception; roll back only MSIs this transaction attempted (mark the attempt before native execution).

## Options and arguments

- Option names are lowercase; never reuse a short alias (such as `-f`) with a different meaning.
- Restrict fixed-value options in the parser (enum or `AcceptOnlyFromAmong`), not in the handler.
- `Option<bool>` flags that do not accept `true`/`false` set `Arity = ArgumentArity.Zero`.
- Validate token-only constraints in the parser; validate file, project, or runtime state in the command.
- Path options use `ForwardAsPathProperty`/`ForwardAsOutputPath` in Definitions plus a `ForwardAsLiteral*` override in the managed parser; explicit `-p:` values stay MSBuild syntax.
- Pass forwarded arguments as `string[]`, never one joined string; split `key=value` only at the first `=`.
- Parse-error handling must not break argument-forwarding commands such as `dotnet msbuild`.
- Parent-process work (`global.json`, NuGet config, trace paths) uses the captured invocation directory, not the current directory.

## Messages, help, telemetry

- Error messages state the cause and include the offending value (workload ID, `global.json` path). Mention Visual Studio only when it owns the affected state.
- Help never mutates shared symbols; per-command help text uses a fresh instance from a `Create*` factory. Set `HelpName` on symbols with dynamic completions so help does not query them.
- Hash user-definable telemetry values (custom targets, TFMs) with the existing hasher; never rename existing telemetry properties.
- In-process tests inject the LLM detector through `CommandServices`; never mutate the process environment.

## dotnet test (MTP)

- Never infer a test module's target framework from the runtime, output directory, or `Architecture`; unknown stays unknown.
- Never add coverage across test apps; report `Total` only for one source or a complete merged artifact.
- Collection never synthesizes test outcomes; never merge recovered TRX counts into live results.
- Artifact workers inherit only configuration and `--diagnostic` options, never test-selection, retry, or timeout arguments.
- When reconciling vendored terminal code, keep the SDK's final exit-code authority and record exact upstream blob IDs in `eng/vendored-files.json`.
