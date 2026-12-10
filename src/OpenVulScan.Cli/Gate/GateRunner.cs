using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace OpenVulScan;

/// <summary>
/// One gate run. <paramref name="Deadline"/> null means 9 minutes; <paramref name="RunningToolVersion"/> null means
/// this assembly's informational version without its <c>+…</c> suffix. <paramref name="ChangeCurrentDirectory"/>
/// makes the runner set the process current directory to the git top level right before the first analysis (only
/// <c>ovs gate</c> does, so <c>global.json</c> governs MSBuildLocator). <paramref name="Progress"/> receives the
/// "analyzing" line.
/// </summary>
internal sealed record GateOptions(
    string StartDirectory,
    bool Worktree,
    string? PolicyRange,
    IReadOnlyDictionary<string, string?>? GitEnvironment = null,
    TimeSpan? Deadline = null,
    string? RunningToolVersion = null,
    bool ChangeCurrentDirectory = false,
    TextWriter? Progress = null);

/// <summary>
/// The commit gate (spec 6.3 with amendments A1, A3, A5-A7): analyses exactly what is staged (in worktree mode, the
/// checked-out files) and decides the exit code. It never modifies the working tree or the index and fails closed:
/// everything except the caller's own cancellation that goes wrong is a did-not-run report (exit 2).
/// </summary>
internal static class GateRunner
{
    private const string Head = "HEAD";

    private const string ToolRemedy =
        "run 'dotnet tool restore' and make sure the tool manifest (.config/dotnet-tools.json, dotnet-tools.json) has no unstaged edits";

    private static readonly TimeSpan s_defaultDeadline = TimeSpan.FromMinutes(9);

    private static readonly IReadOnlyDictionary<string, string?> s_noOverlay = new Dictionary<string, string?>();

    private static readonly JsonDocumentOptions s_manifestOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static Task<GateReport> RunAsync(GateOptions options, CancellationToken ct) =>
        RunAsync(options, AnalysisRunner.RunAsync, ct);

    /// <param name="analyze">The analysis (a test seam; the other overload passes <see cref="AnalysisRunner.RunAsync"/>).</param>
    public static async Task<GateReport> RunAsync(
        GateOptions options,
        Func<AnalysisRequest, CancellationToken, Task<AnalysisResult>> analyze,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(analyze);

        var deadline = options.Deadline ?? s_defaultDeadline;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(deadline);

        // Ruling R63: what the steps found so far (policy violations above all) survives a later failure.
        var partial = new StrongBox<GateReport>(new GateReport());
        try
        {
            return await RunStepsAsync(options, analyze, partial, limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Fail closed: git failures, the deadline and any defect mean the analysis did not run (exit 2).
        catch (Exception) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return DidNotRun(
                partial.Value!,
                string.Create(CultureInfo.InvariantCulture, $"the gate exceeded its {deadline.TotalMinutes:0.##}-minute limit"));
        }
        catch (Exception ex)
        {
            return DidNotRun(partial.Value!, ex is GitException ? ex.Message : InternalError(ex));
        }
#pragma warning restore CA1031
    }

    /// <summary>The notice for an unexpected exception (also used by <c>ovs gate</c>).</summary>
    internal static string InternalError(Exception ex)
    {
        ArgumentNullException.ThrowIfNull(ex);
        return $"internal error: {ex.GetType().Name}: {ex.Message}";
    }

    /// <param name="partial">Receives the report after every step that fills it.</param>
    private static async Task<GateReport> RunStepsAsync(
        GateOptions options,
        Func<AnalysisRequest, CancellationToken, Task<AnalysisResult>> analyze,
        StrongBox<GateReport> partial,
        CancellationToken ct)
    {
        // Step 1: the repository; its top level is the only root.
        var repo = await GitRepository.OpenAsync(options.StartDirectory, options.GitEnvironment, ct).ConfigureAwait(false);
        if (repo is null)
        {
            return DidNotRun(new GateReport(), "not a git repository");
        }

        // Step 2: the config as it will be committed (on disk in worktree mode).
        var worktree = options.Worktree;
        var configText = await ReadAsync(repo, GateFileKinds.ConfigPath, worktree, ct).ConfigureAwait(false);
        if (configText is null)
        {
            if (worktree)
            {
                return await WorktreeMissingConfigAsync(repo, options.PolicyRange, ct).ConfigureAwait(false);
            }

            return await repo.ReadCommitFileAsync(Head, GateFileKinds.ConfigPath, ct).ConfigureAwait(false) is null
                ? new GateReport { Status = "not-adopted" }
                : Decide(
                    new GateReport
                    {
                        PolicyViolations =
                            [new PolicyViolation(PolicyViolationKind.ProtectedFileChanged, GateFileKinds.ConfigPath, null, "config deleted")],
                    },
                    didNotRun: false);
        }

        IReadOnlyList<GitChange> staged = worktree ? [] : await repo.GetStagedChangesAsync(ct).ConfigureAwait(false);
        OpenVulScanConfig config;
        try
        {
            config = OpenVulScanConfigLoader.Parse(configText);
        }
        catch (ConfigException ex)
        {
            return await InvalidConfigAsync(repo, staged, ex.Message, ct).ConfigureAwait(false);
        }

        var report = partial.Value = new GateReport { Solution = config.Solution, GateRules = config.GateRules };
        PolicyInput? policy = null;
        if (worktree)
        {
            report = partial.Value = await ReviewPolicyRangeAsync(report, repo, config, options.PolicyRange, ct).ConfigureAwait(false);
        }
        else
        {
            // Step 4 before step 3 (ruling R62): a staged symbolic link or gitlink is a violation without being
            // gate-relevant. Violations are kept; the analysis still runs so that findings are reported with them.
            policy = await PolicyInputBuilder.BuildStagedAsync(repo, config.Baseline, config.Exclude, ct).ConfigureAwait(false);
            report = partial.Value = report with { PolicyViolations = PolicyChecker.Check(policy) };

            // Step 3: nothing staged can change the findings.
            if (!staged.Any(c => GateFileKinds.IsGateRelevant(c.Path, config.Baseline)
                    || (c.OldPath is not null && GateFileKinds.IsGateRelevant(c.OldPath, config.Baseline))))
            {
                return report.PolicyViolations.Count == 0 ? report with { Status = "fast-path" } : Decide(report, didNotRun: false);
            }
        }

        // Steps 5 and 6: the vetted rules and the tool pin.
        var registry = RuleRegistryFactory.CreateFromBaseDirectory();
        if (GateRulesProblem(config, registry) is { } rulesProblem)
        {
            return DidNotRun(report, rulesProblem);
        }

        var running = options.RunningToolVersion ?? CurrentToolVersion();
        foreach (var manifestPath in GateFileKinds.ToolManifestPaths)
        {
            var manifest = await ReadAsync(repo, manifestPath, worktree, ct).ConfigureAwait(false);
            if (!worktree)
            {
                manifest ??= await repo.ReadCommitFileAsync(Head, manifestPath, ct).ConfigureAwait(false);
            }

            if (ToolPinProblem(manifest, manifestPath, running) is { } pinProblem)
            {
                return DidNotRun(report, pinProblem, ToolRemedy);
            }
        }

        // Step 7: the index snapshot; MSBuild reads project files from disk, so they cannot be overlaid.
        IndexSnapshot? snapshot = null;
        if (!worktree)
        {
            snapshot = await IndexSnapshotBuilder.BuildAsync(repo, ct).ConfigureAwait(false);
            if (snapshot.UnstagedProjectFiles.Count > 0)
            {
                return DidNotRun(
                    report,
                    $"project files have unstaged changes: {string.Join(", ", snapshot.UnstagedProjectFiles)} — "
                    + "stage them if they are part of this change; otherwise tell the human");
            }
        }

        // Step 8: the analysis of the gate rules, retried once when the load fails.
        var request = new AnalysisRequest(RepoPaths.ToFullPath(repo.TopLevel, config.Solution))
        {
            RuleCodes = config.GateRules.ToHashSet(StringComparer.Ordinal),
            // Never null: a null overlay would keep the compile_commands.json ad-hoc fallback alive (silent partial analysis).
            Overlay = snapshot?.Overlay ?? s_noOverlay,
            UnsuppressibleLines = policy is null ? null : await UnsuppressibleLinesAsync(repo, policy, ct).ConfigureAwait(false),
            // The gate prints no dependency section: only an incomplete check in required mode (V055) matters.
            DependencyAudit = config.DependencyAudit == DependencyAuditMode.Required ? DependencyAuditMode.Required : DependencyAuditMode.Off,
        };
        if (options.ChangeCurrentDirectory)
        {
            Directory.SetCurrentDirectory(repo.TopLevel);
        }

        if (options.Progress is { } progress)
        {
            var scope = worktree
                ? "the working tree"
                : string.Create(CultureInfo.InvariantCulture, $"{staged.Count} staged file(s)");
            await progress.WriteLineAsync($"OpenVulScan gate: analyzing {config.Solution} for {scope}…").ConfigureAwait(false);
        }

        var (result, loadFailure) = await LoadAsync(report, request, analyze, ct).ConfigureAwait(false);
        if (loadFailure is not null)
        {
            return loadFailure;
        }

        if (result!.AnalyzedFilePaths.Count == 0)
        {
            return DidNotRun(report, $"no C# documents were loaded from {config.Solution}");
        }

        // Step 9: compile errors.
        var (compileErrors, headFailures) = await ClassifyCompileErrorsAsync(
            repo, result.CompilerErrors, staged, snapshot, request, analyze, ct).ConfigureAwait(false);
        report = partial.Value = report with { CompileErrors = compileErrors };
        if (headFailures is not null)
        {
            // Ruling R65: a HEAD compile that did not load cannot tell pre-existing errors from new ones.
            return DidNotRun(
                report,
                $"cannot compare compile errors with HEAD: {(headFailures.Count > 0 ? headFailures[0] : "no C# documents were loaded")}",
                fails: headFailures);
        }

        // Step 10: findings against the baseline as it will be committed.
        IReadOnlyList<BaselineEntry> baseline;
        try
        {
            baseline = ParseBaseline(await ReadAsync(repo, config.Baseline, worktree, ct).ConfigureAwait(false), config.Solution);
        }
        catch (FormatException ex)
        {
            return DidNotRun(report, $"baseline file is invalid: {ex.Message}");
        }

        report = MatchFindings(report, repo, config, registry, result, baseline, staged, snapshot);

        // Step 11.
        return report.CompileErrors.Count > 0 && report.CompileErrors.All(e => !e.Blocking)
            ? DidNotRun(report, "compile errors that also exist at HEAD (pre-existing breakage or an environment problem)")
            : Decide(report, didNotRun: false);
    }

    /// <summary>
    /// Worktree mode without <c>.openvulscan.json</c> on disk: not adopted, unless the CI range's <c>from</c> revision
    /// had the config, i.e. the range deletes it (exit 2; the range's policy changes are listed for review).
    /// </summary>
    private static async Task<GateReport> WorktreeMissingConfigAsync(GitRepository repo, string? range, CancellationToken ct)
    {
        if (range is null)
        {
            return new GateReport { Status = "not-adopted" };
        }

        var separator = range.IndexOf("..", StringComparison.Ordinal);
        if (separator <= 0 || separator + 2 >= range.Length || range.Contains("...", StringComparison.Ordinal))
        {
            return DidNotRun(new GateReport(), $"policy range unavailable: expected <from>..<to>, got '{range}'");
        }

        var from = range[..separator];
        var to = range[(separator + 2)..];

        // Both ends are resolved first: an unfetched <from> (shallow checkout) throws a GitException (exit 2) instead of
        // reading as "the config is absent there", which would pass a range that deletes it.
        var input = await PolicyInputBuilder
            .BuildRangeAsync(repo, from, to, OpenVulScanConfigLoader.DefaultBaseline, [], ct)
            .ConfigureAwait(false);
        if (await repo.ReadCommitFileAsync(from, GateFileKinds.ConfigPath, ct).ConfigureAwait(false) is null)
        {
            return new GateReport { Status = "not-adopted" };
        }

        return DidNotRun(
            new GateReport { PolicyChangesForReview = PolicyChecker.Check(input) },
            $"config deleted in {range}: {GateFileKinds.ConfigPath} exists at {from} but is missing from the working tree");
    }

    /// <summary>
    /// Step 2 with an unparsable config: a staged config change is a policy violation (steps 3-4 run with the default
    /// baseline and no excludes, exit 3); otherwise the committed config cannot be used (exit 2).
    /// </summary>
    private static async Task<GateReport> InvalidConfigAsync(
        GitRepository repo, IReadOnlyList<GitChange> staged, string message, CancellationToken ct)
    {
        var report = new GateReport();
        if (staged.Any(c => GateFileKinds.SamePath(c.Path, GateFileKinds.ConfigPath)
                || GateFileKinds.SamePath(c.OldPath, GateFileKinds.ConfigPath)))
        {
            var input = await PolicyInputBuilder.BuildStagedAsync(repo, OpenVulScanConfigLoader.DefaultBaseline, [], ct)
                .ConfigureAwait(false);
            report = report with { PolicyViolations = PolicyChecker.Check(input) };
        }

        return DidNotRun(report, message);
    }

    /// <summary>Worktree mode: policy changes of <c>from..to</c> for the human to review; never affects the exit code.</summary>
    private static async Task<GateReport> ReviewPolicyRangeAsync(
        GateReport report, GitRepository repo, OpenVulScanConfig config, string? range, CancellationToken ct)
    {
        if (range is null)
        {
            return report;
        }

        var separator = range.IndexOf("..", StringComparison.Ordinal);
        if (separator <= 0 || separator + 2 >= range.Length)
        {
            return report with { Notice = $"policy range unavailable: expected <from>..<to>, got '{range}'" };
        }

        try
        {
            var input = await PolicyInputBuilder
                .BuildRangeAsync(repo, range[..separator], range[(separator + 2)..], config.Baseline, config.Exclude, ct)
                .ConfigureAwait(false);
            return report with { PolicyChangesForReview = PolicyChecker.Check(input) };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
#pragma warning disable CA1031 // Informational only: any failure (e.g. a range base gone after a force push) becomes a notice.
        catch (Exception ex)
        {
            return report with { Notice = $"policy range unavailable: {ex.Message}" };
        }
#pragma warning restore CA1031
    }

    private static string? GateRulesProblem(OpenVulScanConfig config, RuleRegistry registry)
    {
        if (config.GateRules.Count == 0)
        {
            return "gate.rules is empty";
        }

        var unknown = config.GateRules.Where(code => registry.GetByCode(code) is null).ToList();
        return unknown.Count == 0 ? null : $"unknown gate rule(s): {string.Join(", ", unknown)}";
    }

    /// <summary>
    /// Amendment A6: the version of the manifest's <c>openvulscan.cli</c> entry must be the running one
    /// (OrdinalIgnoreCase). Called for each of <see cref="GateFileKinds.ToolManifestPaths"/>; no manifest or no
    /// entry: nothing to check.
    /// </summary>
    private static string? ToolPinProblem(string? manifest, string manifestPath, string running)
    {
        if (manifest is null)
        {
            return null;
        }

        var pins = new List<string?>();
        try
        {
            using var document = JsonDocument.Parse(manifest, s_manifestOptions);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var tools in document.RootElement.EnumerateObject())
                {
                    if (!tools.Name.Equals("tools", StringComparison.OrdinalIgnoreCase) || tools.Value.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    foreach (var tool in tools.Value.EnumerateObject())
                    {
                        if (tool.Name.Equals(GateFileKinds.ToolManifestKey, StringComparison.OrdinalIgnoreCase))
                        {
                            pins.Add(VersionOf(tool.Value));
                        }
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            return $"{manifestPath} is not valid JSON: {ex.Message}";
        }

        var mismatches = pins.Where(pin => !string.Equals(pin, running, StringComparison.OrdinalIgnoreCase)).ToList();
        return mismatches.Count == 0 ? null : $"running ovs {running} but the repository pins {mismatches[0] ?? "no version"}";
    }

    private static string? VersionOf(JsonElement tool)
    {
        if (tool.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in tool.EnumerateObject())
        {
            if (property.Name.Equals("version", StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.String)
            {
                return property.Value.GetString();
            }
        }

        return null;
    }

    private static string CurrentToolVersion()
    {
        var version = typeof(GateRunner).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? "0.0.0";
        var plus = version.IndexOf('+', StringComparison.Ordinal);
        return plus < 0 ? version : version[..plus];
    }

    /// <summary>
    /// Amendment A3, ruling R57: the lines the commit adds are never suppressed — every line of a C# file treated
    /// as added (Roslyn's line count), otherwise its (refined) added lines.
    /// </summary>
    private static async Task<Dictionary<string, IReadOnlySet<int>>> UnsuppressibleLinesAsync(
        GitRepository repo, PolicyInput policy, CancellationToken ct)
    {
        var otherParents = new List<(string Rev, Dictionary<string, GitFileLineChanges> Changes)>();
        foreach (var rev in await repo.GetOtherParentRevsAsync(ct).ConfigureAwait(false))
        {
            var changes = await repo.GetStagedLineChangesAsync(rev, ct).ConfigureAwait(false);
            otherParents.Add((rev, changes.ToDictionary(c => c.Path, StringComparer.Ordinal)));
        }

        var lines = new Dictionary<string, IReadOnlySet<int>>(RepoPaths.PathComparer);
        foreach (var file in policy.Files)
        {
            if (file.NewText is null || !GateFileKinds.IsCSharp(file.Change.Path))
            {
                continue;
            }

            IReadOnlySet<int> added = file.OldText is null || file.TreatedAsAdded
                ? Enumerable.Range(1, SourceText.From(file.NewText).Lines.Count).ToHashSet()
                : file.AddedLines;
            lines[FullPath(repo, file.Change.Path)] = otherParents.Count == 0
                ? added
                : await AddedAgainstOtherParentsAsync(repo, file.Change.Path, added, otherParents, ct).ConfigureAwait(false);
        }

        return lines;
    }

    /// <summary>
    /// Ruling R67 (merges, cherry-picks, reverts): of <paramref name="added"/>, only the lines that are also added
    /// against every other parent — a line that comes from the merged branch keeps its human suppression. A parent
    /// whose lines cannot be trusted (no file at the same path, a rename or copy pairing (R70), UTF-16/32, a lone CR
    /// or a Unicode line break) removes nothing.
    /// </summary>
    private static async Task<IReadOnlySet<int>> AddedAgainstOtherParentsAsync(
        GitRepository repo,
        string path,
        IReadOnlySet<int> added,
        IReadOnlyList<(string Rev, Dictionary<string, GitFileLineChanges> Changes)> otherParents,
        CancellationToken ct)
    {
        var newBlob = await repo.ReadIndexBlobAsync(path, ct).ConfigureAwait(false);
        if (newBlob is null || newBlob.WideEncoding)
        {
            return added;
        }

        var result = new HashSet<int>(added);
        foreach (var (rev, changes) in otherParents)
        {
            var lineChanges = changes.GetValueOrDefault(path);
            if (lineChanges?.OldPath is { } oldPath && !string.Equals(oldPath, path, StringComparison.Ordinal))
            {
                // Ruling R70: a rename or copy pairing can bring content from another kind of file or an excluded
                // path (as R22 guards for the HEAD diff); such a parent removes nothing.
                continue;
            }

            var parentBlob = await repo.ReadCommitBlobAsync(rev, path, ct).ConfigureAwait(false);
            if (parentBlob is null || parentBlob.WideEncoding)
            {
                continue;
            }

            var refined = LineChangeRefiner.Refine(
                parentBlob.Text,
                newBlob.Text,
                lineChanges?.AddedLines ?? new HashSet<int>(),
                lineChanges?.RemovedLines ?? new HashSet<int>());
            if (refined is { } sets)
            {
                result.IntersectWith(sets.Added);
            }
        }

        return result;
    }

    /// <summary>
    /// Step 8 (amendment A1): a message naming NETSDK1004 or project.assets.json means "not restored" (no retry);
    /// any other exception or a fail other than V053 (compile errors cover it) is retried once.
    /// </summary>
    private static async Task<(AnalysisResult? Result, GateReport? Failure)> LoadAsync(
        GateReport report,
        AnalysisRequest request,
        Func<AnalysisRequest, CancellationToken, Task<AnalysisResult>> analyze,
        CancellationToken ct)
    {
        var messages = new List<string>();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            AnalysisResult? result = null;
            List<string> failures;
            try
            {
                result = await analyze(request, ct).ConfigureAwait(false);
                failures = result.Fails.Where(f => f.Code != "V053").Select(f => $"{f.Code}: {f.Message}").ToList();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // A load can fail in any way (MSBuild, SDK, workspace); it is retried once, then refused (exit 2).
            catch (Exception ex)
            {
                failures = [Messages(ex)];
            }
#pragma warning restore CA1031

            if (failures.Count == 0)
            {
                return (result, null);
            }

            if (failures.Any(IsNotRestored))
            {
                // Ruling R64: a plain restore is a no-op when the assets file exists but is corrupt.
                return (null, DidNotRun(report, "project(s) are not restored", "run 'dotnet restore --force'", failures));
            }

            if (failures.All(f => f.StartsWith("V055:", StringComparison.Ordinal)))
            {
                // Deterministic: the same restore log gives the same gap, so a retry only spends the time limit.
                return (null, DidNotRun(
                    report,
                    "the dependency vulnerability check is incomplete (dependencyAudit: required)",
                    "make NuGet audit complete (audit source reachable, NuGetAudit not false, NuGetAuditMode=all) and run 'dotnet restore --force', or change dependencyAudit in .openvulscan.json",
                    failures));
            }

            messages.AddRange(failures);
        }

        return (null, DidNotRun(report, $"the solution failed to load twice: {messages[0]}", fails: messages));
    }

    private static bool IsNotRestored(string message) =>
        message.Contains("NETSDK1004", StringComparison.Ordinal)
        || message.Contains("project.assets.json", StringComparison.OrdinalIgnoreCase);

    /// <summary>The exception's message followed by those of its inner exceptions.</summary>
    private static string Messages(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" ---> ", messages);
    }

    /// <summary>
    /// Step 9 (amendment A5). Worktree mode: every error blocks. Index mode: an error in a file the commit adds or
    /// changes blocks, and so does every error when the commit stages a project or build file; otherwise the other
    /// errors are compared with a compile of HEAD's text of the staged files: as many errors with the same path, id and
    /// message as occur there are pre-existing, any other blocks (ruling R65: counted, not merely present).
    /// <c>HeadFailures</c> is non-null when that compile did not load (its non-V053 fails; empty when it loaded no
    /// documents): the errors then keep their first classification.
    /// </summary>
    private static async Task<(IReadOnlyList<GateCompileError> Errors, IReadOnlyList<string>? HeadFailures)> ClassifyCompileErrorsAsync(
        GitRepository repo,
        IReadOnlyList<Diagnostic> errors,
        IReadOnlyList<GitChange> staged,
        IndexSnapshot? snapshot,
        AnalysisRequest request,
        Func<AnalysisRequest, CancellationToken, Task<AnalysisResult>> analyze,
        CancellationToken ct)
    {
        var all = errors.Select(d => ToCompileError(repo, d, snapshot)).ToList();
        if (snapshot is null)
        {
            return (all.Select(e => e with { Blocking = true }).ToList(), null);
        }

        var changed = ChangedPaths(staged);
        var stagesBuildFile = staged.Any(c => GateFileKinds.IsProjectOrBuildFile(c.Path)
            || (c.OldPath is not null && GateFileKinds.IsProjectOrBuildFile(c.OldPath)));
        var classified = all
            .Select(e => e with { Blocking = stagesBuildFile || (e.Path is not null && changed.Contains(e.Path)) })
            .ToList();
        if (classified.All(e => e.Blocking))
        {
            return (classified, null);
        }

        var head = await analyze(
            request with
            {
                RuleCodes = new HashSet<string>(StringComparer.Ordinal),
                Overlay = await HeadOverlayAsync(repo, staged, snapshot, ct).ConfigureAwait(false),
                UnsuppressibleLines = null,
            },
            ct).ConfigureAwait(false);
        var headFailures = head.Fails.Where(f => f.Code != "V053").Select(f => $"{f.Code}: {f.Message}").ToList();
        if (headFailures.Count > 0 || head.AnalyzedFilePaths.Count == 0)
        {
            return (classified, headFailures);
        }

        var atHead = head.CompilerErrors
            .Select(d => ToCompileError(repo, d, null))
            .CountBy(e => (e.Path, e.Id, e.Message))
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var result = new List<GateCompileError>(classified.Count);
        foreach (var error in classified)
        {
            var key = (error.Path, error.Id, error.Message);
            if (!error.Blocking && atHead.TryGetValue(key, out var left) && left > 0)
            {
                atHead[key] = left - 1;
                result.Add(error);
            }
            else
            {
                result.Add(error with { Blocking = true });
            }
        }

        return (result, null);
    }

    /// <summary>
    /// The snapshot overlay with HEAD's text of every staged C# file: M/T/D → HEAD text, A/C → removed, R → HEAD text
    /// at the old path and removed at the new one.
    /// </summary>
    private static async Task<Dictionary<string, string?>> HeadOverlayAsync(
        GitRepository repo, IReadOnlyList<GitChange> staged, IndexSnapshot snapshot, CancellationToken ct)
    {
        var overlay = new Dictionary<string, string?>(snapshot.Overlay, RepoPaths.PathComparer);
        foreach (var change in staged)
        {
            if (change.Status is 'A' or 'C' or 'R' && GateFileKinds.IsCSharp(change.Path))
            {
                overlay[FullPath(repo, change.Path)] = null;
            }

            var headPath = change.Status switch
            {
                'M' or 'T' or 'D' => change.Path,
                'R' => change.OldPath,
                _ => null,
            };
            if (headPath is not null && GateFileKinds.IsCSharp(headPath))
            {
                overlay[FullPath(repo, headPath)] = await repo.ReadCommitFileAsync(Head, headPath, ct).ConfigureAwait(false);
            }
        }

        return overlay;
    }

    private static GateCompileError ToCompileError(GitRepository repo, Diagnostic diagnostic, IndexSnapshot? snapshot)
    {
        var message = diagnostic.GetMessage(CultureInfo.InvariantCulture);
        var span = diagnostic.Location.GetLineSpan();
        if (string.IsNullOrEmpty(span.Path))
        {
            return new GateCompileError(diagnostic.Id, message, null, null, null, Blocking: false, HasUnstagedChanges: false);
        }

        var full = Path.GetFullPath(span.Path);
        return new GateCompileError(
            diagnostic.Id,
            message,
            RepoPaths.ToRepoRelative(repo.TopLevel, full) ?? full.Replace('\\', '/'),
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            Blocking: false,
            HasUnstagedChanges: snapshot is not null && snapshot.Overlay.ContainsKey(full));
    }

    /// <summary>Baseline entries (none when the file is absent); a v1 file is rebased onto the top level.</summary>
    private static IReadOnlyList<BaselineEntry> ParseBaseline(string? text, string solution)
    {
        if (text is null)
        {
            return [];
        }

        var document = BaselineFile.Parse(text);
        if (document.Version >= 2)
        {
            return document.Entries;
        }

        var slash = solution.LastIndexOf('/');
        return BaselineFile.RebaseV1(document.Entries, slash < 0 ? string.Empty : solution[..slash]);
    }

    /// <summary>
    /// Step 10: gate-rule findings matched against the gate-rule baseline entries (paths exist when they are in the
    /// index; on disk in worktree mode), then the <c>exclude</c> globs.
    /// </summary>
    private static GateReport MatchFindings(
        GateReport report,
        GitRepository repo,
        OpenVulScanConfig config,
        RuleRegistry registry,
        AnalysisResult result,
        IReadOnlyList<BaselineEntry> baseline,
        IReadOnlyList<GitChange> staged,
        IndexSnapshot? snapshot)
    {
        var rules = config.GateRules.ToHashSet(StringComparer.Ordinal);
        var diagnostics = result.Diagnostics.Where(d => rules.Contains(d.Id)).ToList();
        var findings = diagnostics.Select(d => BaselineFinding.FromDiagnostic(d, repo.TopLevel)).ToList();
        var entries = baseline.Where(e => rules.Contains(e.RuleCode)).ToList();
        Func<string, bool> pathExists = snapshot is null
            ? path => BaselineFile.BaselinePathExists(repo.TopLevel, path)
            : snapshot.IndexPaths.Contains;
        var match = BaselineMatcher.Match(findings, entries, pathExists);

        var changed = ChangedPaths(staged);
        var newFindings = match.NewFindings
            .Where(i => !IsExcluded(findings[i].FilePath, config.Exclude))
            .Select(i => ToGateFinding(diagnostics[i], findings[i], registry, snapshot is null || changed.Contains(findings[i].FilePath)))
            .ToList();
        // Ruling R56: a finding that consumed an entry of a file no longer in the index is not new, but stays visible.
        var orphans = match.Matched
            .Where(pair => pair.IsOrphanMatch)
            .Select(pair =>
            {
                var finding = findings[pair.FindingIndex];
                return new GateOrphanMatch(finding.RuleCode, finding.FilePath, finding.Line, pair.Entry.FilePath);
            })
            .ToList();

        return report with
        {
            BaselineEntries = entries.Count,
            BaselinedCount = match.Matched.Count,
            NewFindings = newFindings,
            StaleBaselineEntries = match.StaleEntries.Count,
            OrphanMatches = orphans,
            NotAnalyzedFiles = snapshot is null ? [] : NotAnalyzed(repo, config, result, staged),
        };
    }

    /// <summary>Amendment A7: staged C# files (added, modified, renamed, copied) that no loaded project contains.</summary>
    private static List<string> NotAnalyzed(
        GitRepository repo, OpenVulScanConfig config, AnalysisResult result, IReadOnlyList<GitChange> staged)
    {
        var analyzed = result.AnalyzedFilePaths.Select(Path.GetFullPath).ToHashSet(RepoPaths.PathComparer);
        return staged
            .Where(c => c.Status is 'A' or 'M' or 'R' or 'C'
                && GateFileKinds.IsCSharp(c.Path)
                && !analyzed.Contains(FullPath(repo, c.Path))
                && !IsExcluded(c.Path, config.Exclude))
            .Select(c => c.Path)
            .ToList();
    }

    private static GateFinding ToGateFinding(
        Diagnostic diagnostic, BaselineFinding finding, RuleRegistry registry, bool inChangedFile)
    {
        var span = diagnostic.Location.GetLineSpan();
        var title = registry.GetByCode(diagnostic.Id)?.Title;
        return new GateFinding(
            diagnostic.Id,
            string.IsNullOrEmpty(title) ? diagnostic.Descriptor.Title.ToString(CultureInfo.InvariantCulture) : title,
            diagnostic.GetMessage(CultureInfo.InvariantCulture),
            finding.FilePath,
            finding.Line,
            finding.Column,
            span.EndLinePosition.Line + 1,
            span.EndLinePosition.Character + 1,
            Snippet(diagnostic),
            finding.Fingerprint,
            inChangedFile);
    }

    /// <summary>The flagged line, trimmed.</summary>
    private static string Snippet(Diagnostic diagnostic)
    {
        var text = diagnostic.Location.SourceTree?.GetText();
        var line = diagnostic.Location.GetLineSpan().StartLinePosition.Line;
        return text is not null && line < text.Lines.Count ? text.Lines[line].ToString().Trim() : string.Empty;
    }

    private static bool IsExcluded(string path, IReadOnlyList<string> exclude) =>
        exclude.Any(glob => PathGlob.IsMatch(path, glob));

    /// <summary>New-side paths of staged additions, modifications, renames, copies and type changes.</summary>
    private static HashSet<string> ChangedPaths(IReadOnlyList<GitChange> staged) =>
        staged.Where(c => c.Status is 'A' or 'M' or 'R' or 'C' or 'T').Select(c => c.Path).ToHashSet(RepoPaths.PathComparer);

    private static async Task<string?> ReadAsync(GitRepository repo, string path, bool fromDisk, CancellationToken ct)
    {
        if (!fromDisk)
        {
            return await repo.ReadIndexFileAsync(path, ct).ConfigureAwait(false);
        }

        var full = RepoPaths.ToFullPath(repo.TopLevel, path);
        return File.Exists(full) ? await File.ReadAllTextAsync(full, ct).ConfigureAwait(false) : null;
    }

    private static string FullPath(GitRepository repo, string relative) =>
        Path.GetFullPath(Path.Combine(repo.TopLevel, relative));

    private static GateReport DidNotRun(
        GateReport report, string notice, string? remedy = null, IReadOnlyList<string>? fails = null) =>
        Decide(
            report with
            {
                Notice = report.Notice is null ? notice : $"{notice}; {report.Notice}",
                Remedy = remedy,
                Fails = fails ?? [],
            },
            didNotRun: true);

    /// <summary>Step 11: exit code and status (3 policy &gt; 2 did not run &gt; 1 blocked &gt; 0).</summary>
    private static GateReport Decide(GateReport report, bool didNotRun)
    {
        var blocking = report.NewFindings.Count > 0 || report.CompileErrors.Any(e => e.Blocking);
        var exitCode = GateExitCodes.Decide(report.PolicyViolations.Count > 0, didNotRun, blocking);
        return report with
        {
            ExitCode = exitCode,
            Status = exitCode switch
            {
                GateExitCode.PolicyViolation => "policy-violation",
                GateExitCode.DidNotRun => "did-not-run",
                GateExitCode.Blocked => "blocked",
                _ => "passed",
            },
        };
    }
}
