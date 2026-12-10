---
name: add-cli-command
description: >-
  Add or change a dotnet CLI command, subcommand, or option: declaring Option<T> or
  Argument<T>, registering and wiring a command, --help routing, or help and runtime
  message strings.
license: MIT
---

# Add or change a dotnet CLI command or option

- Declare commands and options in `src/Cli/Microsoft.DotNet.Cli.Definitions/Commands/<Area>/<Name>CommandDefinition.cs` (prefer `CommonOptions` factories); implement them under `src/Cli/dotnet/Commands/<Area>/`.
- Help text goes in `src/Cli/Microsoft.DotNet.Cli.Definitions/CommandDefinitionStrings.resx`; runtime messages in `src/Cli/dotnet/Commands/CliCommandStrings.resx`.
- New commands already run under Native AOT through managed fallback. In-process AOT execution is opt-in work: use add-dotnet-aot-command.