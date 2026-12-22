// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#:property RollForward=LatestMajor

// Duration-Weighted GitHub Actions Matrix Sharder for dotnet/sdk.
//
// Features:
//   - Longest Processing Time first (LPT) bin-packing targeting --target-shard-seconds (default 90s)
//     up to --max-shards (default 16).
//   - Zero-overhead in-place fast path when total estimated duration <= --in-place-threshold-seconds
//     (default 110s): emits fanout=false and ready-to-run inPlaceCommands.
//   - Splits large assemblies by class filter and splits mega-classes (e.g. WasmPublishIntegrationTest,
//     CommonTemplatesTests, GivenDotnetTestBuildsAndRunsTests, GivenThatWeWantToPublishReadyToRun)
//     into method buckets using MTP --filter expressions.
//   - Exact boolean-complement remainder shards: every split assembly and split mega-class emits a
//     catch-all complement shard (!~) covering all unlisted or newly added test classes/methods so
//     a PR can NEVER silently drop a new test!
//   - Automatic duration maintenance via --update-durations-from-trx <dir> so main CI builds keep
//     eng/ci/test-durations.json accurate over time.
//
// Usage:
//   dotnet run scripts/PlanTestShards.cs -- --selection-json <path> --os linux [--target-shard-seconds 90] [--max-shards 16] [--in-place-threshold-seconds 110] [--output-json <path>] [--github-output <path>]
//   dotnet run scripts/PlanTestShards.cs -- --update-durations-from-trx <trx-dir> [--durations eng/ci/test-durations.json]

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;

var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
var repoRootArg = GetArg(cliArgs, "--repo-root");
var selectionJsonArg = GetArg(cliArgs, "--selection-json");
var projectsArg = GetArg(cliArgs, "--projects");
var durationsArg = GetArg(cliArgs, "--durations");
var manifestArg = GetArg(cliArgs, "--manifest");
var osArg = (GetArg(cliArgs, "--os") ?? "linux").ToLowerInvariant();
var archArg = (GetArg(cliArgs, "--arch") ?? "x64").ToLowerInvariant();
int targetShardSeconds = ParseIntArg(cliArgs, "--target-shard-seconds", 90);
int maxShards = ParseIntArg(cliArgs, "--max-shards", 16);
int inPlaceThresholdSeconds = ParseIntArg(cliArgs, "--in-place-threshold-seconds", 110);
var outputJsonArg = GetArg(cliArgs, "--output-json");
var githubOutputArg = GetArg(cliArgs, "--github-output");
var updateFromTrxArg = GetArg(cliArgs, "--update-durations-from-trx");
bool quiet = HasFlag(cliArgs, "--quiet");

string repoRoot = ResolveRepoRoot(repoRootArg);
string durationsPath = durationsArg is not null
    ? Path.GetFullPath(durationsArg)
    : Path.Combine(repoRoot, "eng", "ci", "test-durations.json");
string manifestPath = manifestArg is not null
    ? Path.GetFullPath(manifestArg)
    : Path.Combine(repoRoot, "eng", "ci", "test-impact-manifest.json");

var jsonOptions = new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    WriteIndented = true,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
};
var jsonContext = new SharderJsonContext(jsonOptions);

var compactJsonContext = new SharderJsonContext(new JsonSerializerOptions
{
    PropertyNameCaseInsensitive = true,
    WriteIndented = false,
    PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
});

if (!File.Exists(durationsPath))
{
    Console.Error.WriteLine($"Error: Duration profile not found at '{durationsPath}'.");
    return 1;
}

var durationProfile = JsonSerializer.Deserialize(File.ReadAllText(durationsPath), jsonContext.DurationProfile)
    ?? throw new InvalidOperationException("Failed to deserialize test-durations.json.");

// Mode 1: Update eng/ci/test-durations.json from TRX files produced by CI runs.
if (!string.IsNullOrEmpty(updateFromTrxArg))
{
    int updated = UpdateDurationsFromTrx(updateFromTrxArg, durationsPath, durationProfile, osArg, jsonContext);
    if (updated < 0)
    {
        return 1;
    }
    Console.WriteLine($"Updated '{durationsPath}' from TRX results in '{updateFromTrxArg}' ({updated} test project profile(s) refreshed).");
    return 0;
}

// Mode 2: Plan shards for selected test projects.
ManifestLite? manifest = File.Exists(manifestPath)
    ? JsonSerializer.Deserialize(File.ReadAllText(manifestPath), jsonContext.ManifestLite)
    : null;

List<string> inputProjects;
bool requiresRedistBuild = true;
bool fallbackAll = false;

if (!string.IsNullOrEmpty(selectionJsonArg))
{
    if (!File.Exists(selectionJsonArg))
    {
        Console.Error.WriteLine($"Error: Selection JSON not found at '{selectionJsonArg}'.");
        return 1;
    }
    var sel = JsonSerializer.Deserialize(File.ReadAllText(selectionJsonArg), jsonContext.SelectionInput)
        ?? throw new InvalidOperationException("Failed to deserialize selection JSON.");
    inputProjects = sel.AffectedTestProjects ?? [];
    requiresRedistBuild = sel.RequiresRedistBuild;
    fallbackAll = sel.FallbackAll;
}
else if (!string.IsNullOrEmpty(projectsArg))
{
    inputProjects = projectsArg
        .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(p => p.Replace('\\', '/'))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();
}
else
{
    Console.Error.WriteLine("Error: Provide --selection-json <path>, --projects <list>, or --update-durations-from-trx <dir>.");
    return 1;
}

// Filter projects by target OS/arch compatibility (single source of truth in test-impact-manifest.json).
var skippedForPlatform = new List<string>();
var eligibleProjects = new List<string>();
foreach (var proj in inputProjects.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
{
    if (IsEligibleForPlatform(proj, osArg, archArg, manifest))
    {
        eligibleProjects.Add(proj);
    }
    else
    {
        skippedForPlatform.Add(proj);
    }
}

var plan = BuildShardPlan(
    eligibleProjects,
    skippedForPlatform,
    durationProfile,
    osArg,
    archArg,
    requiresRedistBuild,
    fallbackAll,
    targetShardSeconds,
    maxShards,
    inPlaceThresholdSeconds);

if (!quiet)
{
    Console.WriteLine($"OS/Arch: {plan.Os}/{plan.Arch} | Eligible projects: {plan.EligibleProjects.Count} (skipped for platform: {plan.SkippedForPlatform.Count})");
    Console.WriteLine($"Estimated total: {plan.EstimatedTotalSeconds}s | Threshold: {inPlaceThresholdSeconds}s | Target shard: {targetShardSeconds}s | Max shards: {maxShards}");
    Console.WriteLine($"Mode: {(plan.Fanout ? $"FAN-OUT ({plan.ShardCount} shards, est. max shard {plan.EstimatedMaxShardSeconds}s)" : $"IN-PLACE (0s fan-out overhead, {plan.InPlaceCommands.Count} command(s))")}");
    if (plan.Fanout)
    {
        foreach (var shard in plan.Matrix.Include)
        {
            Console.WriteLine($"  - {shard.Id}: ~{shard.EstimatedSeconds}s | runs={shard.Runs.Count} | node={shard.RequiresNode} | {shard.Name}");
        }
    }
    else
    {
        foreach (var cmd in plan.InPlaceCommands)
        {
            Console.WriteLine($"  - [in-place ~{cmd.EstimatedSeconds}s] {cmd.Command}");
        }
    }
}

var outputJsonText = JsonSerializer.Serialize(plan, jsonContext.ShardPlan);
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
    var compactMatrix = JsonSerializer.Serialize(plan.Matrix, compactJsonContext.GhaMatrix);
    var lines = new List<string>
    {
        $"fanout={(plan.Fanout ? "true" : "false")}",
        $"has_tests={(plan.EligibleProjects.Count > 0 ? "true" : "false")}",
        $"requires_redist_build={(plan.RequiresRedistBuild ? "true" : "false")}",
        $"shard_count={plan.ShardCount}",
        $"estimated_total_seconds={plan.EstimatedTotalSeconds}",
        $"estimated_max_shard_seconds={plan.EstimatedMaxShardSeconds}",
        $"matrix={compactMatrix}"
    };
    File.AppendAllLines(githubOutputArg, lines, new UTF8Encoding(false));
}

return 0;

// ============================================================================
// Core LPT Bin-Packing & Exact-Complement Sharding Engine
// ============================================================================

static ShardPlan BuildShardPlan(
    List<string> eligibleProjects,
    List<string> skippedForPlatform,
    DurationProfile profile,
    string os,
    string arch,
    bool requiresRedistBuild,
    bool fallbackAll,
    int targetShardSeconds,
    int maxShards,
    int inPlaceThresholdSeconds)
{
    double osMultiplier = profile.OsMultipliers.TryGetValue(os, out var m) ? m : 1.0;

    if (eligibleProjects.Count == 0)
    {
        return new ShardPlan(
            Os: os,
            Arch: arch,
            RequiresRedistBuild: false,
            FallbackAll: fallbackAll,
            Fanout: false,
            ShardCount: 0,
            EstimatedTotalSeconds: 0,
            EstimatedMaxShardSeconds: 0,
            EligibleProjects: eligibleProjects,
            SkippedForPlatform: skippedForPlatform,
            InPlaceCommands: [],
            Matrix: new GhaMatrix([]));
    }

    int EstimateProjectSeconds(string proj)
    {
        int raw = profile.Projects.TryGetValue(proj, out var pd) && pd.TotalSeconds > 0
            ? pd.TotalSeconds
            : profile.DefaultUnknownProjectSeconds;
        return Math.Max(5, (int)Math.Round(raw * osMultiplier));
    }

    int totalEstimatedSeconds = eligibleProjects.Sum(EstimateProjectSeconds);

    // Fast path: execute tests directly in-place on the build runner with 0s fan-out overhead.
    if (totalEstimatedSeconds <= inPlaceThresholdSeconds)
    {
        var inPlaceCommands = eligibleProjects.Select(proj =>
        {
            int est = EstimateProjectSeconds(proj);
            string assembly = Path.GetFileNameWithoutExtension(proj);
            return new InPlaceCommand(
                Project: proj,
                AssemblyName: assembly,
                EstimatedSeconds: est,
                RequiresNode: RequiresNodeForWholeProject(proj, profile),
                Command: FormatMtpCommand(proj, filter: null));
        }).ToList();

        return new ShardPlan(
            Os: os,
            Arch: arch,
            RequiresRedistBuild: requiresRedistBuild,
            FallbackAll: fallbackAll,
            Fanout: false,
            ShardCount: 1,
            EstimatedTotalSeconds: totalEstimatedSeconds,
            EstimatedMaxShardSeconds: totalEstimatedSeconds,
            EligibleProjects: eligibleProjects,
            SkippedForPlatform: skippedForPlatform,
            InPlaceCommands: inPlaceCommands,
            Matrix: new GhaMatrix([]));
    }

    // Fan-out path: expand large assemblies into class/method work units (with exact boolean-complement remainders).
    var workUnits = new List<WorkUnit>();
    int splitTriggerSeconds = Math.Max(30, (int)Math.Round(targetShardSeconds * 0.85));

    foreach (var proj in eligibleProjects)
    {
        int projEst = EstimateProjectSeconds(proj);
        if (projEst > splitTriggerSeconds &&
            profile.Projects.TryGetValue(proj, out var pd) &&
            pd.Classes is not null && pd.Classes.Count > 0)
        {
            workUnits.AddRange(ExpandProjectIntoWorkUnits(proj, pd, projEst, osMultiplier, targetShardSeconds));
        }
        else
        {
            workUnits.Add(new WorkUnit(
                Project: proj,
                AssemblyName: Path.GetFileNameWithoutExtension(proj),
                EstimatedSeconds: projEst,
                Filter: null,
                IsPositiveOnlyFilter: false,
                Label: Path.GetFileNameWithoutExtension(proj),
                RequiresNode: RequiresNodeForWholeProject(proj, profile)));
        }
    }

    // Determine optimal shard count clamped to [2, min(maxShards, workUnits.Count)].
    int desiredShards = (int)Math.Ceiling((double)totalEstimatedSeconds / Math.Max(15, targetShardSeconds));
    int shardCount = Math.Clamp(desiredShards, 2, Math.Max(1, Math.Min(maxShards, workUnits.Count)));

    // Longest Processing Time first (LPT) greedy bin-packing.
    var sortedUnits = workUnits
        .OrderByDescending(u => u.EstimatedSeconds)
        .ThenBy(u => u.Project, StringComparer.OrdinalIgnoreCase)
        .ThenBy(u => u.Label, StringComparer.OrdinalIgnoreCase)
        .ToList();

    var buckets = Enumerable.Range(0, shardCount).Select(_ => new ShardBucket()).ToList();

    foreach (var unit in sortedUnits)
    {
        var lightest = buckets
            .OrderBy(b => b.TotalSeconds)
            .ThenBy(b => b.Units.Count)
            .First();
        lightest.Units.Add(unit);
        lightest.TotalSeconds += unit.EstimatedSeconds;
    }

    // Drop any empty buckets (defensive) and order shards heaviest-first for readable GHA UI.
    var nonEmptyBuckets = buckets
        .Where(b => b.Units.Count > 0)
        .OrderByDescending(b => b.TotalSeconds)
        .ToList();

    var matrixEntries = new List<GhaShardEntry>();
    for (int i = 0; i < nonEmptyBuckets.Count; i++)
    {
        var bucket = nonEmptyBuckets[i];
        var runs = CoalesceShardRuns(bucket.Units);
        string shardId = $"shard-{i + 1:D2}";
        var distinctAssemblies = runs.Select(r => r.AssemblyName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        string primaryLabel = distinctAssemblies.Count <= 2
            ? string.Join("+", distinctAssemblies)
            : $"{distinctAssemblies[0]}+{distinctAssemblies.Count - 1}more";
        bool requiresNode = runs.Any(r => r.RequiresNode);

        matrixEntries.Add(new GhaShardEntry(
            Id: shardId,
            Name: $"{shardId} ({primaryLabel}, ~{bucket.TotalSeconds}s)",
            EstimatedSeconds: bucket.TotalSeconds,
            RequiresNode: requiresNode,
            Runs: runs));
    }

    int maxShardEst = matrixEntries.Count > 0 ? matrixEntries.Max(s => s.EstimatedSeconds) : 0;

    return new ShardPlan(
        Os: os,
        Arch: arch,
        RequiresRedistBuild: requiresRedistBuild,
        FallbackAll: fallbackAll,
        Fanout: true,
        ShardCount: matrixEntries.Count,
        EstimatedTotalSeconds: totalEstimatedSeconds,
        EstimatedMaxShardSeconds: maxShardEst,
        EligibleProjects: eligibleProjects,
        SkippedForPlatform: skippedForPlatform,
        InPlaceCommands: [],
        Matrix: new GhaMatrix(matrixEntries));
}

static List<WorkUnit> ExpandProjectIntoWorkUnits(
    string proj,
    ProjectDuration pd,
    int projEstimatedSeconds,
    double osMultiplier,
    int targetShardSeconds)
{
    var units = new List<WorkUnit>();
    string assembly = Path.GetFileNameWithoutExtension(proj);
    var nodeClasses = new HashSet<string>(pd.NodeRequiredClasses ?? [], StringComparer.OrdinalIgnoreCase);

    var explicitlyHandledClasses = new List<string>();
    int accountedSeconds = 0;

    foreach (var (className, rawSeconds) in pd.Classes!.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal))
    {
        int classEst = Math.Max(3, (int)Math.Round(rawSeconds * osMultiplier));
        explicitlyHandledClasses.Add(className);
        accountedSeconds += classEst;

        // If this class is a mega-class exceeding the target shard window AND has method timings,
        // split it into method-name buckets + an exact boolean-complement catch-all for the mega-class!
        if (classEst > (int)Math.Round(targetShardSeconds * 0.85) &&
            pd.MegaClasses is not null &&
            pd.MegaClasses.TryGetValue(className, out var mega) &&
            mega.Methods is not null &&
            mega.Methods.Count > 1)
        {
            units.AddRange(ExpandMegaClassIntoMethodBuckets(
                proj,
                assembly,
                className,
                mega,
                classEst,
                osMultiplier,
                targetShardSeconds,
                nodeClasses.Contains(className)));
        }
        else
        {
            units.Add(new WorkUnit(
                Project: proj,
                AssemblyName: assembly,
                EstimatedSeconds: classEst,
                Filter: $"FullyQualifiedName~{className}.",
                IsPositiveOnlyFilter: true,
                Label: ShortClassName(className),
                RequiresNode: nodeClasses.Contains(className)));
        }
    }

    // MANDATORY EXACT BOOLEAN-COMPLEMENT REMAINDER UNIT:
    // Covers ALL unlisted classes AND any brand-new test classes added in a PR!
    // Mathematically: (Class_1 | ... | Class_k) | (!Class_1 & ... & !Class_k) == TRUE (100% test coverage).
    int remainderEst = Math.Max(10, projEstimatedSeconds - accountedSeconds);
    string complementFilter = string.Join("&", explicitlyHandledClasses.Select(c => $"FullyQualifiedName!~{c}."));
    bool remainderNeedsNode = nodeClasses.Any(nc => !explicitlyHandledClasses.Contains(nc, StringComparer.OrdinalIgnoreCase));

    units.Add(new WorkUnit(
        Project: proj,
        AssemblyName: assembly,
        EstimatedSeconds: remainderEst,
        Filter: complementFilter,
        IsPositiveOnlyFilter: false,
        Label: $"{assembly}.remainder",
        RequiresNode: remainderNeedsNode));

    return units;
}

static List<WorkUnit> ExpandMegaClassIntoMethodBuckets(
    string proj,
    string assembly,
    string className,
    MegaClassDuration mega,
    int classEstimatedSeconds,
    double osMultiplier,
    int targetShardSeconds,
    bool requiresNode)
{
    var methodItems = mega.Methods!
        .Select(kv => (Name: kv.Key, Seconds: Math.Max(2, (int)Math.Round(kv.Value * osMultiplier))))
        .OrderByDescending(x => x.Seconds)
        .ThenBy(x => x.Name, StringComparer.Ordinal)
        .ToList();

    int methodSum = methodItems.Sum(x => x.Seconds);
    int bucketTarget = Math.Max(30, (int)Math.Round(targetShardSeconds * 0.75));
    int bucketCount = Math.Max(2, (int)Math.Ceiling((double)Math.Max(classEstimatedSeconds, methodSum) / bucketTarget));
    bucketCount = Math.Min(bucketCount, methodItems.Count);

    // Pack methods into (bucketCount - 1) explicit positive buckets, and let the final bucket
    // be the exact boolean-complement catch-all for this mega-class (so new methods in a PR always run!).
    int explicitBucketCount = Math.Max(1, bucketCount - 1);
    var methodBuckets = Enumerable.Range(0, explicitBucketCount).Select(_ => new List<(string Name, int Seconds)>()).ToList();
    var bucketTotals = new int[explicitBucketCount];
    var remainderSeed = new List<(string Name, int Seconds)>();
    int remainderTotal = Math.Max(5, classEstimatedSeconds - methodSum);

    // Guard against method names that are prefixes of other method names when using ~:
    // Use FullyQualifiedName=<Class>.<Method> (or ~ when safe) — wait: in MSTest/MTP,
    // FullyQualifiedName=<Namespace.Class.Method> matches BOTH plain [TestMethod] AND parameterized
    // [DataRow]/[DynamicData] cases cleanly without prefix collisions!
    foreach (var item in methodItems)
    {
        // Choose the lightest bucket among explicit buckets and the remainder bucket.
        int bestExplicitIdx = 0;
        for (int i = 1; i < explicitBucketCount; i++)
        {
            if (bucketTotals[i] < bucketTotals[bestExplicitIdx])
            {
                bestExplicitIdx = i;
            }
        }

        if (remainderTotal <= bucketTotals[bestExplicitIdx] && methodBuckets[bestExplicitIdx].Count > 0)
        {
            remainderSeed.Add(item);
            remainderTotal += item.Seconds;
        }
        else
        {
            methodBuckets[bestExplicitIdx].Add(item);
            bucketTotals[bestExplicitIdx] += item.Seconds;
        }
    }

    var units = new List<WorkUnit>();
    var explicitlyAssignedMethods = new List<string>();
    string shortCls = ShortClassName(className);

    for (int i = 0; i < methodBuckets.Count; i++)
    {
        if (methodBuckets[i].Count == 0)
        {
            continue;
        }
        explicitlyAssignedMethods.AddRange(methodBuckets[i].Select(m => m.Name));
        string filter = string.Join("|", methodBuckets[i].Select(m => $"FullyQualifiedName={className}.{m.Name}"));
        units.Add(new WorkUnit(
            Project: proj,
            AssemblyName: assembly,
            EstimatedSeconds: bucketTotals[i],
            Filter: filter,
            IsPositiveOnlyFilter: true,
            Label: $"{shortCls}[m{i + 1}]",
            RequiresNode: requiresNode));
    }

    // Exact boolean-complement bucket for this mega-class:
    // Runs every remaining method in className (including remainderSeed + any brand new test method added in a PR!).
    string megaComplementFilter = explicitlyAssignedMethods.Count == 0
        ? $"FullyQualifiedName~{className}."
        : $"FullyQualifiedName~{className}.&" +
          string.Join("&", explicitlyAssignedMethods.Select(m => $"FullyQualifiedName!={className}.{m}"));

    units.Add(new WorkUnit(
        Project: proj,
        AssemblyName: assembly,
        EstimatedSeconds: Math.Max(5, remainderTotal),
        Filter: megaComplementFilter,
        IsPositiveOnlyFilter: false,
        Label: $"{shortCls}[remainder]",
        RequiresNode: requiresNode));

    return units;
}

static List<ShardRun> CoalesceShardRuns(List<WorkUnit> units)
{
    const int MaxFilterLength = 8000;
    var runs = new List<ShardRun>();

    foreach (var group in units.GroupBy(u => u.Project, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
    {
        var project = group.Key;
        var assembly = group.First().AssemblyName;

        // 1. Keep unfiltered runs and complement/compound (&) runs separate so filter semantics stay exact.
        var standalone = group.Where(u => u.Filter is null || !u.IsPositiveOnlyFilter).ToList();
        foreach (var u in standalone)
        {
            runs.Add(new ShardRun(
                Project: project,
                AssemblyName: assembly,
                Label: u.Label,
                EstimatedSeconds: u.EstimatedSeconds,
                RequiresNode: u.RequiresNode,
                Filter: u.Filter,
                Command: FormatMtpCommand(project, u.Filter)));
        }

        // 2. Coalesce positive-only (|)-joinable filters for the same project in this shard
        //    to minimize per-invocation test host startup overhead.
        var positive = group.Where(u => u.Filter is not null && u.IsPositiveOnlyFilter).ToList();
        if (positive.Count == 0)
        {
            continue;
        }

        var currentFilters = new List<string>();
        var currentLabels = new List<string>();
        int currentSeconds = 0;
        bool currentNode = false;
        int currentLen = 0;

        void Flush()
        {
            if (currentFilters.Count == 0)
            {
                return;
            }
            string combinedFilter = string.Join("|", currentFilters);
            string label = currentLabels.Count <= 2
                ? string.Join("+", currentLabels)
                : $"{currentLabels[0]}+{currentLabels.Count - 1}classes";
            runs.Add(new ShardRun(
                Project: project,
                AssemblyName: assembly,
                Label: label,
                EstimatedSeconds: currentSeconds,
                RequiresNode: currentNode,
                Filter: combinedFilter,
                Command: FormatMtpCommand(project, combinedFilter)));
            currentFilters.Clear();
            currentLabels.Clear();
            currentSeconds = 0;
            currentNode = false;
            currentLen = 0;
        }

        foreach (var u in positive)
        {
            int addedLen = (currentFilters.Count > 0 ? 1 : 0) + u.Filter!.Length;
            if (currentFilters.Count > 0 && currentLen + addedLen > MaxFilterLength)
            {
                Flush();
            }
            currentFilters.Add(u.Filter!);
            currentLabels.Add(u.Label);
            currentSeconds += u.EstimatedSeconds;
            currentNode |= u.RequiresNode;
            currentLen += addedLen;
        }
        Flush();
    }

    return runs;
}

static string FormatMtpCommand(string project, string? filter)
{
    var sb = new StringBuilder();
    sb.Append($"dotnet test --project {project} --no-build -- --report-trx --ignore-exit-code 8");
    if (!string.IsNullOrEmpty(filter))
    {
        sb.Append($" --filter \"{filter}\"");
    }
    return sb.ToString();
}

static bool RequiresNodeForWholeProject(string proj, DurationProfile profile)
    => profile.Projects.TryGetValue(proj, out var pd) && pd.NodeRequiredClasses is { Count: > 0 };

static bool IsEligibleForPlatform(string proj, string os, string arch, ManifestLite? manifest)
{
    if (manifest?.TestProjects is not null && manifest.TestProjects.TryGetValue(proj, out var meta))
    {
        if (meta.Platforms is { Count: > 0 } && !meta.Platforms.Contains(os, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }
        if (meta.Architectures is { Count: > 0 } && !meta.Architectures.Contains(arch, StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }
    }
    return true;
}

// ============================================================================
// Automatic Duration Updater (--update-durations-from-trx <dir>)
// ============================================================================

static int UpdateDurationsFromTrx(
    string trxDir,
    string durationsPath,
    DurationProfile profile,
    string os,
    SharderJsonContext jsonContext)
{
    if (!Directory.Exists(trxDir))
    {
        Console.Error.WriteLine($"Error: TRX directory '{trxDir}' does not exist.");
        return -1;
    }

    double osMultiplier = profile.OsMultipliers.TryGetValue(os, out var m) && m > 0 ? m : 1.0;

    // Map assemblyName -> project relative path from existing profile.
    var assemblyToProj = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var proj in profile.Projects.Keys)
    {
        assemblyToProj[Path.GetFileNameWithoutExtension(proj)] = proj;
    }

    var measuredTotals = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
    var measuredClasses = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
    var measuredMethods = new Dictionary<string, Dictionary<string, Dictionary<string, double>>>(StringComparer.OrdinalIgnoreCase);

    var trxFiles = Directory.EnumerateFiles(trxDir, "*.trx", SearchOption.AllDirectories).ToList();
    if (trxFiles.Count == 0)
    {
        Console.Error.WriteLine($"Warning: No .trx files found under '{trxDir}'.");
        return 0;
    }

    foreach (var trxFile in trxFiles)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Load(trxFile);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Warning: Skipping malformed TRX '{trxFile}': {ex.Message}");
            continue;
        }

        // Map UnitTest id -> (assemblyName, className, methodName).
        var testDefs = new Dictionary<string, (string Assembly, string ClassName, string MethodName)>(StringComparer.OrdinalIgnoreCase);
        foreach (var ut in doc.Descendants().Where(e => e.Name.LocalName == "UnitTest"))
        {
            var id = ut.Attribute("id")?.Value;
            var tm = ut.Elements().FirstOrDefault(e => e.Name.LocalName == "TestMethod");
            if (string.IsNullOrEmpty(id) || tm is null)
            {
                continue;
            }
            var codeBase = tm.Attribute("codeBase")?.Value ?? "";
            var className = (tm.Attribute("className")?.Value ?? "").Split(',')[0].Trim();
            var methodName = tm.Attribute("name")?.Value ?? "";
            var assembly = Path.GetFileNameWithoutExtension(codeBase);
            if (!string.IsNullOrEmpty(assembly) && !string.IsNullOrEmpty(className))
            {
                testDefs[id] = (assembly, className, methodName);
            }
        }

        foreach (var res in doc.Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
        {
            var testId = res.Attribute("testId")?.Value;
            var durAttr = res.Attribute("duration")?.Value;
            if (string.IsNullOrEmpty(testId) || string.IsNullOrEmpty(durAttr))
            {
                continue;
            }
            if (!testDefs.TryGetValue(testId, out var def))
            {
                continue;
            }
            if (!TimeSpan.TryParse(durAttr, CultureInfo.InvariantCulture, out var ts))
            {
                continue;
            }
            if (!assemblyToProj.TryGetValue(def.Assembly, out var projKey))
            {
                continue;
            }

            // Normalize back to linux-x64 baseline before updating.
            double secs = ts.TotalSeconds / osMultiplier;
            measuredTotals[projKey] = measuredTotals.GetValueOrDefault(projKey) + secs;

            if (!measuredClasses.TryGetValue(projKey, out var clsMap))
            {
                clsMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                measuredClasses[projKey] = clsMap;
            }
            clsMap[def.ClassName] = clsMap.GetValueOrDefault(def.ClassName) + secs;

            if (!string.IsNullOrEmpty(def.MethodName))
            {
                if (!measuredMethods.TryGetValue(projKey, out var projMethods))
                {
                    projMethods = new Dictionary<string, Dictionary<string, double>>(StringComparer.OrdinalIgnoreCase);
                    measuredMethods[projKey] = projMethods;
                }
                if (!projMethods.TryGetValue(def.ClassName, out var methMap))
                {
                    methMap = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    projMethods[def.ClassName] = methMap;
                }
                methMap[def.MethodName] = methMap.GetValueOrDefault(def.MethodName) + secs;
            }
        }
    }

    int updatedProjects = 0;
    foreach (var (projKey, measuredSec) in measuredTotals)
    {
        if (!profile.Projects.TryGetValue(projKey, out var entry))
        {
            continue;
        }
        updatedProjects++;

        // Smooth with EMA (0.7 old + 0.3 new) to dampen single-run CI noise while tracking trends.
        int blendedTotal = entry.TotalSeconds > 0
            ? Math.Max(5, (int)Math.Round(entry.TotalSeconds * 0.7 + measuredSec * 0.3))
            : Math.Max(5, (int)Math.Round(measuredSec));
        entry.TotalSeconds = blendedTotal;

        if (measuredClasses.TryGetValue(projKey, out var clsMap) && entry.Classes is not null)
        {
            foreach (var (cls, clsMeasured) in clsMap)
            {
                if (entry.Classes.TryGetValue(cls, out var oldCls))
                {
                    entry.Classes[cls] = Math.Max(2, (int)Math.Round(oldCls * 0.7 + clsMeasured * 0.3));
                }
                else if (clsMeasured >= 10)
                {
                    entry.Classes[cls] = (int)Math.Round(clsMeasured);
                }
            }
        }

        if (measuredMethods.TryGetValue(projKey, out var projMethMap) && entry.MegaClasses is not null)
        {
            foreach (var (cls, mega) in entry.MegaClasses)
            {
                if (projMethMap.TryGetValue(cls, out var methMap) && mega.Methods is not null)
                {
                    foreach (var (mName, mSec) in methMap)
                    {
                        if (mega.Methods.TryGetValue(mName, out var oldM))
                        {
                            mega.Methods[mName] = Math.Max(1, (int)Math.Round(oldM * 0.7 + mSec * 0.3));
                        }
                        else if (mSec >= 3)
                        {
                            mega.Methods[mName] = (int)Math.Round(mSec);
                        }
                    }
                    mega.TotalSeconds = Math.Max(10, mega.Methods.Values.Sum());
                }
            }
        }
    }

    var updatedJson = JsonSerializer.Serialize(profile, jsonContext.DurationProfile);
    File.WriteAllText(durationsPath, updatedJson + Environment.NewLine, new UTF8Encoding(false));
    return updatedProjects;
}

// ============================================================================
// Helpers & Models
// ============================================================================

static string ShortClassName(string fullName)
{
    var dot = fullName.LastIndexOf('.');
    return dot >= 0 ? fullName[(dot + 1)..] : fullName;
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

static int ParseIntArg(string[] args, string name, int defaultValue)
    => int.TryParse(GetArg(args, name), out var v) && v > 0 ? v : defaultValue;

static bool HasFlag(string[] args, string name)
    => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

sealed class DurationProfile
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }
    public string? Description { get; set; }
    public Dictionary<string, double> OsMultipliers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public int DefaultUnknownProjectSeconds { get; set; } = 45;
    public Dictionary<string, ProjectDuration> Projects { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

sealed class ProjectDuration
{
    public int TotalSeconds { get; set; }
    public List<string>? NodeRequiredClasses { get; set; }
    public Dictionary<string, int>? Classes { get; set; }
    public Dictionary<string, MegaClassDuration>? MegaClasses { get; set; }
}

sealed class MegaClassDuration
{
    public int TotalSeconds { get; set; }
    public Dictionary<string, int>? Methods { get; set; }
}

sealed class ManifestLite
{
    public Dictionary<string, TestProjectPlatformMeta>? TestProjects { get; set; }
}

sealed class TestProjectPlatformMeta
{
    public List<string>? Platforms { get; set; }
    public List<string>? Architectures { get; set; }
}

sealed class SelectionInput
{
    public bool RequiresRedistBuild { get; set; }
    public bool FallbackAll { get; set; }
    public List<string>? AffectedTestProjects { get; set; }
}

sealed class ShardBucket
{
    public int TotalSeconds { get; set; }
    public List<WorkUnit> Units { get; } = [];
}

record WorkUnit(
    string Project,
    string AssemblyName,
    int EstimatedSeconds,
    string? Filter,
    bool IsPositiveOnlyFilter,
    string Label,
    bool RequiresNode);

record InPlaceCommand(
    string Project,
    string AssemblyName,
    int EstimatedSeconds,
    bool RequiresNode,
    string Command);

record ShardRun(
    string Project,
    string AssemblyName,
    string Label,
    int EstimatedSeconds,
    bool RequiresNode,
    string? Filter,
    string Command);

record GhaShardEntry(
    string Id,
    string Name,
    [property: JsonPropertyName("estimated_seconds")] int EstimatedSeconds,
    [property: JsonPropertyName("requires_node")] bool RequiresNode,
    List<ShardRun> Runs);

record GhaMatrix(List<GhaShardEntry> Include);

record ShardPlan(
    string Os,
    string Arch,
    bool RequiresRedistBuild,
    bool FallbackAll,
    bool Fanout,
    int ShardCount,
    int EstimatedTotalSeconds,
    int EstimatedMaxShardSeconds,
    List<string> EligibleProjects,
    List<string> SkippedForPlatform,
    List<InPlaceCommand> InPlaceCommands,
    GhaMatrix Matrix);

[JsonSerializable(typeof(DurationProfile))]
[JsonSerializable(typeof(ManifestLite))]
[JsonSerializable(typeof(SelectionInput))]
[JsonSerializable(typeof(ShardPlan))]
[JsonSerializable(typeof(GhaMatrix))]
sealed partial class SharderJsonContext : JsonSerializerContext;
