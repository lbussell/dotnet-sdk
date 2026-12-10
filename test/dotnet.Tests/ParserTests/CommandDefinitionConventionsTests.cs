// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.CommandLine;
using System.CommandLine.StaticCompletions;
using Microsoft.DotNet.Cli.Commands;
using Parser = Microsoft.DotNet.Cli.Parser;

namespace Microsoft.DotNet.Tests.ParserTests;

[TestClass]
public class CommandDefinitionConventionsTests
{
    private static readonly HashSet<(string CommandName, string OptionToken)> s_legacyCasingAllowlist =
    [
        ("vstest", "--Platform"),
        ("vstest", "--Framework"),
    ];

    [TestMethod]
    public void VisibleLongOptionsAreLowercase()
    {
        List<string> violations = [];

        foreach ((string commandPath, Command command) in EnumerateCommands(new DotNetCommandDefinition()))
        {
            foreach (Option option in command.Options)
            {
                if (option.Hidden)
                {
                    continue;
                }

                foreach (string token in (string[])[option.Name, .. option.Aliases])
                {
                    if (token.StartsWith("--", StringComparison.Ordinal) &&
                        !string.Equals(token, token.ToLowerInvariant(), StringComparison.Ordinal) &&
                        !s_legacyCasingAllowlist.Contains((command.Name, token)))
                    {
                        violations.Add($"{commandPath}: {token}");
                    }
                }
            }
        }

        Assert.IsEmpty(violations, $"Visible CLI long option names must be lowercase:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [TestMethod]
    public void SymbolsWithDynamicCompletionsDeclareHelpName()
    {
        List<string> violations = [];

        foreach ((string commandPath, Command command) in EnumerateCommands(Parser.RootCommand))
        {
            foreach (Option option in command.Options)
            {
                if (option.Hidden || option.ValueType == typeof(bool) || option.ValueType == typeof(bool?) || option.Arity.MaximumNumberOfValues == 0)
                {
                    continue;
                }

                if (option.IsDynamic && option.CompletionSources.Count > 0 && string.IsNullOrWhiteSpace(option.HelpName))
                {
                    violations.Add($"{commandPath} option {option.Name}");
                }
            }

            foreach (Argument argument in command.Arguments)
            {
                if (argument.Hidden || argument.Arity.MaximumNumberOfValues == 0)
                {
                    continue;
                }

                if (argument.IsDynamic && argument.CompletionSources.Count > 0 && string.IsNullOrWhiteSpace(argument.HelpName))
                {
                    violations.Add($"{commandPath} argument {argument.Name}");
                }
            }
        }

        Assert.IsEmpty(violations, $"Symbols with dynamic completion sources must declare HelpName so help does not invoke completions:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    [TestMethod]
    public void VisibleOptionsWithDefaultDoNotDuplicateDefaultInDescription()
    {
        List<string> violations = [];

        foreach ((string commandPath, Command command) in EnumerateCommands(new DotNetCommandDefinition()))
        {
            foreach (Option option in command.Options)
            {
                if (option.Hidden || !option.HasDefaultValue || string.IsNullOrWhiteSpace(option.Description))
                {
                    continue;
                }

                if (option.Description.Contains("[default:", StringComparison.OrdinalIgnoreCase))
                {
                    violations.Add($"{commandPath} option {option.Name}: '{option.Description}'");
                }
            }
        }

        Assert.IsEmpty(violations, $"Options with HasDefaultValue should not hardcode '[default:' in Description because System.CommandLine appends it automatically:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }

    private static IEnumerable<(string Path, Command Command)> EnumerateCommands(Command root, string prefix = "")
    {
        string currentPath = string.IsNullOrEmpty(prefix) ? root.Name : $"{prefix} {root.Name}";
        yield return (currentPath, root);

        foreach (Command subcommand in root.Subcommands)
        {
            foreach (var child in EnumerateCommands(subcommand, currentPath))
            {
                yield return child;
            }
        }
    }
}
