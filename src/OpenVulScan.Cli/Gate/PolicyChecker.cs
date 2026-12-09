using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenVulScan;

internal enum PolicyViolationKind
{
    SuppressionAdded,
    EnableBlockRemoved,
    SilencingRouteAdded,
    ProtectedFileChanged,
    BaselineGrew,
}

/// <summary>
/// One blocked change. <see cref="Line"/> is a new-side line for something added, an old-side line for something
/// removed, and null for whole-file checks. <see cref="Detail"/> is for the human; protected-file and baseline
/// details end with the restore command the human may run.
/// </summary>
internal sealed record PolicyViolation(PolicyViolationKind Kind, string Path, int? Line, string Detail);

/// <summary>
/// One changed file. Line sets come from a whitespace-insensitive diff (old-side numbering for removed lines).
/// <see cref="OtherParentTexts"/> has one entry per other parent (merge, cherry-pick, revert): the text of
/// <c>Change.Path</c> there, or null when absent.
/// </summary>
internal sealed record PolicyFileInput(
    GitChange Change,
    string? OldText,
    string? NewText,
    IReadOnlySet<int> AddedLines,
    IReadOnlySet<int> RemovedLines,
    IReadOnlyList<string?> OtherParentTexts)
{
    /// <summary>
    /// The line sets are not git's: every new line is added because git's numbering of the file is untrustworthy
    /// (rulings R22, R37, R43, R54). Every old line is removed too, except on the R22 and added-file paths, which
    /// carry no old text or none that counts.
    /// </summary>
    public bool TreatedAsAdded { get; init; }
}

internal sealed record PolicyInput(
    IReadOnlyList<PolicyFileInput> Files,
    string BaselinePath,
    IReadOnlySet<string> NewSidePaths)
{
    /// <summary>New-side paths of changes (any file, deletions excluded) whose new mode is 120000, a symbolic link.</summary>
    public IReadOnlyList<string> SymlinkPaths { get; init; } = [];

    /// <summary>New-side paths of changes (deletions excluded) whose new mode is 160000, a gitlink (submodule).</summary>
    public IReadOnlyList<string> GitlinkPaths { get; init; } = [];
}

/// <summary>
/// The commit policy: the agent never adds, moves, retargets or widens a suppression, never adds another silencing
/// route, never changes a protected file and never grows the baseline. A change "brought by another parent" (the
/// condition holds for some other parent's text) was approved on that branch and passes.
/// </summary>
internal static partial class PolicyChecker
{
    private const string PinAbsent = "absent";
    private const string PinUnknown = "unknown";
    private const string PinUnparsable = "unparsable";

    private static readonly JsonDocumentOptions s_manifestOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    public static IReadOnlyList<PolicyViolation> Check(PolicyInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var violations = new List<PolicyViolation>();
        HashSet<string>? newSidePaths = null;
        foreach (var file in input.Files)
        {
            CheckProtectedFiles(file, violations);
            CheckBaseline(file, input.BaselinePath, violations);

            var context = new FileContext(file);
            CheckSdkNames(context, violations);
            CheckAddedMarkers(context, violations);
            CheckActivatedMarkers(context, violations);
            CheckRemovedEnableBlocks(context, violations);
            CheckConditionalsAroundEnableBlocks(context, violations);

            // Always, even when a line check already blocks this file: a decoy must not hide a widening (ruling R41).
            CheckScopeWidening(context, violations);

            if (GateFileKinds.GetCategory(context.Path) is GateFileCategory.Slnx or GateFileCategory.Sln)
            {
                newSidePaths ??= new HashSet<string>(input.NewSidePaths, StringComparer.OrdinalIgnoreCase);
                CheckSolutionEntries(context, newSidePaths, violations);
            }
        }

        // Ruling R32(b): a link can pull files from outside the repository (or from excluded paths) into the build,
        // where no diff shows their changes.
        foreach (var path in input.SymlinkPaths)
        {
            violations.Add(new PolicyViolation(
                PolicyViolationKind.SilencingRouteAdded, path, null, "symbolic link (mode 120000) added or changed"));
        }

        // Ruling R38: a gitlink (submodule) brings in a whole tree the gate never reads.
        foreach (var path in input.GitlinkPaths)
        {
            violations.Add(new PolicyViolation(
                PolicyViolationKind.SilencingRouteAdded, path, null, "gitlink (mode 160000, a submodule) added or changed"));
        }

        return violations;
    }

    /// <summary>
    /// What a marker of <paramref name="kind"/> on an added or activated line is. An enable-block only ends a block
    /// (it can never widen one), solution entries are checked by <see cref="CheckSolutionEntries"/> and SDK
    /// references by name in <see cref="CheckSdkNames"/>.
    /// </summary>
    private static PolicyViolationKind? ViolationKindFor(SilencingKind kind) => kind switch
    {
        SilencingKind.OvsDirective or SilencingKind.OvsDisableBlock or SilencingKind.SuppressMessage => PolicyViolationKind.SuppressionAdded,
        SilencingKind.AutoGeneratedMarker or SilencingKind.CompileExclusion or SilencingKind.CompileItem
            or SilencingKind.ProjectImport => PolicyViolationKind.SilencingRouteAdded,
        _ => null,
    };

    /// <summary>
    /// MSBuild SDKs not on the allowlist (R46). Ruling R44: a <c>&lt;Project Sdk&gt;</c> or <c>&lt;Sdk Name&gt;</c> passes
    /// when the file's old side already had its name (without version, any case), so a version bump, a reorder or a
    /// removal passes; each new name is reported once, at its first line. Ruling R47: a name is known only from an
    /// old SDK surely in effect: parsed XML, no <c>Condition</c> on its element or any ancestor. Ruling R48: an
    /// <c>&lt;Import Sdk&gt;</c> gets no name allowance (see <see cref="ImportUnchanged"/>).
    /// </summary>
    private static void CheckSdkNames(FileContext context, List<PolicyViolation> violations)
    {
        var known = context.OldMarkers
            .Where(m => m.Kind == SilencingKind.SdkReference && !m.OnImport && m.Condition is { Length: 0 })
            .Select(m => m.Text)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var marker in context.NewMarkers)
        {
            if (marker.Kind != SilencingKind.SdkReference)
            {
                continue;
            }

            var allowed = marker.OnImport
                ? ImportUnchanged(context, marker)
                : known.Contains(marker.Text) || !reported.Add(marker.Text);
            if (allowed
                || context.BroughtByOtherParent(p => context.OtherMarkers(p).Any(m =>
                    m.Kind == SilencingKind.SdkReference
                    && m.OnImport == marker.OnImport
                    && (marker.OnImport
                        ? m.Condition is not null
                            && string.Equals(m.Condition, marker.Condition, StringComparison.Ordinal)
                            && string.Equals(m.Text, marker.Text, StringComparison.Ordinal)
                        : m.Condition is { Length: 0 } && string.Equals(m.Text, marker.Text, StringComparison.OrdinalIgnoreCase)))))
            {
                continue;
            }

            violations.Add(new PolicyViolation(
                PolicyViolationKind.SilencingRouteAdded, context.Path, marker.Line, $"{Describe(marker.Kind)} added: {marker.Text}"));
        }
    }

    /// <summary>
    /// An <c>&lt;Import Sdk&gt;</c> on unchanged lines whose old lines held the same import: same SDK name and the same
    /// <c>Condition</c> chain, read from parsed XML. An added, retargeted, re-versioned, moved or re-conditioned one
    /// is new (rulings R47, R48).
    /// </summary>
    private static bool ImportUnchanged(FileContext context, SilencingMarker marker)
    {
        if (Touches(marker, context.File.AddedLines))
        {
            return false;
        }

        var oldLines = MappedOldLines(context, marker);
        return context.OldMarkers.Any(m => m.Kind == SilencingKind.SdkReference
            && m.OnImport
            && m.Condition is not null
            && string.Equals(m.Condition, marker.Condition, StringComparison.Ordinal)
            && string.Equals(m.Text, marker.Text, StringComparison.Ordinal)
            && Enumerable.Range(m.Line, m.EndLine - m.Line + 1).Any(oldLines.Contains));
    }

    /// <summary>The old lines of a new marker's unchanged lines (0 for an added line).</summary>
    private static HashSet<int> MappedOldLines(FileContext context, SilencingMarker marker) =>
        Enumerable.Range(marker.Line, marker.EndLine - marker.Line + 1)
            .Select(line => context.NewToOld.TryGetValue(line, out var oldLine) ? oldLine : 0)
            .ToHashSet();

    /// <summary>Suppressions, <c>&lt;auto-generated</c> markers and compile exclusions on added lines.</summary>
    private static void CheckAddedMarkers(FileContext context, List<PolicyViolation> violations)
    {
        foreach (var marker in context.NewMarkers)
        {
            if (ViolationKindFor(marker.Kind) is not { } kind || !Touches(marker, context.File.AddedLines))
            {
                continue;
            }

            if (context.BroughtByOtherParent(p => context.OtherMarkers(p).Any(m => m.Kind == marker.Kind && m.Text == marker.Text)))
            {
                continue;
            }

            violations.Add(new PolicyViolation(kind, context.Path, marker.Line, $"{Describe(marker.Kind)} added: {marker.Text}"));
        }
    }

    /// <summary>
    /// Ruling R26(a): a marker on unchanged lines whose old lines held no such marker was activated by removing
    /// what hid it (a block comment, an <c>#if</c>, an XML comment). Kind and exact text compare (ruling R36): a
    /// whitespace edit inside the marker is a change, which the refined line sets also report as added.
    /// </summary>
    private static void CheckActivatedMarkers(FileContext context, List<PolicyViolation> violations)
    {
        var file = context.File;
        if (file.OldText is null || file.NewText is null)
        {
            return;
        }

        foreach (var marker in context.NewMarkers)
        {
            if (ViolationKindFor(marker.Kind) is not { } kind || Touches(marker, file.AddedLines))
            {
                continue;
            }

            var oldLines = MappedOldLines(context, marker);
            if (context.OldMarkers.Any(m => m.Kind == marker.Kind
                    && string.Equals(m.Text, marker.Text, StringComparison.Ordinal)
                    && Enumerable.Range(m.Line, m.EndLine - m.Line + 1).Any(oldLines.Contains)))
            {
                continue;
            }

            if (context.BroughtByOtherParent(p => context.OtherMarkers(p).Any(m => m.Kind == marker.Kind && m.Text == marker.Text)))
            {
                continue;
            }

            violations.Add(new PolicyViolation(
                kind, context.Path, marker.Line, $"{Describe(marker.Kind)} activated on unchanged lines: {marker.Text}"));
        }
    }

    /// <summary>
    /// Ruling R29: on every unchanged line, what the engine's own parser (<see cref="InlineSuppressionParser"/>, scanner
    /// parse options) suppresses may only shrink. This catches what the line checks cannot see: an enable-block hidden
    /// in a comment or string, a malformed one, a directive un-commented or un-<c>#if</c>'d, a deleted target. Added
    /// lines are exempt (findings there are never suppressed, A3). Not run with other parents (accepted residual R27).
    /// Ruling R40(b): run without symbols and with the Debug/net10.0 symbols; a run found by both is reported once.
    /// </summary>
    private static void CheckScopeWidening(FileContext context, List<PolicyViolation> violations)
    {
        if (!context.ScopeCheckApplies)
        {
            return;
        }

        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var debugSymbols in (bool[])[false, true])
        {
            foreach (var (line, detail) in WidenedRuns(context, debugSymbols))
            {
                if (reported.Add(detail))
                {
                    violations.Add(new PolicyViolation(
                        PolicyViolationKind.SuppressionAdded,
                        context.Path,
                        line,
                        debugSymbols ? detail + " under the Debug/net10.0 preprocessor symbols" : detail));
                }
            }
        }
    }

    /// <summary>Contiguous runs of unchanged new lines that one parse suppresses more than the old text.</summary>
    private static IEnumerable<(int Line, string Detail)> WidenedRuns(FileContext context, bool debugSymbols)
    {
        var oldCoverage = SuppressionCoverage(context.File.OldText!, debugSymbols);
        var newCoverage = SuppressionCoverage(context.File.NewText!, debugSymbols);
        var widened = new List<(int Line, bool All, IReadOnlyList<string> Rules)>();
        foreach (var (newLine, oldLine) in context.NewToOld.OrderBy(pair => pair.Key))
        {
            if (!newCoverage.TryGetValue(newLine, out var current)
                || (oldCoverage.TryGetValue(oldLine, out var old) && old.All))
            {
                continue;
            }

            var rules = current.Rules.Where(rule => old is null || !old.Rules.Contains(rule)).ToList();
            if (current.All || rules.Count > 0)
            {
                widened.Add((newLine, current.All, rules));
            }
        }

        for (var first = 0; first < widened.Count;)
        {
            var last = first;
            while (last + 1 < widened.Count && widened[last + 1].Line == widened[last].Line + 1)
            {
                last++;
            }

            var run = widened.GetRange(first, last - first + 1);
            var rules = run.Any(w => w.All)
                ? "all"
                : string.Join(',', run.SelectMany(w => w.Rules).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            yield return (
                widened[first].Line,
                $"suppression scope widened over unchanged lines {widened[first].Line}..{widened[last].Line} ({rules})");
            first = last + 1;
        }
    }

    /// <summary>What the engine suppresses on each git line of a C# text (a git line may hold several Roslyn lines).</summary>
    private static Dictionary<int, LineCoverage> SuppressionCoverage(string text, bool debugSymbols)
    {
        var tree = SilencingScanner.ParseCSharp(text, debugSymbols);
        var roslynLines = tree.GetText().Lines;
        var gitLines = new GitLines(text);
        var coverage = new Dictionary<int, LineCoverage>();
        foreach (var range in InlineSuppressionParser.Parse(tree))
        {
            for (var line = range.StartLine; line <= range.EndLine && line < roslynLines.Count; line++)
            {
                var start = roslynLines[line].Start;
                if (start >= text.Length)
                {
                    // The empty line Roslyn counts after a final line break is no git line.
                    continue;
                }

                var gitLine = gitLines.LineOf(start);
                if (!coverage.TryGetValue(gitLine, out var lineCoverage))
                {
                    coverage[gitLine] = lineCoverage = new LineCoverage();
                }

                lineCoverage.All |= range.RuleCodes.Count == 0;
                lineCoverage.Rules.UnionWith(range.RuleCodes);
            }
        }

        return coverage;
    }

    /// <summary>
    /// Amendment A4: removing an <c>enable-block</c> widens its block to the end of the file unless the
    /// <c>disable-block</c> it closes (paired as <c>InlineSuppressionParser</c> pairs them) goes in the same commit.
    /// </summary>
    private static void CheckRemovedEnableBlocks(FileContext context, List<PolicyViolation> violations)
    {
        var file = context.File;
        if (file.OldText is null || file.NewText is null)
        {
            return;
        }

        var markers = context.OldMarkers;
        var pairs = PairBlocks(markers);
        for (var i = 0; i < markers.Count; i++)
        {
            var enable = markers[i];
            if (enable.Kind != SilencingKind.OvsEnableBlock
                || !Touches(enable, file.RemovedLines)
                || !pairs.TryGetValue(i, out var disableIndex))
            {
                continue;
            }

            var disable = markers[disableIndex];
            if (Touches(disable, file.RemovedLines)
                || EnableBlockMoved(context, disable, enable)
                || context.BroughtByOtherParent(p => !context.OtherMarkers(p).Any(m => m.Kind == SilencingKind.OvsEnableBlock && m.Text == enable.Text)))
            {
                continue;
            }

            violations.Add(new PolicyViolation(
                PolicyViolationKind.EnableBlockRemoved,
                context.Path,
                enable.Line,
                $"ovs:enable-block removed (old line {enable.Line}) while the ovs:disable-block it closes (old line {disable.Line}) stays: {enable.Text}"));
        }
    }

    /// <summary>
    /// The enable-block moved: the same (unchanged) disable-block is now closed by an enable-block on an added line.
    /// The disable-block (old and new text), the removed enable-block and the new one all lie outside every
    /// <c>#if</c> region (inside one, other symbols could hide or drop them; ruling R40a). Only when the scope check
    /// runs, which then compares what is suppressed exactly (moving it down widens the block).
    /// </summary>
    private static bool EnableBlockMoved(FileContext context, SilencingMarker disable, SilencingMarker removedEnable)
    {
        if (!context.ScopeCheckApplies || !context.OldToNew.TryGetValue(disable.Line, out var newDisableLine))
        {
            return false;
        }

        var oldConditional = SilencingScanner.ConditionalLines(context.File.OldText!);
        var newConditional = SilencingScanner.ConditionalLines(context.File.NewText!);
        if (oldConditional.Contains(disable.Line) || oldConditional.Contains(removedEnable.Line) || newConditional.Contains(newDisableLine))
        {
            return false;
        }

        var markers = context.NewMarkers;
        return PairBlocks(markers).Any(pair =>
            markers[pair.Value].Line == newDisableLine
            && markers[pair.Value].BlockKey == disable.BlockKey
            && Touches(markers[pair.Key], context.File.AddedLines)
            && !newConditional.Contains(markers[pair.Key].Line));
    }

    /// <summary>
    /// A conditional directive added to a file with an <c>enable-block</c> can hide that enable-block from the
    /// analysis without touching its line, so the block runs to the end of the file.
    /// </summary>
    private static void CheckConditionalsAroundEnableBlocks(FileContext context, List<PolicyViolation> violations)
    {
        var file = context.File;
        if (!GateFileKinds.IsCSharp(context.Path)
            || file.NewText is null
            || !(context.NewMarkers.Any(m => m.Kind == SilencingKind.OvsEnableBlock)
                || (!file.TreatedAsAdded && context.OldMarkers.Any(m => m.Kind == SilencingKind.OvsEnableBlock))))
        {
            return;
        }

        var newLines = new GitLines(file.NewText);
        foreach (var line in file.AddedLines.Order())
        {
            if (line > newLines.Count || !ConditionalDirective().IsMatch(newLines[line]))
            {
                continue;
            }

            var text = GitLines.Collapse(newLines[line]);
            if (context.BroughtByOtherParent(p => file.OtherParentTexts[p] is { } other && new GitLines(other).ContainsCollapsedLine(text)))
            {
                continue;
            }

            violations.Add(new PolicyViolation(
                PolicyViolationKind.SilencingRouteAdded,
                context.Path,
                line,
                $"preprocessor directive added in a file with an ovs:enable-block: {text}"));
        }
    }

    /// <summary>A project dropped from a solution while its project file stays leaves the analysis.</summary>
    private static void CheckSolutionEntries(FileContext context, HashSet<string> newSidePaths, List<PolicyViolation> violations)
    {
        if (context.File.NewText is null)
        {
            // A deleted solution cannot be loaded; if it is the configured one the gate stops with exit 2.
            return;
        }

        var remaining = ProjectPaths(context.Path, context.NewMarkers).Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (project, marker) in ProjectPaths(context.OldPath, context.OldMarkers))
        {
            if (remaining.Contains(project) || !newSidePaths.Contains(project) || !reported.Add(project))
            {
                continue;
            }

            if (context.BroughtByOtherParent(p => !ProjectPaths(context.Path, context.OtherMarkers(p))
                    .Any(e => string.Equals(e.Path, project, StringComparison.OrdinalIgnoreCase))))
            {
                continue;
            }

            violations.Add(new PolicyViolation(
                PolicyViolationKind.SilencingRouteAdded,
                context.Path,
                marker.Line,
                $"project '{project}' removed from the solution (old line {marker.Line}) but its project file stays"));
        }
    }

    /// <summary>
    /// <c>.openvulscan.json</c>, <c>global.json</c> and every <c>NuGet.config</c>: any change. The tool manifest: only
    /// the <c>openvulscan.cli</c> entry (other tools may change). Other parents' texts are those of <c>Change.Path</c>,
    /// so only that path can be brought by them; a rename away from a protected path never is (ruling R34).
    /// </summary>
    private static void CheckProtectedFiles(PolicyFileInput file, List<PolicyViolation> violations)
    {
        var change = file.Change;
        string?[] candidates = [change.Path, GateFileKinds.SamePath(change.OldPath, change.Path) ? null : change.OldPath];
        foreach (var path in candidates)
        {
            if (path is null || !GateFileKinds.IsProtected(path))
            {
                continue;
            }

            var existed = ExistedOnOldSide(change, path);
            var isNewSide = GateFileKinds.SamePath(path, change.Path);
            var problem = GateFileKinds.SamePath(path, GateFileKinds.ToolManifestPath)
                ? ManifestProblem(file, path, existed)
                : isNewSide && BroughtByOtherParent(file, other => string.Equals(other, file.NewText, StringComparison.Ordinal))
                    ? null
                    : "protected file changed";
            if (problem is not null)
            {
                violations.Add(new PolicyViolation(
                    PolicyViolationKind.ProtectedFileChanged, path, null, $"{problem}; to restore: {RestoreCommand(path, existed)}"));
            }
        }
    }

    private static string? ManifestProblem(PolicyFileInput file, string path, bool existed)
    {
        var change = file.Change;
        var isNewSide = GateFileKinds.SamePath(path, change.Path);
        var oldPin = !existed ? PinAbsent
            : GateFileKinds.SamePath(path, change.OldPath ?? change.Path) && file.OldText is { } oldText ? ReadPin(oldText, out _)
            : PinUnknown;
        string? error = null;
        var newPin = isNewSide ? ReadPin(file.NewText, out error) : PinAbsent;
        if (error is null && newPin == oldPin && newPin != PinUnknown)
        {
            return null;
        }

        if (isNewSide
            && BroughtByOtherParent(
                file,
                other => string.Equals(other, file.NewText, StringComparison.Ordinal)
                    || (error is null && ReadPin(other, out var otherError) == newPin && otherError is null)))
        {
            return null;
        }

        return error is not null
            ? $"tool manifest is not valid JSON ({error})"
            : $"the {GateFileKinds.ToolManifestKey} tool pin changed";
    }

    /// <summary>
    /// Canonical form of every <c>tools/openvulscan.cli</c> entry (keys matched case-insensitively, kept as written;
    /// property order and whitespace do not matter), or <see cref="PinAbsent"/>.
    /// </summary>
    private static string ReadPin(string? text, out string? error)
    {
        error = null;
        if (text is null)
        {
            return PinAbsent;
        }

        try
        {
            using var document = JsonDocument.Parse(text, s_manifestOptions);
            var entries = new List<string>();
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
                            entries.Add(tools.Name + "/" + tool.Name + "=" + Canonical(tool.Value));
                        }
                    }
                }
            }

            return entries.Count == 0 ? PinAbsent : string.Join('\n', entries);
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return PinUnparsable;
        }
    }

    private static string Canonical(JsonElement element)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteCanonical(writer, element);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteCanonical(writer, item);
                }

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    /// <summary>
    /// The multiset of (rule, fingerprint) may only shrink: per pair, the new count may not exceed the largest count
    /// in the old baseline or any other parent's. Paths, lines and columns may change (fingerprints do not use them).
    /// </summary>
    private static void CheckBaseline(PolicyFileInput file, string baselinePath, List<PolicyViolation> violations)
    {
        var change = file.Change;
        if (!GateFileKinds.SamePath(change.Path, baselinePath) || file.NewText is null)
        {
            // Not the baseline, or the baseline left its path: that only drops entries.
            return;
        }

        var restore = RestoreCommand(change.Path, ExistedOnOldSide(change, change.Path));
        Dictionary<(string Rule, string Fingerprint), int> current;
        try
        {
            current = CountPairs(BaselineFile.Parse(file.NewText));
        }
        catch (FormatException ex)
        {
            violations.Add(new PolicyViolation(
                PolicyViolationKind.BaselineGrew, change.Path, null, $"baseline unreadable: {ex.Message}; to restore: {restore}"));
            return;
        }

        var oldText = GateFileKinds.SamePath(change.OldPath ?? change.Path, baselinePath) ? file.OldText : null;
        var allowed = CountPairsOrEmpty(oldText);
        foreach (var other in file.OtherParentTexts)
        {
            foreach (var (pair, count) in CountPairsOrEmpty(other))
            {
                allowed[pair] = Math.Max(allowed.GetValueOrDefault(pair), count);
            }
        }

        foreach (var (pair, count) in current.OrderBy(p => p.Key.Rule, StringComparer.Ordinal)
                     .ThenBy(p => p.Key.Fingerprint, StringComparer.Ordinal))
        {
            if (count > allowed.GetValueOrDefault(pair))
            {
                violations.Add(new PolicyViolation(
                    PolicyViolationKind.BaselineGrew, change.Path, null, $"{pair.Rule} {pair.Fingerprint}; to restore: {restore}"));
            }
        }
    }

    private static Dictionary<(string Rule, string Fingerprint), int> CountPairs(BaselineDocument document)
    {
        var counts = new Dictionary<(string Rule, string Fingerprint), int>();
        foreach (var entry in document.Entries)
        {
            var pair = (entry.RuleCode, entry.Fingerprint);
            counts[pair] = counts.GetValueOrDefault(pair) + 1;
        }

        return counts;
    }

    /// <summary>An absent or unreadable old/other-parent baseline allows nothing (ruling R17).</summary>
    private static Dictionary<(string Rule, string Fingerprint), int> CountPairsOrEmpty(string? text)
    {
        if (text is null)
        {
            return [];
        }

        try
        {
            return CountPairs(BaselineFile.Parse(text));
        }
        catch (FormatException)
        {
            return [];
        }
    }

    /// <summary>Pairs enable-blocks with the disable-block they close: index of enable to index of disable.</summary>
    private static Dictionary<int, int> PairBlocks(IReadOnlyList<SilencingMarker> markers)
    {
        var open = new Dictionary<string, int>(StringComparer.Ordinal);
        var pairs = new Dictionary<int, int>();
        for (var i = 0; i < markers.Count; i++)
        {
            var marker = markers[i];
            if (marker.Kind == SilencingKind.OvsDisableBlock)
            {
                open.TryAdd(marker.BlockKey, i);
            }
            else if (marker.Kind == SilencingKind.OvsEnableBlock && open.Remove(marker.BlockKey, out var disable))
            {
                pairs[i] = disable;
            }
        }

        return pairs;
    }

    private static IEnumerable<(string Path, SilencingMarker Marker)> ProjectPaths(
        string solutionPath, IReadOnlyList<SilencingMarker> markers)
    {
        foreach (var marker in markers)
        {
            if (marker.Kind == SilencingKind.SolutionProjectEntry && ResolveProjectPath(solutionPath, marker.Text) is { } path)
            {
                yield return (path, marker);
            }
        }
    }

    /// <summary>A solution entry as a repo-relative path; null when rooted or outside the repository.</summary>
    private static string? ResolveProjectPath(string solutionPath, string entryPath)
    {
        var entry = entryPath.Replace('\\', '/');
        if (entry.StartsWith('/') || (entry.Length >= 2 && entry[1] == ':'))
        {
            return null;
        }

        var solution = solutionPath.Replace('\\', '/');
        var slash = solution.LastIndexOf('/');
        var segments = new List<string>();
        foreach (var segment in ((slash >= 0 ? solution[..slash] + "/" : string.Empty) + entry).Split('/'))
        {
            if (segment.Length == 0 || segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    private static bool Touches(SilencingMarker marker, IReadOnlySet<int> lines)
    {
        for (var line = marker.Line; line <= marker.EndLine; line++)
        {
            if (lines.Contains(line))
            {
                return true;
            }
        }

        return false;
    }

    private static bool BroughtByOtherParent(PolicyFileInput file, Func<string?, bool> holds) =>
        file.OtherParentTexts.Count > 0 && file.OtherParentTexts.Any(holds);

    /// <summary>Whether <paramref name="path"/> existed before the change (so the human restores rather than unstages it).</summary>
    private static bool ExistedOnOldSide(GitChange change, string path) =>
        GateFileKinds.SamePath(path, change.OldPath)
        || (GateFileKinds.SamePath(path, change.Path) && change.Status is not ('A' or 'R' or 'C'));

    private static string RestoreCommand(string path, bool existed)
    {
        var quoted = path.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '/') ? path : "\"" + path + "\"";
        return existed
            ? $"git restore --source=HEAD --staged --worktree -- {quoted}"
            : $"git rm --cached -- {quoted}";
    }

    private static string Describe(SilencingKind kind) => kind switch
    {
        SilencingKind.OvsDirective => "ovs: directive",
        SilencingKind.OvsDisableBlock => "ovs:disable-block",
        SilencingKind.OvsEnableBlock => "ovs:enable-block",
        SilencingKind.SuppressMessage => "[SuppressMessage] for OpenVulScan",
        SilencingKind.AutoGeneratedMarker => "<auto-generated> marker",
        SilencingKind.CompileExclusion => "compile exclusion",
        SilencingKind.CompileItem => "Compile item that is not a .cs file in the repository",
        SilencingKind.ProjectImport => "Import of a file the gate does not scan or that may lie outside the repository",
        SilencingKind.SdkReference => "MSBuild SDK not on the Microsoft.NET.Sdk allowlist",
        _ => "solution project entry",
    };

    [GeneratedRegex(@"^\s*#\s*(?:if|elif|else|endif|define|undef)\b", RegexOptions.CultureInvariant)]
    private static partial Regex ConditionalDirective();

    /// <summary>The rules the engine suppresses on one line: all of them, or the listed codes.</summary>
    private sealed class LineCoverage
    {
        public bool All { get; set; }

        public HashSet<string> Rules { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>Markers of one file's old, new and other-parent texts, scanned once; the unchanged-line mapping.</summary>
    private sealed class FileContext(PolicyFileInput file)
    {
        private readonly IReadOnlyList<SilencingMarker>?[] _otherMarkers = new IReadOnlyList<SilencingMarker>?[file.OtherParentTexts.Count];
        private Dictionary<int, int>? _newToOld;
        private Dictionary<int, int>? _oldToNew;

        public PolicyFileInput File { get; } = file;

        public string Path => File.Change.Path;

        public string OldPath => File.Change.OldPath ?? File.Change.Path;

        public IReadOnlyList<SilencingMarker> OldMarkers { get; } =
            Scan(file.Change.OldPath ?? file.Change.Path, file.OldText);

        public IReadOnlyList<SilencingMarker> NewMarkers { get; } = Scan(file.Change.Path, file.NewText);

        /// <summary>Whether <see cref="CheckScopeWidening"/> runs: a C# file with both sides and no other parent.</summary>
        public bool ScopeCheckApplies =>
            GateFileKinds.IsCSharp(Path) && !File.TreatedAsAdded
            && File.OldText is not null && File.NewText is not null && File.OtherParentTexts.Count == 0;

        /// <summary>Unchanged new line to its old line: the i-th unchanged new line is the i-th unchanged old line.</summary>
        public Dictionary<int, int> NewToOld
        {
            get
            {
                MapUnchangedLines();
                return _newToOld!;
            }
        }

        public Dictionary<int, int> OldToNew
        {
            get
            {
                MapUnchangedLines();
                return _oldToNew!;
            }
        }

        public IReadOnlyList<SilencingMarker> OtherMarkers(int parent) =>
            _otherMarkers[parent] ??= Scan(Path, File.OtherParentTexts[parent]);

        public bool BroughtByOtherParent(Func<int, bool> holdsForParent) =>
            File.OtherParentTexts.Count > 0 && Enumerable.Range(0, File.OtherParentTexts.Count).Any(holdsForParent);

        private void MapUnchangedLines()
        {
            if (_newToOld is not null)
            {
                return;
            }

            _newToOld = [];
            _oldToNew = [];
            if (File.OldText is null || File.NewText is null)
            {
                return;
            }

            var pairs = LineChangeRefiner.UnchangedPairs(
                new GitLines(File.OldText).Count, new GitLines(File.NewText).Count, File.AddedLines, File.RemovedLines);
            foreach (var (oldLine, newLine) in pairs)
            {
                _newToOld[newLine] = oldLine;
                _oldToNew[oldLine] = newLine;
            }
        }

        private static IReadOnlyList<SilencingMarker> Scan(string path, string? text) =>
            text is null ? [] : SilencingScanner.Scan(path, text);
    }
}
