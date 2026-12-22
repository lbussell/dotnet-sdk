// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:property RollForward=LatestMajor

// Graph-Backed Zero-Gap Test Impact Selector for dotnet/sdk.
//
// Combines:
//   1. Automatic static MSBuild dependency graph (<ProjectReference>, <Compile Include>,
//      <EmbeddedResource Include>, <AdditionalContent Include>, <None Include>, <Content Include>,
//      <Import>, .shproj/.projitems, and ancestor Directory.Build.{props,targets}) with full
//      transitive reverse-dependency closure.
//   2. Audited runtime SDK-surface rules (eng/ci/test-impact-manifest.json) covering out-of-process
//      integration tests that invoke the built redist SDK without a static ProjectReference.
//   3. Dynamic TestAssets scanning (with fail-safe superset fallback for shared/dynamic assets).
//   4. Self-enforcing soundness checks (--verify-completeness) that fail CI if any test project
//      discovered under test/UnitTests.proj is unclassified or any source area is unmapped.
//
// Usage:
//   dotnet run scripts/SelectAffectedTests.cs -- --verify-completeness [--repo-root <path>]
//   dotnet run scripts/SelectAffectedTests.cs -- --commit <sha> [--output-json <path>] [--include-aot]
//   dotnet run scripts/SelectAffectedTests.cs -- --base-ref <ref> [--output-json <path>] [--github-output <path>]
//   dotnet run scripts/SelectAffectedTests.cs -- --changed-files "a;b;c" [--output-json <path>]

using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
var repoRootArg = GetArg(cliArgs, "--repo-root");
var manifestArg = GetArg(cliArgs, "--manifest");
var commitArg = GetArg(cliArgs, "--commit");
var baseRefArg = GetArg(cliArgs, "--base-ref");
var targetBranchArg = GetArg(cliArgs, "--target-branch");
var changedFilesArg = GetArg(cliArgs, "--changed-files");
var changedFilesFileArg = GetArg(cliArgs, "--changed-files-file");
var outputJsonArg = GetArg(cliArgs, "--output-json");
var githubOutputArg = GetArg(cliArgs, "--github-output");
bool verifyCompleteness = HasFlag(cliArgs, "--verify-completeness");
bool includeAot = HasFlag(cliArgs, "--include-aot");
bool includeFullFramework = HasFlag(cliArgs, "--include-full-framework");
bool quiet = HasFlag(cliArgs, "--quiet");

string repoRoot = ResolveRepoRoot(repoRootArg);
string manifestPath = manifestArg is not null
    ? Path.GetFullPath(manifestArg)
    : Path.Combine(repoRoot, "eng", "ci", "test-impact-manifest.json");

if (!File.Exists(manifestPath))
{
    Console.Error.WriteLine($"Error: Manifest not found at '{manifestPath}'.");
    return 1;
}

var jsonContext = new SelectorJsonContext(new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
});

Manifest manifest;
try
{
    manifest = JsonSerializer.Deserialize(File.ReadAllText(manifestPath), jsonContext.Manifest)
        ?? throw new InvalidOperationException("Manifest deserialized to null.");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error parsing manifest '{manifestPath}': {ex.Message}");
    return 1;
}

// Always validate manifest completeness when --verify-completeness is requested.
if (verifyCompleteness)
{
    var errors = VerifyManifestCompleteness(repoRoot, manifest);
    if (errors.Count > 0)
    {
        Console.Error.WriteLine($"FAIL: Test impact manifest completeness verification failed with {errors.Count} error(s):");
        foreach (var err in errors)
        {
            Console.Error.WriteLine($"  - {err}");
        }
        return 1;
    }

    var discoveredCount = DiscoverAllTestProjects(repoRoot).Count;
    Console.WriteLine($"PASS: Manifest completeness verified ({manifest.TestProjects.Count} active/opt-in + {manifest.ExcludedFromDefaultCi.Count} excluded = {discoveredCount} discovered test projects, {manifest.Surfaces.Count} surfaces).");

    if (commitArg is null && baseRefArg is null && targetBranchArg is null && changedFilesArg is null && changedFilesFileArg is null)
    {
        return 0;
    }
}

// Resolve changed files from one of the input sources.
var (changedFiles, diffSource, diffOk) = ResolveChangedFiles(repoRoot, commitArg, baseRefArg, targetBranchArg, changedFilesArg, changedFilesFileArg);

// Build the static MSBuild dependency graph across the entire repository.
var graph = BuildMsBuildGraph(repoRoot);

// Compute selection with full auditable reasons.
var selection = SelectTests(repoRoot, manifest, graph, changedFiles, diffSource, diffOk, includeAot, includeFullFramework);

if (!quiet)
{
    Console.WriteLine($"Diff source: {selection.DiffSource} ({selection.ChangedFiles.Count} changed file(s))");
    Console.WriteLine($"Static graph: {graph.Projects.Count} projects, {graph.ForwardEdgesCount} ProjectReference edges, {graph.ExplicitIncludeCount} explicit file/glob includes, {graph.ImportEdgesCount} MSBuild imports");
    Console.WriteLine($"FallbackAll: {selection.FallbackAll}{(selection.FallbackReasons.Count > 0 ? $" ({string.Join("; ", selection.FallbackReasons)})" : "")}");
    Console.WriteLine($"RequiresRedistBuild: {selection.RequiresRedistBuild}");
    Console.WriteLine($"AffectedSourceProjects: {selection.AffectedSourceProjects.Count}");
    Console.WriteLine($"AffectedTestProjects: {selection.AffectedTestProjects.Count}");
    foreach (var tp in selection.AffectedTestProjects)
    {
        var reasons = selection.Reasons.TryGetValue(tp, out var list) ? string.Join(" | ", list.Take(2)) : "";
        Console.WriteLine($"  - {tp}  [{reasons}]");
    }
}

var outputJsonText = JsonSerializer.Serialize(selection, jsonContext.SelectionResult);
if (!string.IsNullOrEmpty(outputJsonArg))
{
    var dir = Path.GetDirectoryName(Path.GetFullPath(outputJsonArg));
    if (!string.IsNullOrEmpty(dir))
    {
        Directory.CreateDirectory(dir);
    }
    File.WriteAllText(outputJsonArg, outputJsonText + Environment.NewLine, new UTF8Encoding(false));
}

if (!string.IsNullOrEmpty(githubOutputArg))
{
    var lines = new List<string>
    {
        $"requires_redist_build={(selection.RequiresRedistBuild ? "true" : "false")}",
        $"fallback_all={(selection.FallbackAll ? "true" : "false")}",
        $"selected_count={selection.AffectedTestProjects.Count}",
        $"has_tests={(selection.AffectedTestProjects.Count > 0 ? "true" : "false")}"
    };
    if (!string.IsNullOrEmpty(outputJsonArg))
    {
        lines.Add($"selection_json_path={outputJsonArg}");
    }
    File.AppendAllLines(githubOutputArg, lines, new UTF8Encoding(false));
}

return 0;

// ============================================================================
// Completeness Verification (--verify-completeness)
// ============================================================================

static List<string> VerifyManifestCompleteness(string repoRoot, Manifest manifest)
{
    var errors = new List<string>();

    // 1. Discover ALL test projects matching test/UnitTests.proj patterns (plus AoT / net472 / disabled).
    var discovered = DiscoverAllTestProjects(repoRoot);
    var manifestActive = new HashSet<string>(manifest.TestProjects.Keys, StringComparer.OrdinalIgnoreCase);
    var manifestExcluded = new HashSet<string>(manifest.ExcludedFromDefaultCi.Keys, StringComparer.OrdinalIgnoreCase);

    foreach (var proj in discovered)
    {
        if (!manifestActive.Contains(proj) && !manifestExcluded.Contains(proj))
        {
            errors.Add($"Unclassified test project discovered in repo: '{proj}'. Add it to testProjects or excludedFromDefaultCi in eng/ci/test-impact-manifest.json.");
        }
    }

    // 2. Every manifest test project must exist on disk and reference a valid surface.
    foreach (var (proj, meta) in manifest.TestProjects)
    {
        if (!File.Exists(Path.Combine(repoRoot, proj.Replace('/', Path.DirectorySeparatorChar))))
        {
            errors.Add($"Stale testProjects entry '{proj}': file does not exist on disk.");
        }

        if (string.IsNullOrWhiteSpace(meta.Surface) || !manifest.Surfaces.ContainsKey(meta.Surface))
        {
            errors.Add($"testProjects entry '{proj}' references unknown surface '{meta.Surface}'.");
        }

        if (meta.Platforms is null || meta.Platforms.Count == 0)
        {
            errors.Add($"testProjects entry '{proj}' must specify at least one platform.");
        }
    }

    foreach (var (proj, reason) in manifest.ExcludedFromDefaultCi)
    {
        if (!File.Exists(Path.Combine(repoRoot, proj.Replace('/', Path.DirectorySeparatorChar))))
        {
            errors.Add($"Stale excludedFromDefaultCi entry '{proj}': file does not exist on disk.");
        }
        if (string.IsNullOrWhiteSpace(reason))
        {
            errors.Add($"excludedFromDefaultCi entry '{proj}' must document a non-empty reason.");
        }
    }

    // 3. Every test referenced by a surface must exist in testProjects.
    foreach (var (surfaceName, surface) in manifest.Surfaces)
    {
        foreach (var tp in surface.Tests)
        {
            if (!manifestActive.Contains(tp))
            {
                errors.Add($"Surface '{surfaceName}' references '{tp}' which is not listed in testProjects.");
            }
        }
    }

    // 4. Every top-level directory under src/ and template_feed/ must be covered by either
    //    a surface pathPattern or a globalFallbackPattern.
    foreach (var topDir in new[] { "src", "template_feed" })
    {
        var fullTopDir = Path.Combine(repoRoot, topDir);
        if (!Directory.Exists(fullTopDir))
        {
            continue;
        }
        foreach (var subDir in Directory.EnumerateDirectories(fullTopDir))
        {
            var relSample = NormalizeRel(repoRoot, Path.Combine(subDir, "__probe__.cs"));
            bool inGlobal = manifest.GlobalFallbackPatterns.Any(p => GlobMatches(relSample, p));
            bool inSurface = manifest.Surfaces.Values.Any(s => s.PathPatterns.Any(p => GlobMatches(relSample, p)));
            if (!inGlobal && !inSurface)
            {
                // For src/Cli, check immediate child directories instead.
                var relDir = NormalizeRel(repoRoot, subDir);
                if (string.Equals(relDir, "src/Cli", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(relDir, "src/Tasks", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var nestedDir in Directory.EnumerateDirectories(subDir))
                    {
                        var nestedSample = NormalizeRel(repoRoot, Path.Combine(nestedDir, "__probe__.cs"));
                        bool nestedGlobal = manifest.GlobalFallbackPatterns.Any(p => GlobMatches(nestedSample, p));
                        bool nestedSurface = manifest.Surfaces.Values.Any(s => s.PathPatterns.Any(p => GlobMatches(nestedSample, p)));
                        if (!nestedGlobal && !nestedSurface)
                        {
                            errors.Add($"Source area '{NormalizeRel(repoRoot, nestedDir)}' is not covered by any surface or globalFallbackPattern.");
                        }
                    }
                }
                else
                {
                    errors.Add($"Source area '{relDir}' is not covered by any surface or globalFallbackPattern.");
                }
            }
        }
    }

    // 5. Cross-check test/UnitTests.proj exists so our discovery stays aligned with the canonical list.
    if (!File.Exists(Path.Combine(repoRoot, "test", "UnitTests.proj")))
    {
        errors.Add("Expected test/UnitTests.proj to exist.");
    }

    return errors;
}

static List<string> DiscoverAllTestProjects(string repoRoot)
{
    var results = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    var testDir = Path.Combine(repoRoot, "test");
    if (Directory.Exists(testDir))
    {
        foreach (var file in Directory.EnumerateFiles(testDir, "*.csproj", SearchOption.AllDirectories))
        {
            var rel = NormalizeRel(repoRoot, file);
            if (IsExcludedAssetOrGeneratedPath(rel))
            {
                continue;
            }
            if (rel.EndsWith(".Tests.csproj", StringComparison.OrdinalIgnoreCase) ||
                rel.EndsWith("UnitTests.csproj", StringComparison.OrdinalIgnoreCase) ||
                rel.EndsWith("IntegrationTests.csproj", StringComparison.OrdinalIgnoreCase))
            {
                results.Add(rel);
            }
        }
    }

    var netAnalyzersTestsDir = Path.Combine(repoRoot, "src", "Microsoft.CodeAnalysis.NetAnalyzers", "tests");
    if (Directory.Exists(netAnalyzersTestsDir))
    {
        foreach (var file in Directory.EnumerateFiles(netAnalyzersTestsDir, "*Tests.csproj", SearchOption.AllDirectories))
        {
            var rel = NormalizeRel(repoRoot, file);
            if (!IsExcludedAssetOrGeneratedPath(rel))
            {
                results.Add(rel);
            }
        }
    }

    return results.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
}

// ============================================================================
// Automatic Static MSBuild Dependency Graph
// ============================================================================

static MsBuildGraph BuildMsBuildGraph(string repoRoot)
{
    var graph = new MsBuildGraph();
    var scanRoots = new[] { "src", "test", "template_feed", "eng" };
    var projectExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".csproj", ".vbproj", ".shproj", ".proj" };

    // 1. Discover all MSBuild project files (excluding TestAssets, Snapshots, Approvals, obj, bin).
    var allProjectFiles = new List<string>();
    foreach (var rootName in scanRoots)
    {
        var fullRoot = Path.Combine(repoRoot, rootName);
        if (!Directory.Exists(fullRoot))
        {
            continue;
        }
        foreach (var file in Directory.EnumerateFiles(fullRoot, "*.*proj", SearchOption.AllDirectories))
        {
            var ext = Path.GetExtension(file);
            if (!projectExtensions.Contains(ext))
            {
                continue;
            }
            var rel = NormalizeRel(repoRoot, file);
            if (IsExcludedAssetOrGeneratedPath(rel))
            {
                continue;
            }
            allProjectFiles.Add(rel);
        }
    }

    allProjectFiles.Sort(StringComparer.OrdinalIgnoreCase);

    foreach (var relProj in allProjectFiles)
    {
        var dir = GetDirectoryPart(relProj);
        var node = new ProjectNode(relProj, dir);
        graph.Projects[relProj] = node;
    }

    // Track project directories sorted longest-first for accurate implicit ownership lookup.
    graph.ProjectDirsLongestFirst = graph.Projects.Values
        .GroupBy(p => p.Directory, StringComparer.OrdinalIgnoreCase)
        .Select(g => (Dir: g.Key, Projects: g.Select(x => x.RelativePath).ToList()))
        .OrderByDescending(x => x.Dir.Length)
        .ToList();

    var xmlCache = new Dictionary<string, XDocument?>(StringComparer.OrdinalIgnoreCase);

    // 2. Parse each project file + ancestor Directory.Build.{props,targets} + recursive <Import> chain.
    foreach (var node in graph.Projects.Values)
    {
        var props = CreateBaseProperties(repoRoot, node.RelativePath);
        var visitedImports = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Include implicit ancestor Directory.Build.props (outermost -> innermost).
        var ancestorProps = CollectAncestorFiles(repoRoot, node.Directory, "Directory.Build.props");
        foreach (var anc in ancestorProps)
        {
            ParseMsBuildFileRecursive(repoRoot, anc, node, props, visitedImports, xmlCache, graph, isRootProject: false);
        }

        // Parse the project file itself.
        ParseMsBuildFileRecursive(repoRoot, node.RelativePath, node, props, visitedImports, xmlCache, graph, isRootProject: true);

        // Include implicit ancestor Directory.Build.targets (innermost -> outermost).
        var ancestorTargets = CollectAncestorFiles(repoRoot, node.Directory, "Directory.Build.targets");
        ancestorTargets.Reverse();
        foreach (var anc in ancestorTargets)
        {
            ParseMsBuildFileRecursive(repoRoot, anc, node, props, visitedImports, xmlCache, graph, isRootProject: false);
        }
    }

    return graph;
}

static Dictionary<string, string> CreateBaseProperties(string repoRoot, string relProj)
{
    var fullRoot = repoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/') + "/";
    var fullProjDir = Path.GetDirectoryName(Path.Combine(repoRoot, relProj.Replace('/', Path.DirectorySeparatorChar)))!
        .Replace('\\', '/').TrimEnd('/') + "/";

    return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["RepoRoot"] = fullRoot,
        ["RepositoryEngineeringDir"] = fullRoot + "eng/",
        ["SdkSrcRoot"] = fullRoot + "src/",
        ["TemplateEngSrcDir"] = fullRoot + "src/TemplateEngine/",
        ["TemplateEngTestDir"] = fullRoot + "test/TemplateEngine/",
        ["TemplateEngTestAssetsDir"] = fullRoot + "test/TestAssets/TestPackages/TemplateEngine/",
        ["MSBuildProjectDirectory"] = fullProjDir,
        ["MSBuildThisFileDirectory"] = fullProjDir
    };
}

static List<string> CollectAncestorFiles(string repoRoot, string projectDir, string fileName)
{
    var found = new List<string>();
    var current = projectDir;
    while (true)
    {
        var candidate = string.IsNullOrEmpty(current) ? fileName : $"{current}/{fileName}";
        var full = Path.Combine(repoRoot, candidate.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(full))
        {
            found.Add(candidate);
        }

        if (string.IsNullOrEmpty(current))
        {
            break;
        }
        var slash = current.LastIndexOf('/');
        current = slash >= 0 ? current[..slash] : "";
    }

    found.Reverse(); // outermost first
    return found;
}

static void ParseMsBuildFileRecursive(
    string repoRoot,
    string relFile,
    ProjectNode owner,
    Dictionary<string, string> props,
    HashSet<string> visitedImports,
    Dictionary<string, XDocument?> xmlCache,
    MsBuildGraph graph,
    bool isRootProject)
{
    if (!visitedImports.Add(relFile))
    {
        return;
    }

    var fullPath = Path.Combine(repoRoot, relFile.Replace('/', Path.DirectorySeparatorChar));
    if (!File.Exists(fullPath))
    {
        return;
    }

    if (!isRootProject)
    {
        owner.ImportedFiles.Add(relFile);
        if (!graph.ImportToProjects.TryGetValue(relFile, out var set))
        {
            set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            graph.ImportToProjects[relFile] = set;
        }
        if (set.Add(owner.RelativePath))
        {
            graph.ImportEdgesCount++;
        }
    }

    if (!xmlCache.TryGetValue(relFile, out var doc))
    {
        try
        {
            doc = XDocument.Load(fullPath, LoadOptions.None);
        }
        catch
        {
            doc = null;
        }
        xmlCache[relFile] = doc;
    }

    if (doc?.Root is null)
    {
        return;
    }

    var fileDir = (Path.GetDirectoryName(fullPath) ?? repoRoot).Replace('\\', '/').TrimEnd('/') + "/";
    var prevThisDir = props["MSBuildThisFileDirectory"];
    props["MSBuildThisFileDirectory"] = fileDir;

    try
    {
        foreach (var element in doc.Root.Elements())
        {
            var localName = element.Name.LocalName;

            if (localName.Equals("PropertyGroup", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var propElem in element.Elements())
                {
                    var pName = propElem.Name.LocalName;
                    var rawVal = propElem.Value?.Trim();
                    if (string.IsNullOrEmpty(rawVal))
                    {
                        continue;
                    }
                    var expanded = ExpandMsBuildExpression(rawVal, props, repoRoot, fileDir);
                    if (!expanded.Contains("$(", StringComparison.Ordinal))
                    {
                        props[pName] = expanded;
                    }
                }
            }
            else if (localName.Equals("Import", StringComparison.OrdinalIgnoreCase))
            {
                // Skip external SDK imports (<Import Project="Sdk.props" Sdk="..." />).
                if (element.Attribute("Sdk") is not null)
                {
                    continue;
                }
                var projAttr = element.Attribute("Project")?.Value;
                if (string.IsNullOrWhiteSpace(projAttr))
                {
                    continue;
                }
                var resolved = ResolveMsBuildPath(repoRoot, fileDir, projAttr, props);
                if (resolved is not null && File.Exists(Path.Combine(repoRoot, resolved.Replace('/', Path.DirectorySeparatorChar))))
                {
                    ParseMsBuildFileRecursive(repoRoot, resolved, owner, props, visitedImports, xmlCache, graph, isRootProject: false);
                }
            }
            else if (localName.Equals("ItemGroup", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var item in element.Elements())
                {
                    var itemType = item.Name.LocalName;
                    var includeAttr = item.Attribute("Include")?.Value;
                    if (string.IsNullOrWhiteSpace(includeAttr))
                    {
                        continue;
                    }

                    if (itemType.Equals("ProjectReference", StringComparison.OrdinalIgnoreCase))
                    {
                        bool refOutputAssemblyFalse = string.Equals(
                            GetAttrOrChild(item, "ReferenceOutputAssembly"),
                            "false",
                            StringComparison.OrdinalIgnoreCase);
                        string? outputItemType = GetAttrOrChild(item, "OutputItemType");
                        string? aliases = GetAttrOrChild(item, "Aliases");
                        bool packAsAnalyzer = string.Equals(
                            GetAttrOrChild(item, "PackAsAnalyzer"),
                            "true",
                            StringComparison.OrdinalIgnoreCase);

                        // Build-ordering / packaging-only references do NOT imply code-level transitive propagation,
                        // EXCEPT when OutputItemType="AdditionalContent" (e.g., WasmSdk ships HotReloadAgent.WebAssembly.Browser).
                        bool isPackagingOrOrderingOnly =
                            (refOutputAssemblyFalse && !string.Equals(outputItemType, "AdditionalContent", StringComparison.OrdinalIgnoreCase))
                            || string.Equals(aliases, "unused", StringComparison.OrdinalIgnoreCase)
                            || packAsAnalyzer
                            || owner.RelativePath.Equals("src/Layout/redist/redist.csproj", StringComparison.OrdinalIgnoreCase);

                        foreach (var part in includeAttr.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var expandedPattern = ResolveMsBuildPath(repoRoot, fileDir, part, props);
                            if (expandedPattern is null)
                            {
                                continue;
                            }

                            var matchedProjects = ExpandProjectReferenceTargets(expandedPattern, graph);
                            foreach (var targetProj in matchedProjects)
                            {
                                if (owner.RelativePath.Equals("src/Layout/redist/redist.csproj", StringComparison.OrdinalIgnoreCase))
                                {
                                    graph.RedistReferencedProjects.Add(targetProj);
                                    continue;
                                }

                                if (isPackagingOrOrderingOnly)
                                {
                                    continue;
                                }

                                if (!graph.ReverseProjectDeps.TryGetValue(targetProj, out var dependents))
                                {
                                    dependents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                                    graph.ReverseProjectDeps[targetProj] = dependents;
                                }
                                if (dependents.Add(owner.RelativePath))
                                {
                                    graph.ForwardEdgesCount++;
                                }
                            }
                        }
                    }
                    else if (itemType.Equals("Compile", StringComparison.OrdinalIgnoreCase) ||
                             itemType.Equals("EmbeddedResource", StringComparison.OrdinalIgnoreCase) ||
                             itemType.Equals("AdditionalContent", StringComparison.OrdinalIgnoreCase) ||
                             itemType.Equals("None", StringComparison.OrdinalIgnoreCase) ||
                             itemType.Equals("Content", StringComparison.OrdinalIgnoreCase) ||
                             itemType.Equals("AdditionalFiles", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var part in includeAttr.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            var expanded = ResolveMsBuildPath(repoRoot, fileDir, part, props);
                            if (expanded is null)
                            {
                                continue;
                            }

                            // Only record explicit patterns that reach OUTSIDE the project's own directory
                            // (or originate from an imported file like .projitems / AotSourceFiles.props)
                            // since the project already implicitly owns its own directory.
                            bool outsideOwnDir = string.IsNullOrEmpty(owner.Directory)
                                || !expanded.StartsWith(owner.Directory + "/", StringComparison.OrdinalIgnoreCase);

                            if (outsideOwnDir || !isRootProject)
                            {
                                if (owner.ExplicitIncludes.Add(expanded))
                                {
                                    graph.ExplicitIncludeCount++;
                                }
                            }
                        }
                    }
                }
            }
        }
    }
    finally
    {
        props["MSBuildThisFileDirectory"] = prevThisDir;
    }
}

static string? GetAttrOrChild(XElement item, string name)
{
    var attr = item.Attribute(name)?.Value;
    if (attr is not null)
    {
        return attr.Trim();
    }
    var child = item.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
    return child?.Value?.Trim();
}

static List<string> ExpandProjectReferenceTargets(string pattern, MsBuildGraph graph)
{
    if (pattern.IndexOfAny(['*', '?']) < 0)
    {
        return graph.Projects.ContainsKey(pattern) ? [pattern] : [];
    }

    return graph.Projects.Keys
        .Where(p => GlobMatches(p, pattern))
        .ToList();
}

static string ExpandMsBuildExpression(string raw, Dictionary<string, string> props, string repoRoot, string currentFileDir)
{
    string value = raw.Trim();

    // Handle $([MSBuild]::GetPathOfFileAbove('file', '$(MSBuildThisFileDirectory)../'))
    var getPathAboveMatch = Regex.Match(
        value,
        @"^\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*['""]([^'""]+)['""]\s*(?:,\s*['""]([^'""]+)['""])?\s*\)\)$",
        RegexOptions.IgnoreCase);
    if (getPathAboveMatch.Success)
    {
        var targetFile = getPathAboveMatch.Groups[1].Value;
        var startRaw = getPathAboveMatch.Groups[2].Success ? getPathAboveMatch.Groups[2].Value : currentFileDir;
        var startExpanded = SubstituteProperties(startRaw, props);
        var startFull = Path.IsPathRooted(startExpanded)
            ? Path.GetFullPath(startExpanded)
            : Path.GetFullPath(Path.Combine(currentFileDir, startExpanded));
        var dir = Directory.Exists(startFull) ? startFull : Path.GetDirectoryName(startFull);
        var rootFull = Path.GetFullPath(repoRoot);
        while (!string.IsNullOrEmpty(dir) && dir.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
        {
            var probe = Path.Combine(dir, targetFile);
            if (File.Exists(probe))
            {
                return probe.Replace('\\', '/');
            }
            if (string.Equals(dir.TrimEnd(Path.DirectorySeparatorChar), rootFull.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            dir = Path.GetDirectoryName(dir);
        }
        return value;
    }

    // Handle $([MSBuild]::NormalizeDirectory(...)) and $([MSBuild]::NormalizePath(...))
    var normMatch = Regex.Match(
        value,
        @"^\$\(\[MSBuild\]::Normalize(Directory|Path)\((.+)\)\)$",
        RegexOptions.IgnoreCase);
    if (normMatch.Success)
    {
        bool isDir = normMatch.Groups[1].Value.Equals("Directory", StringComparison.OrdinalIgnoreCase);
        var innerArgs = normMatch.Groups[2].Value
            .Split(',')
            .Select(a => SubstituteProperties(a.Trim().Trim('\'', '"'), props))
            .ToArray();
        if (innerArgs.All(a => !a.Contains("$(", StringComparison.Ordinal)))
        {
            try
            {
                var combined = Path.Combine(innerArgs);
                var normalized = Path.GetFullPath(combined).Replace('\\', '/');
                if (isDir && !normalized.EndsWith('/'))
                {
                    normalized += "/";
                }
                return normalized;
            }
            catch
            {
                return value;
            }
        }
    }

    return SubstituteProperties(value, props);
}

static string SubstituteProperties(string input, Dictionary<string, string> props)
{
    string current = input;
    for (int pass = 0; pass < 5; pass++)
    {
        string next = Regex.Replace(current, @"\$\(([A-Za-z_][A-Za-z0-9_]*)\)", m =>
        {
            var key = m.Groups[1].Value;
            return props.TryGetValue(key, out var val) ? val : m.Value;
        });
        if (next == current)
        {
            break;
        }
        current = next;
    }
    return current;
}

static string? ResolveMsBuildPath(string repoRoot, string currentFileDir, string rawPath, Dictionary<string, string> props)
{
    var expanded = ExpandMsBuildExpression(rawPath, props, repoRoot, currentFileDir);
    if (expanded.Contains("$(", StringComparison.Ordinal) ||
        expanded.Contains("@(", StringComparison.Ordinal) ||
        expanded.Contains("%(", StringComparison.Ordinal))
    {
        return null;
    }

    // Preserve glob wildcards while normalizing relative directory segments.
    expanded = expanded.Replace('\\', '/');
    var firstWildcard = expanded.IndexOfAny(['*', '?']);
    string prefix;
    string suffix;
    if (firstWildcard >= 0)
    {
        var lastSlashBeforeWildcard = expanded.LastIndexOf('/', firstWildcard);
        if (lastSlashBeforeWildcard >= 0)
        {
            prefix = expanded[..(lastSlashBeforeWildcard + 1)];
            suffix = expanded[(lastSlashBeforeWildcard + 1)..];
        }
        else
        {
            prefix = "";
            suffix = expanded;
        }
    }
    else
    {
        prefix = expanded;
        suffix = "";
    }

    string fullPrefix;
    try
    {
        var combined = string.IsNullOrEmpty(prefix)
            ? currentFileDir
            : (Path.IsPathRooted(prefix) ? prefix : Path.Combine(currentFileDir, prefix));
        fullPrefix = Path.GetFullPath(combined);
    }
    catch
    {
        return null;
    }

    var fullRepoRoot = Path.GetFullPath(repoRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    if (!fullPrefix.StartsWith(fullRepoRoot, StringComparison.OrdinalIgnoreCase))
    {
        return null;
    }

    var relPrefix = Path.GetRelativePath(fullRepoRoot, fullPrefix).Replace('\\', '/');
    if (relPrefix == ".")
    {
        relPrefix = "";
    }

    var result = string.IsNullOrEmpty(suffix)
        ? relPrefix
        : (string.IsNullOrEmpty(relPrefix) ? suffix : $"{relPrefix.TrimEnd('/')}/{suffix}");

    return result.TrimStart('/');
}

// ============================================================================
// Core Selection Logic (Graph + Surfaces + TestAssets + Fail-Safe Fallback)
// ============================================================================

static SelectionResult SelectTests(
    string repoRoot,
    Manifest manifest,
    MsBuildGraph graph,
    List<string> changedFiles,
    string diffSource,
    bool diffOk,
    bool includeAot,
    bool includeFullFramework)
{
    var allEligibleTests = manifest.TestProjects
        .Where(kv =>
            (includeAot || !string.Equals(kv.Value.OptInCategory, "aot", StringComparison.OrdinalIgnoreCase)) &&
            (includeFullFramework || !kv.Value.FullFrameworkOnly))
        .Select(kv => kv.Key)
        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
        .ToList();

    var allManifestTestsSet = new HashSet<string>(manifest.TestProjects.Keys, StringComparer.OrdinalIgnoreCase);
    var excludedSet = new HashSet<string>(manifest.ExcludedFromDefaultCi.Keys, StringComparer.OrdinalIgnoreCase);

    var selectedTests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var reasons = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var affectedSourceProjects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var fallbackReasons = new List<string>();
    bool fallbackAll = false;

    void AddTest(string testProj, string reason)
    {
        if (excludedSet.Contains(testProj))
        {
            return;
        }
        if (!manifest.TestProjects.TryGetValue(testProj, out var meta))
        {
            return;
        }
        if (!includeAot && string.Equals(meta.OptInCategory, "aot", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        if (!includeFullFramework && meta.FullFrameworkOnly)
        {
            return;
        }
        selectedTests.Add(testProj);
        if (!reasons.TryGetValue(testProj, out var list))
        {
            list = new List<string>();
            reasons[testProj] = list;
        }
        if (!list.Contains(reason, StringComparer.Ordinal))
        {
            list.Add(reason);
        }
    }

    if (!diffOk)
    {
        fallbackAll = true;
        fallbackReasons.Add("Unable to determine changed files from git (safe fallback to ALL tests).");
    }
    else if (changedFiles.Count == 0)
    {
        // Zero changed files (e.g., empty diff) -> 0 tests cleanly.
        return new SelectionResult(
            DiffSource: diffSource,
            ChangedFiles: changedFiles,
            RequiresRedistBuild: false,
            FallbackAll: false,
            FallbackReasons: fallbackReasons,
            AffectedSourceProjects: [],
            AffectedTestProjects: [],
            Reasons: reasons);
    }

    // Track per-file coverage so any unrecognized non-doc code file triggers fail-safe fallback!
    var directSeedProjects = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var directFileSurfaces = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var testAssetReferenceIndex = new Lazy<Dictionary<string, HashSet<string>>>(() => BuildTestAssetUsageIndex(repoRoot, allManifestTestsSet));

    foreach (var rawFile in changedFiles)
    {
        var file = rawFile.Replace('\\', '/').TrimStart('/');

        // 1. Check global fallback triggers FIRST (takes precedence over everything).
        var matchedGlobal = manifest.GlobalFallbackPatterns.FirstOrDefault(p => GlobMatches(file, p));
        if (matchedGlobal is not null)
        {
            fallbackAll = true;
            fallbackReasons.Add($"Global trigger: '{file}' matched '{matchedGlobal}'");
            continue;
        }

        // 2. Check docs/workflow-only paths (unless carved out by docsOnlyExceptions).
        bool isDocsException = manifest.DocsOnlyExceptions.Any(p => GlobMatches(file, p));
        bool isDocsOnly = !isDocsException && manifest.DocsOnlyPatterns.Any(p => GlobMatches(file, p));
        if (isDocsOnly)
        {
            continue;
        }

        bool fileAccountedFor = false;

        // 3. Check infrastructure script changes (runs Microsoft.NET.Infrastructure.Tests).
        var matchedInfra = manifest.InfrastructureTestPatterns.FirstOrDefault(p => GlobMatches(file, p));
        if (matchedInfra is not null)
        {
            AddTest(
                "test/Microsoft.NET.Infrastructure.Tests/Microsoft.NET.Infrastructure.Tests.csproj",
                $"infra-pattern: '{file}' matched '{matchedInfra}'");
            fileAccountedFor = true;
        }

        // 4. Check test/TestAssets/** changes.
        if (file.StartsWith("test/TestAssets/", StringComparison.OrdinalIgnoreCase))
        {
            bool handledAsset = HandleTestAssetChange(file, manifest, testAssetReferenceIndex.Value, AddTest, out var assetFallbackReason);
            if (handledAsset)
            {
                fileAccountedFor = true;
            }
            else if (assetFallbackReason is not null)
            {
                fallbackAll = true;
                fallbackReasons.Add(assetFallbackReason);
                fileAccountedFor = true;
            }
        }

        // 5. Static MSBuild graph direct ownership:
        //    (a) project directly owning the directory containing 'file'
        //    (b) any project explicitly including 'file' via <Compile/EmbeddedResource/AdditionalContent/None/Content Include>
        //    (c) any project importing 'file' (.props/.targets/.projitems/.shproj)
        var directOwners = FindDirectProjectOwners(file, graph);
        foreach (var (proj, edgeReason) in directOwners)
        {
            fileAccountedFor = true;
            if (!directSeedProjects.TryGetValue(proj, out var seedReasons))
            {
                seedReasons = new List<string>();
                directSeedProjects[proj] = seedReasons;
            }
            seedReasons.Add(edgeReason);
        }

        // 6. Direct changed-file match against audited runtime SDK surfaces.
        foreach (var (surfaceName, surface) in manifest.Surfaces)
        {
            if (surface.PathPatterns.Any(p => GlobMatches(file, p)))
            {
                fileAccountedFor = true;
                directFileSurfaces.Add(surfaceName);
                foreach (var tp in surface.Tests)
                {
                    AddTest(tp, $"surface({surfaceName}): changed file '{file}'");
                }
            }
        }

        // 7. FAIL-SAFE DEFAULT: any non-doc file outside proven-isolated areas forces ALL tests!
        if (!fileAccountedFor)
        {
            fallbackAll = true;
            fallbackReasons.Add($"Unrecognized path (fail-safe): '{file}' is not mapped to any project, surface, or docs-only pattern.");
        }
    }

    // 8. Transitive reverse-dependency BFS across the static MSBuild graph.
    var visitedProj = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    var queue = new Queue<(string Project, string Chain)>();

    foreach (var (seedProj, seedReasons) in directSeedProjects)
    {
        var chain = seedReasons[0];
        if (!visitedProj.ContainsKey(seedProj))
        {
            visitedProj[seedProj] = chain;
            queue.Enqueue((seedProj, chain));
        }
    }

    while (queue.Count > 0)
    {
        var (currentProj, chain) = queue.Dequeue();

        // Classify whether this is a test project or a source/helper project.
        if (allManifestTestsSet.Contains(currentProj))
        {
            AddTest(currentProj, $"static-graph: {chain}");
        }
        else if (currentProj.StartsWith("src/", StringComparison.OrdinalIgnoreCase) ||
                 currentProj.StartsWith("template_feed/", StringComparison.OrdinalIgnoreCase))
        {
            affectedSourceProjects.Add(currentProj);

            // Also apply runtime surface rules for every transitively affected source project!
            // (Skip matchChangedFilesOnly surfaces like NetAnalyzersPackaging which only fire on direct file edits.)
            foreach (var (surfaceName, surface) in manifest.Surfaces)
            {
                if (surface.MatchChangedFilesOnly)
                {
                    continue;
                }
                if (surface.PathPatterns.Any(p => GlobMatches(currentProj, p)))
                {
                    foreach (var tp in surface.Tests)
                    {
                        AddTest(tp, $"surface({surfaceName}) via affected project '{currentProj}'");
                    }
                }
            }
        }

        // Propagate to reverse dependents (<ProjectReference>).
        if (graph.ReverseProjectDeps.TryGetValue(currentProj, out var dependents))
        {
            foreach (var dep in dependents)
            {
                if (!visitedProj.ContainsKey(dep))
                {
                    var nextChain = $"{chain} -> {dep}";
                    visitedProj[dep] = nextChain;
                    queue.Enqueue((dep, nextChain));
                }
            }
        }
    }

    // 9. Special guard: if a changed file was in src/Common/** or src/Tasks/Common/** and NO project explicitly included it, fail safe!
    foreach (var rawFile in changedFiles)
    {
        var file = rawFile.Replace('\\', '/').TrimStart('/');
        if ((file.StartsWith("src/Common/", StringComparison.OrdinalIgnoreCase) ||
             file.StartsWith("src/Tasks/Common/", StringComparison.OrdinalIgnoreCase)) &&
            !directSeedProjects.Values.Any(list => list.Any(r => r.Contains(file, StringComparison.OrdinalIgnoreCase))))
        {
            fallbackAll = true;
            fallbackReasons.Add($"Shared common file '{file}' had no explicit static consumer (fail-safe).");
        }
    }

    // 10. If fallbackAll was triggered, select ALL eligible test projects cleanly.
    if (fallbackAll)
    {
        var fallbackSummary = string.Join("; ", fallbackReasons);
        foreach (var tp in allEligibleTests)
        {
            AddTest(tp, $"fallback-all: {fallbackSummary}");
        }
    }

    var finalTests = selectedTests.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    bool requiresRedistBuild = fallbackAll ||
        finalTests.Any(tp => manifest.TestProjects.TryGetValue(tp, out var meta) && meta.RequiresRedistBuild);

    var orderedReasons = reasons
        .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(
            kv => kv.Key,
            kv => kv.Value
                .OrderBy(r => r.StartsWith("static-graph:", StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(r => r, StringComparer.Ordinal)
                .ToList(),
            StringComparer.OrdinalIgnoreCase);

    return new SelectionResult(
        DiffSource: diffSource,
        ChangedFiles: changedFiles,
        RequiresRedistBuild: requiresRedistBuild,
        FallbackAll: fallbackAll,
        FallbackReasons: fallbackReasons,
        AffectedSourceProjects: affectedSourceProjects.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
        AffectedTestProjects: finalTests,
        Reasons: orderedReasons);
}

static List<(string Project, string Reason)> FindDirectProjectOwners(string file, MsBuildGraph graph)
{
    var hits = new List<(string Project, string Reason)>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    // (a) Direct project file itself.
    if (graph.Projects.ContainsKey(file) && seen.Add(file))
    {
        hits.Add((file, $"project-file '{file}'"));
    }

    // (b) Deepest project directory owning 'file' (implicit SDK default items).
    foreach (var (dir, projectsInDir) in graph.ProjectDirsLongestFirst)
    {
        if (string.IsNullOrEmpty(dir))
        {
            continue;
        }
        if (file.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var p in projectsInDir)
            {
                if (seen.Add(p))
                {
                    hits.Add((p, $"dir-owner '{file}' -> {p}"));
                }
            }
            break; // stop at deepest owning project directory
        }
    }

    // (c) Explicit <Compile/EmbeddedResource/AdditionalContent/None/Content Include> matches (catches src/Tasks/Common, AotSourceFiles.props, StaticWebAssets Targets, .projitems, etc.).
    foreach (var node in graph.Projects.Values)
    {
        foreach (var pattern in node.ExplicitIncludes)
        {
            if (GlobMatches(file, pattern))
            {
                if (seen.Add(node.RelativePath))
                {
                    hits.Add((node.RelativePath, $"explicit-include '{file}' matches '{pattern}' in {node.RelativePath}"));
                }
                break;
            }
        }
    }

    // (d) Imported MSBuild file (.props / .targets / .projitems / .shproj).
    if (graph.ImportToProjects.TryGetValue(file, out var importers))
    {
        foreach (var p in importers)
        {
            if (seen.Add(p))
            {
                hits.Add((p, $"msbuild-import '{file}' -> {p}"));
            }
        }
    }

    return hits;
}

static bool HandleTestAssetChange(
    string file,
    Manifest manifest,
    Dictionary<string, HashSet<string>> assetUsageIndex,
    Action<string, string> addTest,
    out string? fallbackReason)
{
    fallbackReason = null;

    // 1. Check explicit prefix mappings in manifest (dotnet-format, WasmOverride, TemplateEngine packages, etc.).
    foreach (var mapping in manifest.TestAssetPrefixMappings)
    {
        if (file.StartsWith(mapping.Prefix, StringComparison.OrdinalIgnoreCase))
        {
            if (mapping.Tests is not null)
            {
                foreach (var tp in mapping.Tests)
                {
                    addTest(tp, $"test-asset-prefix: '{file}' -> '{mapping.Prefix}'");
                }
            }
            if (mapping.Surfaces is not null)
            {
                foreach (var sName in mapping.Surfaces)
                {
                    if (manifest.Surfaces.TryGetValue(sName, out var s))
                    {
                        foreach (var tp in s.Tests)
                        {
                            addTest(tp, $"test-asset-surface({sName}): '{file}' -> '{mapping.Prefix}'");
                        }
                    }
                }
            }
            return true;
        }
    }

    // 2. For test/TestAssets/{TestProjects,NonRestoredTestProjects,DesktopTestProjects,TestPackages}/<AssetName>/...,
    //    look up all test projects referencing "<AssetName>".
    var segments = file.Split('/');
    if (segments.Length >= 4 &&
        (segments[2].Equals("TestProjects", StringComparison.OrdinalIgnoreCase) ||
         segments[2].Equals("NonRestoredTestProjects", StringComparison.OrdinalIgnoreCase) ||
         segments[2].Equals("DesktopTestProjects", StringComparison.OrdinalIgnoreCase) ||
         segments[2].Equals("TestPackages", StringComparison.OrdinalIgnoreCase)))
    {
        var assetName = segments[3];
        if (assetUsageIndex.TryGetValue(assetName, out var consumers) && consumers.Count > 0)
        {
            // If TestFramework itself references the asset, fall back to all tests safely.
            if (consumers.Contains("__TEST_FRAMEWORK__"))
            {
                fallbackReason = $"Shared TestAsset '{assetName}' is referenced by Microsoft.NET.TestFramework (safe fallback).";
                return false;
            }
            foreach (var tp in consumers)
            {
                addTest(tp, $"test-asset('{assetName}'): '{file}'");
            }
            return true;
        }
    }

    // 3. Unresolved TestAsset -> fail safe to ALL tests!
    fallbackReason = $"TestAsset '{file}' could not be statically attributed to a closed set of test projects (safe fallback).";
    return false;
}

static Dictionary<string, HashSet<string>> BuildTestAssetUsageIndex(string repoRoot, HashSet<string> manifestTestProjects)
{
    var index = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    var assetLiteralRegex = new Regex(
        @"(?:CopyTestAsset|CreateAspNetSdkTestAsset|CreateMultitargetAspNetSdkTestAsset|GetTestAsset|TestAssetsManager)\s*(?:\.[A-Za-z0-9_]+\s*)?\(\s*""([A-Za-z0-9_.\-]+)""",
        RegexOptions.Compiled);

    void ScanDir(string fullDir, string ownerKey)
    {
        if (!Directory.Exists(fullDir))
        {
            return;
        }
        foreach (var csFile in Directory.EnumerateFiles(fullDir, "*.cs", SearchOption.AllDirectories))
        {
            string text;
            try
            {
                text = File.ReadAllText(csFile);
            }
            catch
            {
                continue;
            }
            foreach (Match m in assetLiteralRegex.Matches(text))
            {
                var assetName = m.Groups[1].Value;
                if (!index.TryGetValue(assetName, out var set))
                {
                    set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    index[assetName] = set;
                }
                set.Add(ownerKey);
            }
        }
    }

    foreach (var tp in manifestTestProjects)
    {
        var dir = Path.Combine(repoRoot, GetDirectoryPart(tp).Replace('/', Path.DirectorySeparatorChar));
        ScanDir(dir, tp);
    }

    ScanDir(Path.Combine(repoRoot, "test", "Microsoft.NET.TestFramework"), "__TEST_FRAMEWORK__");
    ScanDir(Path.Combine(repoRoot, "test", "Microsoft.NET.TestFramework.MSTest"), "__TEST_FRAMEWORK__");

    return index;
}

// ============================================================================
// Git & Utility Helpers
// ============================================================================

static (List<string> Files, string Source, bool Ok) ResolveChangedFiles(
    string repoRoot,
    string? commit,
    string? baseRef,
    string? targetBranch,
    string? changedFilesArg,
    string? changedFilesFileArg)
{
    if (!string.IsNullOrEmpty(changedFilesArg))
    {
        var list = changedFilesArg
            .Split([';', ',', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (list, "cli(--changed-files)", true);
    }

    if (!string.IsNullOrEmpty(changedFilesFileArg))
    {
        if (!File.Exists(changedFilesFileArg))
        {
            return ([], $"file({changedFilesFileArg}) [missing]", false);
        }
        var list = File.ReadAllLines(changedFilesFileArg)
            .Select(l => l.Trim().Replace('\\', '/'))
            .Where(l => !string.IsNullOrEmpty(l))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (list, $"file({changedFilesFileArg})", true);
    }

    if (!string.IsNullOrEmpty(commit))
    {
        // Use <commit>^1 <commit> so merge commits report the exact PR diff against first parent.
        var (ok, output) = RunGit(repoRoot, ["diff", "--name-only", "--no-renames", $"{commit}^1", commit]);
        if (!ok)
        {
            // Fallback for root commit with no parent.
            (ok, output) = RunGit(repoRoot, ["diff-tree", "--no-commit-id", "--name-only", "-r", commit]);
        }
        if (!ok)
        {
            return ([], $"git-commit({commit}) [failed]", false);
        }
        var list = output
            .Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (list, $"git-commit({commit})", true);
    }

    string? diffRange = null;
    if (!string.IsNullOrEmpty(baseRef))
    {
        diffRange = $"{baseRef}...HEAD";
    }
    else if (!string.IsNullOrEmpty(targetBranch))
    {
        var branch = targetBranch.StartsWith("refs/heads/", StringComparison.OrdinalIgnoreCase)
            ? targetBranch["refs/heads/".Length..]
            : targetBranch;
        diffRange = $"origin/{branch}...HEAD";
    }

    if (diffRange is not null)
    {
        var (ok, output) = RunGit(repoRoot, ["diff", "--name-only", "--no-renames", diffRange]);
        if (!ok)
        {
            return ([], $"git-diff({diffRange}) [failed]", false);
        }
        var list = output
            .Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(f => f.Replace('\\', '/'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return (list, $"git-diff({diffRange})", true);
    }

    return ([], "(none - no diff source provided)", false);
}

static (bool Ok, string StdOut) RunGit(string repoRoot, string[] arguments)
{
    try
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }
        using var proc = Process.Start(psi);
        if (proc is null)
        {
            return (false, "");
        }
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        proc.WaitForExit();
        return (proc.ExitCode == 0, stdoutTask.GetAwaiter().GetResult());
    }
    catch
    {
        return (false, "");
    }
}

static string ResolveRepoRoot(string? repoRootArg)
{
    if (!string.IsNullOrEmpty(repoRootArg))
    {
        return Path.GetFullPath(repoRootArg);
    }
    var dir = Directory.GetCurrentDirectory();
    while (!string.IsNullOrEmpty(dir))
    {
        if (File.Exists(Path.Combine(dir, "global.json")) && Directory.Exists(Path.Combine(dir, "src")))
        {
            return dir;
        }
        dir = Path.GetDirectoryName(dir);
    }
    return Directory.GetCurrentDirectory();
}

static bool IsExcludedAssetOrGeneratedPath(string rel)
{
    return rel.StartsWith("test/TestAssets/", StringComparison.OrdinalIgnoreCase)
        || rel.Contains("/TestAssets/", StringComparison.OrdinalIgnoreCase)
        || rel.Contains("/Snapshots/", StringComparison.OrdinalIgnoreCase)
        || rel.Contains("/Approvals/", StringComparison.OrdinalIgnoreCase)
        || rel.Contains("/Resources/", StringComparison.OrdinalIgnoreCase)
        || rel.Contains("/SampleGlobalTool", StringComparison.OrdinalIgnoreCase)
        || rel.Contains("/obj/", StringComparison.OrdinalIgnoreCase)
        || rel.Contains("/bin/", StringComparison.OrdinalIgnoreCase)
        || rel.StartsWith("artifacts/", StringComparison.OrdinalIgnoreCase)
        || rel.StartsWith(".dotnet/", StringComparison.OrdinalIgnoreCase);
}

static string NormalizeRel(string repoRoot, string fullPath)
    => Path.GetRelativePath(repoRoot, fullPath).Replace('\\', '/');

static string GetDirectoryPart(string relPath)
{
    var slash = relPath.LastIndexOf('/');
    return slash >= 0 ? relPath[..slash] : "";
}

static bool GlobMatches(string path, string pattern)
{
    var normPath = path.Replace('\\', '/').TrimStart('/');
    var normPattern = pattern.Replace('\\', '/').TrimStart('/');
    var regexPattern = "^" +
        Regex.Escape(normPattern)
            .Replace("\\*\\*/", "@@GLOBSTAR_SLASH@@")
            .Replace("\\*\\*", ".*")
            .Replace("\\*", "[^/]*")
            .Replace("\\?", "[^/]")
            .Replace("@@GLOBSTAR_SLASH@@", "(.+/)?") +
        "$";
    return Regex.IsMatch(normPath, regexPattern, RegexOptions.IgnoreCase);
}

static string? GetArg(string[] args, string name)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return args[i + 1];
        }
    }
    return null;
}

static bool HasFlag(string[] args, string name)
    => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

// ============================================================================
// Data Models
// ============================================================================

sealed class Manifest
{
    public List<string> DocsOnlyPatterns { get; set; } = [];
    public List<string> DocsOnlyExceptions { get; set; } = [];
    public List<string> GlobalFallbackPatterns { get; set; } = [];
    public List<string> InfrastructureTestPatterns { get; set; } = [];
    public List<TestAssetPrefixMapping> TestAssetPrefixMappings { get; set; } = [];
    public Dictionary<string, SurfaceDefinition> Surfaces { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, TestProjectMeta> TestProjects { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ExcludedFromDefaultCi { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

sealed class TestAssetPrefixMapping
{
    public string Prefix { get; set; } = "";
    public List<string>? Tests { get; set; }
    public List<string>? Surfaces { get; set; }
}

sealed class SurfaceDefinition
{
    public string Description { get; set; } = "";
    public bool MatchChangedFilesOnly { get; set; }
    public List<string> PathPatterns { get; set; } = [];
    public List<string> Tests { get; set; } = [];
}

sealed class TestProjectMeta
{
    public string Surface { get; set; } = "";
    public bool RequiresRedistBuild { get; set; } = true;
    public List<string> Platforms { get; set; } = [];
    public List<string>? Architectures { get; set; }
    public string? OptInCategory { get; set; }
    public bool FullFrameworkOnly { get; set; }
}

sealed class ProjectNode(string relativePath, string directory)
{
    public string RelativePath { get; } = relativePath;
    public string Directory { get; } = directory;
    public HashSet<string> ExplicitIncludes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> ImportedFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
}

sealed class MsBuildGraph
{
    public Dictionary<string, ProjectNode> Projects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<(string Dir, List<string> Projects)> ProjectDirsLongestFirst { get; set; } = [];
    public Dictionary<string, HashSet<string>> ReverseProjectDeps { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, HashSet<string>> ImportToProjects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> RedistReferencedProjects { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int ForwardEdgesCount { get; set; }
    public int ExplicitIncludeCount { get; set; }
    public int ImportEdgesCount { get; set; }
}

record SelectionResult(
    string DiffSource,
    List<string> ChangedFiles,
    bool RequiresRedistBuild,
    bool FallbackAll,
    List<string> FallbackReasons,
    List<string> AffectedSourceProjects,
    List<string> AffectedTestProjects,
    Dictionary<string, List<string>> Reasons);

[JsonSerializable(typeof(Manifest))]
[JsonSerializable(typeof(SelectionResult))]
sealed partial class SelectorJsonContext : JsonSerializerContext;
