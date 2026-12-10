#!/usr/bin/env dotnet

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false
#:package YamlDotNet@16.3.0

using YamlDotNet.Serialization;
using System.Text.RegularExpressions;

if (args.Length == 0)
{
    Console.Error.WriteLine("Usage: dotnet ValidateSkill.cs <path-to-skill-directory> | --all");
    return 1;
}

if (string.Equals(args[0], "--all", StringComparison.Ordinal))
{
    string skillsRoot = Path.GetDirectoryName(Path.GetFullPath(args.Length > 1 ? args[1] : ".agents/skills/ValidateSkill.cs"))!;
    int exitCode = 0;
    foreach (string dir in Directory.GetDirectories(skillsRoot).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
    {
        if (ValidateOne(dir) != 0)
        {
            exitCode = 1;
        }
    }
    return exitCode;
}

return ValidateOne(args[0]);

static int ValidateOne(string pathArg)
{
string skillDir = Path.GetFullPath(pathArg);
string skillName = Path.GetFileName(Path.TrimEndingDirectorySeparator(skillDir));
string skillFile = Path.Combine(skillDir, "SKILL.md");

// SKILL.md must exist in the skill directory
if (!File.Exists(skillFile))
{
    Console.Error.WriteLine($"SKILL.md not found in {skillDir}");
    return 1;
}

string text = File.ReadAllText(skillFile);

// SKILL.md must begin with YAML frontmatter delimited by ---
if (!text.StartsWith("---"))
{
    Console.Error.WriteLine($"[{skillName}] No YAML frontmatter found.");
    return 1;
}

Match frontmatterMatch = Regex.Match(
    text,
    @"\A---\r?\n(?<yaml>.*?)(?:\r?\n)---(?:\r?\n|$)",
    RegexOptions.Singleline);
if (!frontmatterMatch.Success)
{
    Console.Error.WriteLine($"[{skillName}] Unterminated YAML frontmatter.");
    return 1;
}

string yaml = frontmatterMatch.Groups["yaml"].Value.Trim();
string body = text.Substring(frontmatterMatch.Length);

IDeserializer deserializer = new DeserializerBuilder().Build();
Dictionary<string, object> frontmatter = deserializer.Deserialize<Dictionary<string, object>>(yaml);

// name is required
if (!frontmatter.TryGetValue("name", out object? nameValue) || nameValue is not string frontmatterName)
{
    Console.Error.WriteLine($"[{skillName}] Frontmatter missing 'name' field.");
    return 1;
}

// name must be 1-64 characters
if (frontmatterName.Length == 0 || frontmatterName.Length > 64)
{
    Console.Error.WriteLine($"[{skillName}] Name is {frontmatterName.Length} chars (must be 1-64).");
    return 1;
}

// name: lowercase alphanumeric and hyphens only, no leading/trailing/consecutive hyphens
if (!Regex.IsMatch(frontmatterName, @"^[a-z0-9]([a-z0-9-]*[a-z0-9])?$")
    || frontmatterName.Contains("--"))
{
    Console.Error.WriteLine($"[{skillName}] Invalid name '{frontmatterName}'. Must be lowercase letters, numbers, and hyphens only. Must not start/end with a hyphen or contain consecutive hyphens.");
    return 1;
}

// name must match the parent directory name
if (!string.Equals(skillName, frontmatterName, StringComparison.Ordinal))
{
    Console.Error.WriteLine($"[{skillName}] Name mismatch: directory is '{skillName}' but SKILL.md name is '{frontmatterName}'.");
    return 1;
}

// description is required
if (!frontmatter.TryGetValue("description", out object? descValue) || descValue is not string description)
{
    Console.Error.WriteLine($"[{skillName}] Frontmatter missing 'description' field.");
    return 1;
}

// description must be 1-1024 characters
if (description.Length == 0 || description.Length > 1024)
{
    Console.Error.WriteLine($"[{skillName}] Description is {description.Length} chars (must be 1-1024).");
    return 1;
}

// Keep SKILL.md under 500 lines; move detailed content to references/ or scripts/
// See "Progressive Disclosure" at https://agentskills.io/specification.md
int lineCount = text.Split('\n').Length;
if (lineCount > 500)
{
    Console.Error.WriteLine($"[{skillName}] SKILL.md is {lineCount} lines (max 500). See \"Progressive Disclosure\" at https://agentskills.io/specification.md");
    return 1;
}

// Trigger conditions belong in YAML frontmatter description, not a "When to use" body heading.
if (Regex.IsMatch(body, @"^\s*#{1,6}\s+When to [Uu]se\b", RegexOptions.Multiline))
{
    Console.Error.WriteLine($"[{skillName}] Body must not contain a 'When to use' heading; put activation guidance in the frontmatter 'description'.");
    return 1;
}

// Scripts must use PowerShell or .NET file-based apps, not bash.
string scriptsDir = Path.Combine(skillDir, "scripts");
if (Directory.Exists(scriptsDir))
{
    string[] bashScripts = Directory.GetFiles(scriptsDir, "*.sh", SearchOption.AllDirectories);
    if (bashScripts.Length > 0)
    {
        Console.Error.WriteLine($"[{skillName}] Bash scripts are not allowed under scripts/; use PowerShell (.ps1) or .NET file-based apps (.cs): {string.Join(", ", bashScripts.Select(Path.GetFileName))}");
        return 1;
    }
}

Console.WriteLine($"Skill '{frontmatterName}' is valid.");
return 0;
}
