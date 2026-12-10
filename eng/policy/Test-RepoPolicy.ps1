#!/usr/bin/env pwsh
# Licensed to the .NET Foundation under one or more agreements.
# The .NET Foundation licenses this file to you under the MIT license.

<#
.SYNOPSIS
Checks mechanically enforceable repository rules that used to live only in agent and contributor prose.

.DESCRIPTION
Each check has an ID, a rule, and a fix hint. Existing violations are grandfathered in
RepoPolicy.baseline.txt. The baseline only shrinks: when a violation is fixed, its entry
must be removed too. Use -UpdateBaseline only to deliberately accept a violation.

.EXAMPLE
pwsh eng/policy/Test-RepoPolicy.ps1
pwsh eng/policy/Test-RepoPolicy.ps1 -SelfTest
#>
[CmdletBinding()]
param(
    [string]$RepoRoot,
    [string]$BaselinePath,
    # Enables diff-based checks against this commit (CI passes the PR base).
    [string]$BaseRef,
    [switch]$UpdateBaseline,
    [switch]$SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$AgentDocPathspecs = @('AGENTS.md', '**/AGENTS.md', '.agents/**/*.md', '.github/agents/*.md')
$TestCodePathspecs = @('test/**/*.cs', 'src/**/tests/**/*.cs', ':!test/TestAssets/**', ':!**/Approvals/**', ':!**/Snapshots/**')
$NA = 'src/Microsoft.CodeAnalysis.NetAnalyzers/src'

function New-Violation([string]$Path, [int]$Line, [string]$Text) {
    [pscustomobject]@{ Path = $Path; Line = $Line; Text = ($Text.Trim() -replace '\s+', ' ') }
}

function Get-RepoFiles([string[]]$Pathspecs, [string]$Contains) {
    $gitArgs = if ($Contains) { @('grep', '-l', '-I', '-F', '-e', $Contains, '--') } else { @('ls-files', '--') }
    $files = & git -C $script:Root @gitArgs @Pathspecs 2>$null
    @($files | Where-Object { $_ })
}

function Get-LineNumber([string]$Text, [int]$Index) {
    ([regex]::Matches($Text.Substring(0, $Index), "`n")).Count + 1
}

# Yields a violation for each regex match in the selected files unless $Allow accepts it.
function Find-Matches([string[]]$Pathspecs, [string]$Contains, [string]$Pattern, [scriptblock]$Allow) {
    $regex = [regex]::new($Pattern, 'Multiline')
    foreach ($file in Get-RepoFiles $Pathspecs $Contains) {
        $full = Join-Path $script:Root $file
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
        $text = [IO.File]::ReadAllText($full)
        foreach ($m in $regex.Matches($text)) {
            $lineStart = $text.LastIndexOf("`n", [Math]::Max(0, $m.Index - 1)) + 1
            if ($m.Index -eq 0) { $lineStart = 0 }
            $lineEnd = $text.IndexOf("`n", $m.Index)
            if ($lineEnd -lt 0) { $lineEnd = $text.Length }
            $line = $text.Substring($lineStart, $lineEnd - $lineStart)
            if ($Allow -and (& $Allow $file $line $m)) { continue }
            New-Violation $file (Get-LineNumber $text $m.Index) $line
        }
    }
}

# Yields a violation for each selected file for which $Predicate returns a message.
function Test-FileText([string[]]$Pathspecs, [scriptblock]$Predicate) {
    foreach ($file in Get-RepoFiles $Pathspecs) {
        $full = Join-Path $script:Root $file
        if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
        $result = & $Predicate $file ([IO.File]::ReadAllText($full))
        if ($result) { New-Violation $file 1 $result }
    }
}

$Checks = [ordered]@{}

$Checks['workflow-telemetry-session-id'] = @{
    Rule = 'Every CI workflow and pipeline entry point sets DOTNET_CLI_TELEMETRY_SESSIONID at workflow/pipeline scope with the canonical value.'
    Fix  = 'GitHub Actions: DOTNET_CLI_TELEMETRY_SESSIONID: gha-${{ github.repository_id }}-${{ github.run_id }}-${{ github.run_attempt }}. Azure DevOps: azdo-$(System.CollectionId)-$(System.TeamProjectId)-$(Build.BuildId).'
    Run  = {
        $gha = 'DOTNET_CLI_TELEMETRY_SESSIONID: gha-${{ github.repository_id }}-${{ github.run_id }}-${{ github.run_attempt }}'
        Test-FileText @('.github/workflows/*.yml', ':!.github/workflows/*.lock.yml') {
            param($file, $text) if (-not $text.Contains($gha)) { 'missing gha DOTNET_CLI_TELEMETRY_SESSIONID' }
        }
        $azdo = 'azdo-$(System.CollectionId)-$(System.TeamProjectId)-$(Build.BuildId)'
        Test-FileText @('.vsts-*.yml', 'eng/pipelines/*.yml') {
            param($file, $text)
            if ($text -match '(?m)^(trigger|pr|schedules):' -and -not $text.Contains($azdo)) { 'missing azdo DOTNET_CLI_TELEMETRY_SESSIONID' }
        }
    }
}

$Checks['actions-pinned-to-sha'] = @{
    Rule = 'External GitHub Actions and reusable workflows in runtime workflow YAML are pinned to a full 40-character commit SHA with the tag in a trailing comment (gh-aw .md sources are pinned at compile time).'
    Fix  = 'uses: owner/action@<40-hex-sha> # vX.Y.Z (Dependabot keeps the pin current).'
    Run  = {
        Find-Matches @('.github/workflows/*.yml', '.github/actions/**', ':!.github/workflows/*.lock.yml') 'uses:' '^\s*-?\s*uses:\s*(?<ref>\S+)(?<rest>.*)$' {
            param($file, $line, $m)
            $ref = $m.Groups['ref'].Value.Trim('"', "'")
            $ref.StartsWith('./') -or $ref.StartsWith('docker://') -or ($ref -match '@[0-9a-f]{40}$' -and $m.Groups['rest'].Value -match '#\s*\S')
        }
    }
}

$Checks['no-received-snapshots'] = @{
    Rule = 'Verify *.received.* files are never committed.'
    Fix  = 'If the change is intended, promote the received file over *.verified.*; then delete the received file.'
    Run  = { foreach ($f in Get-RepoFiles @('*.received.*')) { New-Violation $f 1 'received snapshot is committed' } }
}

$Checks['ignore-links-issue'] = @{
    Rule = 'Every skipped test ([Ignore]) links its tracking issue or PR.'
    Fix  = '[Ignore("https://github.com/dotnet/sdk/issues/N")]'
    Run  = {
        Find-Matches $TestCodePathspecs 'Ignore' '(\[|,\s*)Ignore\s*(\(|\]|,)' {
            param($file, $line, $m) $line -match 'https://github\.com/[\w.-]+/[\w.-]+/(issues|pull)/\d+'
        }
    }
}

$Checks['preprocessor-net-symbols'] = @{
    Rule = 'Use #if NET for .NET-only code and #if NETFRAMEWORK for .NET Framework-only code.'
    Fix  = 'Replace unversioned NETCOREAPP with NET, and NET4xx with NETFRAMEWORK (versioned *_OR_GREATER symbols are fine).'
    Run  = { Find-Matches @('src/**/*.cs', 'test/**/*.cs', ':!test/TestAssets/**') '#' '^[ \t]*#[ \t]*(el)?if\b.*\b(NETCOREAPP|NET4\d{1,2})\b(?!_)' }
}

$Checks['no-combinatorial-mstest-package'] = @{
    Rule = 'Use MSTest built-in combinatorial data, not the Combinatorial.MSTest package.'
    Fix  = 'Import Microsoft.VisualStudio.TestTools.UnitTesting.Combinatorial instead.'
    Run  = { Find-Matches @('*.props', '*.targets', '*.csproj') 'Combinatorial.MSTest' 'Combinatorial\.MSTest' }
}

$Checks['targets-use-netsdk-diagnostics'] = @{
    Rule = 'Shipping SDK targets raise diagnostics with NETSdkError/NETSdkWarning/NETSdkInformation and a Strings.resx ResourceName.'
    Fix  = '<NETSdkError ResourceName="..." /> instead of <Error Text="..." />.'
    Run  = { Find-Matches @('src/Tasks/Microsoft.NET.Build.Tasks/targets/*', 'src/Tasks/Microsoft.NET.Build.Tasks/sdk/*') '<' '<(Error|Warning)\s' }
}

$Checks['no-hardcoded-current-tfm'] = @{
    Rule = 'Projects do not hard-code the current .NET TFM.'
    Fix  = 'Use $(SdkTargetFramework) in src and test projects, and $(CurrentTargetFramework) in test assets.'
    Run  = {
        Find-Matches @('src/**/*.csproj', 'src/**/*.props', 'test/*/*.csproj', ':!**/TestAssets/**', ':!**/Approvals/**', ':!**/Snapshots/**', ':!**/content/**') 'TargetFramework' '<TargetFrameworks?>[^<]*\bnet1\d\.0'
    }
}

$Checks['tests-use-dotnet-host-path'] = @{
    Rule = 'Tests run the SDK under test, never a dotnet from PATH.'
    Fix  = 'Use SdkTestContext.Current.ToolsetUnderTest.DotNetHostPath or a TestCommand.'
    Run  = { Find-Matches $TestCodePathspecs '"dotnet"' '(Process\.Start\(\s*"dotnet"|\bFileName\s*=\s*"dotnet"|ProcessStartInfo\(\s*"dotnet")' }
}

$Checks['no-il-warning-pragma'] = @{
    Rule = 'IL trimming/AOT warnings are fixed or suppressed with a justified attribute, never #pragma warning disable.'
    Fix  = 'Annotate (DynamicallyAccessedMembers, RequiresUnreferencedCode) or use [UnconditionalSuppressMessage(..., Justification = "...")].'
    Run  = { Find-Matches @('src/**/*.cs', ':!src/**/tests/**') 'IL' '#pragma\s+warning\s+disable\s+.*\bIL[23]\d{3}\b' }
}

$Checks['skill-format'] = @{
    Rule = 'Repository skills follow the agentskills.io format: name equals folder, description 1-1024 chars, SKILL.md <= 500 lines, no "When to use" body section, scripts in PowerShell or C#.'
    Fix  = 'Put when-to-use guidance in the description, move long detail to references/, and port bash/python scripts.'
    Run  = {
        foreach ($file in Get-RepoFiles @('.agents/skills/*/SKILL.md')) {
            if (-not (Test-Path -LiteralPath (Join-Path $script:Root $file) -PathType Leaf)) { continue }
            $dir = Split-Path (Split-Path $file -Parent) -Leaf
            $text = [IO.File]::ReadAllText((Join-Path $script:Root $file))
            $fm = [regex]::Match($text, '\A---\r?\n(?<y>.*?)\r?\n---(\r?\n|$)', 'Singleline')
            if (-not $fm.Success) { New-Violation $file 1 'missing YAML frontmatter'; continue }
            $yaml = $fm.Groups['y'].Value
            $name = [regex]::Match($yaml, '(?m)^name:\s*(?<v>.+?)\s*$').Groups['v'].Value.Trim('"', "'")
            if ($name -ne $dir -or $name -cnotmatch '^[a-z0-9]([a-z0-9-]*[a-z0-9])?$' -or $name.Contains('--')) { New-Violation $file 1 "name '$name' must equal folder '$dir' and be lowercase-hyphenated" }
            $desc = [regex]::Match($yaml, '(?ms)^description:\s*(?<v>.*?)(?=^\S|\z)').Groups['v'].Value.Trim()
            if ($desc.Length -eq 0 -or $desc.Length -gt 1100) { New-Violation $file 1 'description must be 1-1024 characters' }
            if ($text.Split("`n").Length -gt 500) { New-Violation $file 1 'SKILL.md exceeds 500 lines' }
            $h = [regex]::Match($text, '(?im)^#+\s*When to use')
            if ($h.Success) { New-Violation $file (Get-LineNumber $text $h.Index) $h.Value }
        }
        foreach ($f in Get-RepoFiles @('.agents/skills/**/*.sh', '.agents/skills/**/*.py', '.agents/skills/**/*.bash')) { New-Violation $f 1 'skill scripts must be PowerShell or C#' }
    }
}

$Checks['analyzer-descriptor-helper'] = @{
    Rule = 'Analyzers create descriptors with DiagnosticDescriptorHelper.Create, never new DiagnosticDescriptor(...).'
    Fix  = 'DiagnosticDescriptorHelper.Create(id, title, message, DiagnosticCategory.X, RuleLevel.Y, description, isPortedFxCopRule, isDataflowRule).'
    Run  = { Find-Matches @("$NA/**/*.cs", ':!**/DiagnosticDescriptorHelper.cs', ':!**/DiagnosticExtensions.cs') 'new DiagnosticDescriptor' 'new\s+DiagnosticDescriptor\s*\(' }
}

$Checks['codefix-provider-shared'] = @{
    Rule = 'Code fix providers are exported with [ExportCodeFixProvider(...), Shared].'
    Fix  = 'Add Shared to the attribute list.'
    Run  = {
        Find-Matches @("$NA/**/*.cs") 'ExportCodeFixProvider' '\[ExportCodeFixProvider\b[^\]]*\](?<tail>\s*\[[^\]]*\bShared\b[^\]]*\])?' {
            param($file, $line, $m) $m.Value -match '\bShared\b'
        }
    }
}

$Checks['analyzer-release-doc-link'] = @{
    Rule = 'Each AnalyzerReleases row links the documentation page for its own rule ID.'
    Fix  = 'The link must end with quality-rules/<lowercase id>.'
    Run  = {
        Find-Matches @("$NA/**/AnalyzerReleases.*.md") 'quality-rules' '^(?<id>CA\d{4})\s*\|.*quality-rules/(?<doc>ca\d{4})\)' {
            param($file, $line, $m) $m.Groups['id'].Value.ToLowerInvariant() -eq $m.Groups['doc'].Value
        }
    }
}

$Checks['containers-resource-key'] = @{
    Rule = 'Containers Resource.FormatString/GetString take a resource key, nameof(Strings.X), not an already resolved string.'
    Fix  = 'Resource.FormatString(nameof(Strings.X), args).'
    Run  = {
        Find-Matches @('src/Containers/**/*.cs') 'Resource.' '\bResource\.(FormatString|GetString)\(\s*Strings\.'
    }
}

$Checks['layout-signing-identifiers'] = @{
    Rule = 'Apphost signing identifiers are unique and named com.microsoft.dotnet.<lowercase executable>.'
    Fix  = 'Give each apphost its own SigningIdentifier.'
    Run  = {
        $script:SigningIds = @{}
        Find-Matches @('src/Layout/**', ':!**/*.md') 'SigningIdentifier=' 'SigningIdentifier="(?<id>[^"$]+)"' {
            param($file, $line, $m)
            $id = $m.Groups['id'].Value
            $ok = $id -cmatch '^com\.microsoft\.dotnet\.[a-z0-9.-]+$' -and -not $script:SigningIds.ContainsKey($id)
            $script:SigningIds[$id] = $true
            $ok
        }
    }
}

$Checks['cli-lifecycle-entrypoints'] = @{
    Rule = 'Only the CLI entry points initialize process lifecycle handling; library hosts and child launches must not.'
    Fix  = 'Call ProcessLifecycle.Initialize only from src/Cli/dotnet/Program.cs or src/Cli/dotnet-aot/NativeEntryPoint.cs.'
    Run  = { Find-Matches @('src/**/*.cs', ':!src/Cli/dotnet/Program.cs', ':!src/Cli/dotnet-aot/NativeEntryPoint.cs', ':!**/ProcessLifecycle.cs') 'ProcessLifecycle.Initialize(' 'ProcessLifecycle\.Initialize\(' }
}

$Checks['cli-parser-no-command-help'] = @{
    Rule = 'Command-specific help customization lives with the command definition, not in Parser.cs.'
    Fix  = 'Move the customization into the command definition or its help builder.'
    Run  = { Find-Matches @('src/Cli/dotnet/Parser.cs') 'Customize' '\bCustomize(Symbol|Layout)?\(' }
}

$Checks['watch-library-headless'] = @{
    Rule = 'The headless dotnet-watch library does not depend on console UI (Spectre.Console).'
    Fix  = 'Keep Spectre usage in src/Dotnet.Watch/dotnet-watch.'
    Run  = { Find-Matches @('src/Dotnet.Watch/**', ':!src/Dotnet.Watch/dotnet-watch/**', ':!**/*.md') 'Spectre' '\bSpectre\b' }
}

$Checks['tasks-multithreadable-attribute'] = @{
    Rule = 'Tasks implementing IMultiThreadableTask also carry [MSBuildMultiThreadableTask].'
    Fix  = 'Add [MSBuildMultiThreadableTask] to the task class.'
    Run  = {
        Test-FileText @('src/Tasks/**/*.cs') {
            param($file, $text)
            if ($text -match '(?m)^\s*(public|internal)[^\n]*\bclass\b[^\n]*\bIMultiThreadableTask\b' -and $text -notmatch '\[MSBuildMultiThreadableTask\b') { 'implements IMultiThreadableTask without [MSBuildMultiThreadableTask]' }
        }
    }
}

$Checks['agent-docs-paths-exist'] = @{
    Rule = 'Repository paths cited in agent-facing docs exist.'
    Fix  = 'Update or remove the stale path.'
    Run  = {
        Find-Matches $AgentDocPathspecs '`' '`(?<p>(src|test|eng|documentation|scripts|\.github|\.agents)/[^`*{}<>$|\s]+)`' {
            param($file, $line, $m)
            $p = ($m.Groups['p'].Value -replace '(:\d+(-\d+)?|#.*)$', '').TrimEnd('/', '.', ',', ')')
            Test-Path -LiteralPath (Join-Path $script:Root $p)
        }
    }
}

$Checks['agent-docs-no-hardcoded-tfm'] = @{
    Rule = 'Agent-facing docs do not hard-code the current TFM; it changes every release.'
    Fix  = 'Write <tfm> or $(SdkTargetFramework).'
    Run  = { Find-Matches $AgentDocPathspecs 'net1' '\bnet1\d\.0\b' }
}

function Test-Utf8Bom([byte[]]$Bytes) { $Bytes.Length -ge 3 -and $Bytes[0] -eq 0xEF -and $Bytes[1] -eq 0xBB -and $Bytes[2] -eq 0xBF }

function Get-BlobPrefix([string]$Ref, [string]$Path) {
    $psi = [Diagnostics.ProcessStartInfo]::new('git')
    foreach ($a in @('-C', $script:Root, 'cat-file', 'blob', "${Ref}:$Path")) { $psi.ArgumentList.Add($a) }
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $proc = [Diagnostics.Process]::Start($psi)
    $buffer = [byte[]]::new(3)
    $read = $proc.StandardOutput.BaseStream.Read($buffer, 0, 3)
    $proc.StandardOutput.BaseStream.CopyTo([IO.Stream]::Null)
    $proc.WaitForExit()
    $buffer[0..([Math]::Max(0, $read - 1))]
}

$Checks['utf8-bom-preserved'] = @{
    Rule = 'Edits keep an existing UTF-8 byte order mark; editors and agent tools often drop it, which churns the whole file.'
    Fix  = 'Restore the BOM (EF BB BF) at the start of the file. Only checked with -BaseRef.'
    Run  = {
        if (-not $script:BaseRef) { return }
        foreach ($f in @(git -C $script:Root diff --name-only --diff-filter=M $script:BaseRef 2>$null)) {
            $full = Join-Path $script:Root $f
            if (-not (Test-Path -LiteralPath $full -PathType Leaf)) { continue }
            $stream = [IO.File]::OpenRead($full)
            try { $buffer = [byte[]]::new(3); $read = $stream.Read($buffer, 0, 3) } finally { $stream.Dispose() }
            if ((Test-Utf8Bom (Get-BlobPrefix $script:BaseRef $f)) -and -not (Test-Utf8Bom $buffer[0..([Math]::Max(0, $read - 1))])) { New-Violation $f 1 'UTF-8 BOM removed' }
        }
    }
}

function Invoke-Checks([string[]]$Only) {
    foreach ($id in $Checks.Keys) {
        if ($Only -and $id -notin $Only) { continue }
        foreach ($v in @(& $Checks[$id].Run)) {
            if ($null -eq $v) { continue }
            [pscustomobject]@{ Id = $id; Path = $v.Path; Line = $v.Line; Text = $v.Text; Key = "$id|$($v.Path)|$($v.Text)" }
        }
    }
}

if ($SelfTest) {
    $samples = @(
        @{ Id = 'workflow-telemetry-session-id'; Path = '.github/workflows/w.yml'; Bad = "on: push`nenv:`n  X: 1"; Good = "on: push`nenv:`n  DOTNET_CLI_TELEMETRY_SESSIONID: gha-`${{ github.repository_id }}-`${{ github.run_id }}-`${{ github.run_attempt }}" }
        @{ Id = 'actions-pinned-to-sha'; Path = '.github/workflows/w.yml'; Bad = '      - uses: actions/checkout@v4'; Good = '      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1 # v7.0.1' }
        @{ Id = 'no-received-snapshots'; Path = 'test/A.Tests/S.received.txt'; Bad = 'x'; Good = $null }
        @{ Id = 'ignore-links-issue'; Path = 'test/A.Tests/T.cs'; Bad = '[TestMethod, Ignore("flaky")]'; Good = '[Ignore("https://github.com/dotnet/sdk/issues/1")]' }
        @{ Id = 'preprocessor-net-symbols'; Path = 'src/A/A.cs'; Bad = '#if NETCOREAPP'; Good = '#if NET && NETCOREAPP3_1_OR_GREATER' }
        @{ Id = 'no-combinatorial-mstest-package'; Path = 'test/A.Tests/A.Tests.csproj'; Bad = '<PackageReference Include="Combinatorial.MSTest" />'; Good = '<PackageReference Include="MSTest" />' }
        @{ Id = 'targets-use-netsdk-diagnostics'; Path = 'src/Tasks/Microsoft.NET.Build.Tasks/targets/X.targets'; Bad = '<Error Text="x" />'; Good = '<NETSdkError ResourceName="X" />' }
        @{ Id = 'no-hardcoded-current-tfm'; Path = 'src/A/A.csproj'; Bad = '<TargetFramework>net12.0</TargetFramework>'; Good = '<TargetFramework>$(SdkTargetFramework)</TargetFramework>' }
        @{ Id = 'tests-use-dotnet-host-path'; Path = 'test/A.Tests/T.cs'; Bad = 'Process.Start("dotnet", "build");'; Good = 'Process.Start(DotNetHostPath, "build");' }
        @{ Id = 'no-il-warning-pragma'; Path = 'src/A/A.cs'; Bad = '#pragma warning disable IL2026'; Good = '#pragma warning disable CS0618' }
        @{ Id = 'skill-format'; Path = '.agents/skills/demo/SKILL.md'; Bad = "---`nname: other`ndescription: Demo.`n---`n## When to use this skill`n"; Good = "---`nname: demo`ndescription: Demo.`n---`nBody`n" }
        @{ Id = 'analyzer-descriptor-helper'; Path = "$NA/A/R.cs"; Bad = 'var d = new DiagnosticDescriptor("CA1", "t");'; Good = 'var d = DiagnosticDescriptorHelper.Create("CA1");' }
        @{ Id = 'codefix-provider-shared'; Path = "$NA/A/F.cs"; Bad = '[ExportCodeFixProvider(LanguageNames.CSharp)]'; Good = '[ExportCodeFixProvider(LanguageNames.CSharp), Shared]' }
        @{ Id = 'analyzer-release-doc-link'; Path = "$NA/A/AnalyzerReleases.Unshipped.md"; Bad = 'CA2000 | Usage | Warning | X, [Documentation](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca2001)'; Good = 'CA2000 | Usage | Warning | X, [Documentation](https://learn.microsoft.com/dotnet/fundamentals/code-analysis/quality-rules/ca2000)' }
        @{ Id = 'containers-resource-key'; Path = 'src/Containers/A/A.cs'; Bad = 'Resource.FormatString(Strings.Foo, x);'; Good = 'Resource.FormatString(nameof(Strings.Foo), x);' }
        @{ Id = 'layout-signing-identifiers'; Path = 'src/Layout/A.props'; Bad = '<X SigningIdentifier="com.microsoft.dotnet.Csc" />'; Good = '<X SigningIdentifier="com.microsoft.dotnet.csc" /><Y SigningIdentifier="com.microsoft.dotnet.vbc" />' }
        @{ Id = 'cli-lifecycle-entrypoints'; Path = 'src/Cli/Lib/Host.cs'; Bad = 'ProcessLifecycle.Initialize();'; Good = 'ProcessLifecycle.IsInitialized();' }
        @{ Id = 'cli-parser-no-command-help'; Path = 'src/Cli/dotnet/Parser.cs'; Bad = 'builder.CustomizeSymbol(x);'; Good = 'builder.Build();' }
        @{ Id = 'watch-library-headless'; Path = 'src/Dotnet.Watch/Watch/A.cs'; Bad = 'using Spectre.Console;'; Good = 'using System.Console;' }
        @{ Id = 'tasks-multithreadable-attribute'; Path = 'src/Tasks/A/T.cs'; Bad = 'public class T : TaskBase, IMultiThreadableTask {}'; Good = "[MSBuildMultiThreadableTask]`npublic class T : TaskBase, IMultiThreadableTask {}" }
        @{ Id = 'agent-docs-paths-exist'; Path = 'src/A/AGENTS.md'; Bad = 'See `src/Does/Not/Exist.cs`.'; Good = 'See `src/A/AGENTS.md`.' }
        @{ Id = 'utf8-bom-preserved'; Path = 'src/A/A.cs'; Base = "$([char]0xFEFF)class A { }"; Bad = 'class A { int x; }'; Good = "$([char]0xFEFF)class A { int x; }" }
        @{ Id = 'agent-docs-no-hardcoded-tfm'; Path = 'src/A/AGENTS.md'; Bad = 'Look in artifacts/bin/X/Debug/net12.0.'; Good = 'Look in artifacts/bin/X/Debug/<tfm>.' }
    )
    $failures = 0
    foreach ($s in $samples) {
        foreach ($kind in 'Bad', 'Good') {
            $tmp = Join-Path ([IO.Path]::GetTempPath()) ('repopolicy-' + [guid]::NewGuid().ToString('n'))
            New-Item -ItemType Directory -Path $tmp -Force | Out-Null
            git -C $tmp init -q 2>$null
            $script:BaseRef = $null
            if ($s.ContainsKey('Base')) {
                New-Item -ItemType Directory -Path (Join-Path $tmp (Split-Path $s.Path -Parent)) -Force | Out-Null
                [IO.File]::WriteAllText((Join-Path $tmp $s.Path), $s.Base + "`n")
                git -C $tmp add -A 2>$null
                git -C $tmp -c user.name=t -c user.email=t@t commit -q -m base 2>$null
                $script:BaseRef = 'HEAD'
            }
            if ($null -ne $s[$kind]) {
                New-Item -ItemType Directory -Path (Join-Path $tmp (Split-Path $s.Path -Parent)) -Force | Out-Null
                [IO.File]::WriteAllText((Join-Path $tmp $s.Path), $s[$kind] + "`n")
            }
            git -C $tmp add -A 2>$null
            $script:Root = $tmp
            $found = @(Invoke-Checks @($s.Id))
            Remove-Item -Recurse -Force $tmp
            $ok = if ($kind -eq 'Bad') { $found.Count -gt 0 } else { $found.Count -eq 0 }
            if (-not $ok) { $failures++; Write-Host "SELFTEST FAIL: $($s.Id) $kind sample (found $($found.Count))" -ForegroundColor Red }
        }
    }
    $untested = @($Checks.Keys | Where-Object { $_ -notin $samples.Id })
    if ($untested) { $failures++; Write-Host "SELFTEST FAIL: no samples for $($untested -join ', ')" -ForegroundColor Red }
    Write-Host "Self-test: $($samples.Count * 2) cases, $failures failure(s)."
    exit ([int]($failures -gt 0))
}

$script:Root = if ($RepoRoot) { (Resolve-Path $RepoRoot).Path } else { (git -C $PSScriptRoot rev-parse --show-toplevel).Trim() }
if (-not $BaselinePath) { $BaselinePath = Join-Path $PSScriptRoot 'RepoPolicy.baseline.txt' }
$script:BaseRef = $BaseRef

$violations = @(Invoke-Checks)
if ($UpdateBaseline) {
    @('# Grandfathered Test-RepoPolicy.ps1 violations. Fix them and delete the line; never add lines to silence new code.') + @($violations.Key | Sort-Object -Unique) | Set-Content -Path $BaselinePath -Encoding utf8
    Write-Host "Wrote $($violations.Count) baseline entries to $BaselinePath."
    exit 0
}

$baseline = @(if (Test-Path $BaselinePath) { Get-Content $BaselinePath | Where-Object { $_ -and -not $_.StartsWith('#') } })
$baselineSet = [Collections.Generic.HashSet[string]]::new()
foreach ($k in $baseline) { [void]$baselineSet.Add($k) }
$currentSet = [Collections.Generic.HashSet[string]]::new()
foreach ($v in $violations) { [void]$currentSet.Add($v.Key) }

$new = @($violations | Where-Object { -not $baselineSet.Contains($_.Key) })
$fixed = @($baseline | Where-Object { -not $currentSet.Contains($_) })

foreach ($group in $new | Group-Object Id) {
    $check = $Checks[$group.Name]
    Write-Host "[$($group.Name)] $($check.Rule)" -ForegroundColor Red
    Write-Host "  Fix: $($check.Fix)"
    foreach ($v in $group.Group) {
        Write-Host "  $($v.Path):$($v.Line): $($v.Text)"
        if ($env:GITHUB_ACTIONS) { Write-Host "::error file=$($v.Path),line=$($v.Line)::[$($group.Name)] $($check.Rule) Fix: $($check.Fix)" }
    }
}
foreach ($k in $fixed) { Write-Host "Fixed; delete this line from $(Split-Path $BaselinePath -Leaf): $k" -ForegroundColor Yellow }

Write-Host "$($Checks.Count) checks: $($violations.Count) violation(s), $($baseline.Count) baselined, $($new.Count) new, $($fixed.Count) stale baseline entr(ies)."
exit ([int](($new.Count + $fixed.Count) -gt 0))
