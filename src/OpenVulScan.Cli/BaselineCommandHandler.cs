using System.Globalization;
using System.Text;

namespace OpenVulScan;

internal enum BaselineOperation
{
    Create,
    Update,
    Prune,
    Diff,
}

internal sealed record BaselineOptions(
    BaselineOperation Operation,
    string? Path,
    string? BaselinePath,
    IReadOnlyList<string> Rules,
    IReadOnlyList<string> Tags,
    string WorkingDirectory);

/// <summary>
/// create / update / prune / diff on the shared matcher. All commands analyze the working tree and
/// refuse (exit 2, file untouched) when the analysis reports any fail.
/// </summary>
internal static class BaselineCommandHandler
{
    private sealed record Row(string Text, BaselineEntry? Entry);

    private sealed record Context(
        BaselineOptions Options,
        string Root,
        string BaselinePath,
        IReadOnlySet<string>? RuleSet,
        IReadOnlyList<BaselineFinding> Findings);

    public static async Task<int> ExecuteAsync(
        BaselineOptions options,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        try
        {
            return await RunAsync(options, output, error, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
#pragma warning disable CA1031 // Any other failure (config, baseline file, project load) is an exit-2 infrastructure error.
        catch (Exception ex)
        {
            await error.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(false);
            return 2;
        }
#pragma warning restore CA1031
    }

    private static async Task<int> RunAsync(
        BaselineOptions options,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        var operation = options.Operation;
        var explicitRules = options.Rules.Count > 0 || options.Tags.Count > 0;
        if (operation == BaselineOperation.Update && !explicitRules)
        {
            await error.WriteLineAsync("Error: 'baseline update' requires --rules or --tags.").ConfigureAwait(false);
            return 2;
        }

        var workingDirectory = Path.GetFullPath(options.WorkingDirectory);
        var root = RepoPaths.FindRoot(workingDirectory);

        OpenVulScanConfig? config = null;
        if (root is not null)
        {
            var configPath = System.IO.Path.Combine(root, OpenVulScanConfigLoader.FileName);
            if (File.Exists(configPath))
            {
                config = OpenVulScanConfigLoader.Parse(await File.ReadAllTextAsync(configPath, ct).ConfigureAwait(false));
            }
        }

        var solution = options.Path is not null
            ? Path.GetFullPath(options.Path, workingDirectory)
            : config is not null && root is not null ? RepoPaths.ToFullPath(root, config.Solution) : null;
        if (solution is null)
        {
            await error.WriteLineAsync("Error: no solution or project given and no .openvulscan.json found.").ConfigureAwait(false);
            return 2;
        }

        var solutionDirectory = System.IO.Path.GetDirectoryName(solution) ?? workingDirectory;
        root ??= solutionDirectory;
        var baselinePath = Path.GetFullPath(
            options.BaselinePath ?? config?.Baseline ?? OpenVulScanConfigLoader.DefaultBaseline, root);

        // The baseline file as rows of text; legacy files are converted (rebased) to v2 text first.
        var rows = new List<Row>();
        var fileExists = File.Exists(baselinePath);
        if (fileExists)
        {
            rows = ReadRows(await File.ReadAllTextAsync(baselinePath, ct).ConfigureAwait(false), root, solutionDirectory);
        }
        else if (operation is BaselineOperation.Prune or BaselineOperation.Diff)
        {
            await error.WriteLineAsync($"Error: baseline file not found: {baselinePath}").ConfigureAwait(false);
            return 2;
        }

        var codes = options.Rules;
        if (!explicitRules && config is not null)
        {
            codes = config.GateRules;
        }

        var selection = RuleSelection.Resolve(RuleRegistryFactory.CreateFromBaseDirectory(), codes, options.Tags);
        if (selection.UnknownCodes.Count > 0 || selection.UnknownTags.Count > 0)
        {
            if (selection.UnknownCodes.Count > 0)
            {
                await error.WriteLineAsync($"Error: Unknown rule code(s): {string.Join(", ", selection.UnknownCodes)}").ConfigureAwait(false);
            }

            if (selection.UnknownTags.Count > 0)
            {
                await error.WriteLineAsync($"Error: Unknown tag(s): {string.Join(", ", selection.UnknownTags)}").ConfigureAwait(false);
            }

            return 2;
        }

        var ruleSet = selection.Codes;
        if (!explicitRules && config is null && operation is BaselineOperation.Prune or BaselineOperation.Diff)
        {
            ruleSet = rows.Where(r => r.Entry is not null).Select(r => r.Entry!.RuleCode).ToHashSet(StringComparer.Ordinal);
            if (ruleSet.Count == 0)
            {
                await output.WriteLineAsync("Baseline has no entries; nothing to do.").ConfigureAwait(false);
                return 0;
            }
        }

        var result = await AnalysisRunner.RunAsync(
            new AnalysisRequest(solution)
            {
                Exclude = config?.Exclude,
                RuleCodes = ruleSet,
                // Baselines hold code findings: only an incomplete check in required mode (V055) stops them.
                DependencyAudit = config?.DependencyAudit == DependencyAuditMode.Required ? DependencyAuditMode.Required : DependencyAuditMode.Off,
            },
            ct).ConfigureAwait(false);

        // A tree that does not compile can hide findings, so prune would delete legitimate rows.
        if (result.Fails.Count > 0 || result.CompilerErrors.Count > 0)
        {
            foreach (var fail in result.Fails)
            {
                await error.WriteLineAsync($"Error: analysis incomplete, {fail.Code}: {fail.Message}").ConfigureAwait(false);
            }

            foreach (var d in result.CompilerErrors.Take(5))
            {
                var span = d.Location.GetLineSpan();
                await error.WriteLineAsync(
                    $"Error: compile error {d.Id} at {span.Path}:{span.StartLinePosition.Line + 1}").ConfigureAwait(false);
            }

            if (result.CompilerErrors.Count > 5)
            {
                await error.WriteLineAsync($"Error: ... and {result.CompilerErrors.Count - 5} more compile error(s).").ConfigureAwait(false);
            }

            await error.WriteLineAsync($"The baseline was not changed: {baselinePath}").ConfigureAwait(false);
            return 2;
        }

        // Findings outside the repository can never be written (rows must be repo-relative).
        var all = result.Diagnostics.Select(d => BaselineFinding.FromDiagnostic(d, root)).ToList();
        var findings = all.Where(f => BaselineFile.IsRepoRelative(f.FilePath)).ToList();
        if (findings.Count < all.Count)
        {
            await output.WriteLineAsync(
                $"{all.Count - findings.Count} finding(s) outside the repository are not written to the baseline.").ConfigureAwait(false);
        }

        var context = new Context(options, root, baselinePath, ruleSet, findings);
        return operation switch
        {
            BaselineOperation.Create => await CreateAsync(context, output).ConfigureAwait(false),
            BaselineOperation.Update => await UpdateAsync(context, rows, output).ConfigureAwait(false),
            BaselineOperation.Prune => await PruneAsync(context, rows, output, ct).ConfigureAwait(false),
            _ => await DiffAsync(context, rows, output).ConfigureAwait(false),
        };
    }

    private static async Task<int> CreateAsync(Context context, TextWriter output)
    {
        var entries = context.Findings.Select(ToEntry).ToList();
        BaselineFile.Write(context.BaselinePath, entries);
        await output.WriteLineAsync($"Baseline created with {entries.Count} entries: {context.BaselinePath}").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> UpdateAsync(Context context, List<Row> rows, TextWriter output)
    {
        var existing = rows.Where(r => r.Entry is not null).Select(r => r.Entry!).ToList();
        var match = BaselineMatcher.Match(context.Findings, InRuleSet(context, existing), PathExists(context));

        var added = match.NewFindings.Select(i => ToEntry(context.Findings[i])).ToList();
        BaselineFile.Write(context.BaselinePath, [.. existing, .. added]);
        await output.WriteLineAsync(
            $"Baseline updated: {added.Count} new entries, {existing.Count} preserved, {existing.Count + added.Count} total.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> PruneAsync(Context context, List<Row> rows, TextWriter output, CancellationToken ct)
    {
        var entries = InRuleSet(context, rows.Where(r => r.Entry is not null).Select(r => r.Entry!).ToList());
        var match = BaselineMatcher.Match(context.Findings, entries, PathExists(context));

        // Rows are edited as text so that every untouched row stays byte-identical (mergeable branches).
        var rowOf = new Dictionary<BaselineEntry, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < rows.Count; i++)
        {
            if (rows[i].Entry is { } entry)
            {
                rowOf[entry] = i;
            }
        }

        var remove = new HashSet<int>();
        foreach (var stale in match.StaleEntries)
        {
            remove.Add(rowOf[stale]);
        }

        var rewritten = 0;
        var texts = rows.Select(r => r.Text).ToList();
        foreach (var pair in match.Matched.Where(p => p.IsOrphanMatch))
        {
            var index = rowOf[pair.Entry];
            var finding = context.Findings[pair.FindingIndex];
            var terminator = texts[index].EndsWith('\r') ? "\r" : string.Empty;
            texts[index] = FormatRow(finding.RuleCode, finding.FilePath, finding.Line, finding.Column, pair.Entry.Fingerprint) + terminator;
            rewritten++;
        }

        if (remove.Count > 0 || rewritten > 0)
        {
            var kept = texts.Where((_, i) => !remove.Contains(i));
            await File.WriteAllTextAsync(
                context.BaselinePath,
                string.Join('\n', kept),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                ct).ConfigureAwait(false);
        }

        await output.WriteLineAsync(
            $"Baseline pruned: {remove.Count} stale removed, {rewritten} moved, {entries.Count - remove.Count} kept in the analyzed rules.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> DiffAsync(Context context, List<Row> rows, TextWriter output)
    {
        var entries = InRuleSet(context, rows.Where(r => r.Entry is not null).Select(r => r.Entry!).ToList());
        var match = BaselineMatcher.Match(context.Findings, entries, PathExists(context));

        foreach (var i in match.NewFindings)
        {
            var f = context.Findings[i];
            await output.WriteLineAsync($"+ {f.RuleCode} {f.FilePath}:{f.Line}:{f.Column}").ConfigureAwait(false);
        }

        foreach (var e in match.StaleEntries)
        {
            await output.WriteLineAsync($"- {e.RuleCode} {e.FilePath}:{e.Line}").ConfigureAwait(false);
        }

        await output.WriteLineAsync($"{match.NewFindings.Count} new, {match.StaleEntries.Count} stale.").ConfigureAwait(false);
        return match.NewFindings.Count > 0 ? 1 : 0;
    }

    private static List<Row> ReadRows(string text, string root, string solutionDirectory)
    {
        var document = BaselineFile.Parse(text);
        if (document.Version < 2)
        {
            var relative = RepoPaths.ToRepoRelative(root, solutionDirectory) ?? string.Empty;
            text = BaselineFile.Serialize(BaselineFile.RebaseV1(document.Entries, relative));
        }
        else if (text.Length > 0 && text[0] == (char)0xFEFF)
        {
            text = text[1..];
        }

        var rows = new List<Row>();
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.TrimEnd('\r');
            var isRow = trimmed.Length > 0 && !trimmed.StartsWith('#') && !string.IsNullOrWhiteSpace(trimmed);
            rows.Add(new Row(line, isRow ? BaselineFile.ParseRow(trimmed) : null));
        }

        return rows;
    }

    private static List<BaselineEntry> InRuleSet(Context context, List<BaselineEntry> entries) =>
        context.RuleSet is null
            ? entries
            : entries.Where(e => context.RuleSet.Contains(e.RuleCode)).ToList();

    private static Func<string, bool> PathExists(Context context)
    {
        var root = context.Root;
        return p => BaselineFile.BaselinePathExists(root, p);
    }

    private static BaselineEntry ToEntry(BaselineFinding f) =>
        new(f.RuleCode, f.FilePath, f.Line, f.Column, f.Fingerprint);

    private static string FormatRow(string rule, string path, int line, int column, string fingerprint) =>
        string.Create(CultureInfo.InvariantCulture, $"{rule}\t{path}\t{line}\t{column}\t{fingerprint}");
}
