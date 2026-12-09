using System.Text.RegularExpressions;

namespace OpenVulScan;

/// <summary>
/// Pipelines whose items reach a writer other than by binding (rulings R86, R87): a ForEach-Object block that passes
/// <c>$_</c> on as a path (N5, I-1, M1) or calls a member of it (T18), and xargs building a command string from its input.
/// </summary>
internal static partial class ShellCommandGuard
{
    private static readonly HashSet<string> s_forEachNames = new(StringComparer.OrdinalIgnoreCase) { "foreach-object", "%", "foreach" };

    // FileSystemInfo methods that write the item or a path derived from it (T18 over producers whose items the guard
    // cannot place: text such as "Get-Content a.txt | % { $_.Trim() }" calls none of them). FileInfo.Replace is left out:
    // it shares its name with String.Replace (residual).
    private static readonly HashSet<string> s_itemWriteMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "Delete", "MoveTo", "CopyTo", "Create", "CreateText", "AppendText", "Open", "OpenWrite", "Encrypt", "Decrypt",
        "CreateSubdirectory", "CreateAsSymbolicLink", "SetAccessControl",
    };

    // T22: every stage that takes a script block can run a writer on $_ (Where-Object, Sort-Object, ...).
    private static readonly HashSet<string> s_scriptBlockStages = new(StringComparer.OrdinalIgnoreCase)
    {
        "foreach-object", "%", "foreach", "where-object", "?", "where", "sort-object", "sort", "group-object", "group",
        "select-object", "select", "switch",
    };

    // B6: the cost of a line grows with its script-block stages times its $_ writers.
    private const int MaxScriptBlockProducers = 64;

    /// <summary>
    /// What one command line tells the guard about its pipeline items (R87). The scanner ends commands at ";", newlines,
    /// "&amp;&amp;", "&amp;" and "(" inside a script block, so a writer of a ForEach-Object block may stand alone: the producers
    /// of every ForEach-Object stage on the line are kept for it (I-1). Also the methods called on <c>$_</c> anywhere on the
    /// line (T18), and each producer's items, read once (M6).
    /// </summary>
    private sealed partial class PipelineScope
    {
        private readonly Dictionary<IReadOnlyList<string>, ProducerItems?> _items = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<(IReadOnlyList<string> Producer, string Writer)> _checkedWriters = [];

        public PipelineScope(ShellCommandLine line, string commandLine)
        {
            var seen = new HashSet<IReadOnlyList<string>>(ReferenceEqualityComparer.Instance);
            foreach (var (command, producer) in line.Producers)
            {
                GuardDeadline.Check();
                var words = WithoutRedirections(command);
                var program = ShellTokenizer.FindProgram(words);
                if (program < words.Count && s_scriptBlockStages.Contains(StageName(words[program])) && seen.Add(producer))
                {
                    ScriptBlockProducers.Add(producer);
                    if (ScriptBlockProducers.Count > MaxScriptBlockProducers)
                    {
                        throw new ShellUncheckableException("the guard cannot check a line with so many script-block pipeline stages");
                    }
                }
            }

            ItemMethods = ItemMethodCall().Matches(commandLine).Select(match => match.Groups["method"].Value)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>The stage feeding each piped script-block stage (ForEach-Object, Where-Object, ...) of the line, once each.</summary>
        public List<IReadOnlyList<string>> ScriptBlockProducers { get; } = [];

        /// <summary>"$_.Delete()", "$PSItem.Name.ToUpper()", "($_).MoveTo(...)": the methods called on the pipeline item.</summary>
        public HashSet<string> ItemMethods { get; }

        /// <summary>The items <paramref name="producer"/> lists, or null when it is not Get-ChildItem / Get-Item.</summary>
        public ProducerItems? ItemsOf(IReadOnlyList<string> producer)
        {
            if (!_items.TryGetValue(producer, out var items))
            {
                items = ReadProducer(producer);
                _items[producer] = items;
            }

            return items;
        }

        /// <summary>False when <paramref name="writer"/> was checked against <paramref name="producer"/> before (a deny ends the evaluation).</summary>
        public bool FirstCheck(IReadOnlyList<string> producer, string writer) => _checkedWriters.Add((producer, writer));

        /// <summary>As <see cref="ItemsOf"/>; any producer but Get-ChildItem / Get-Item is uncheckable.</summary>
        public ProducerItems Items(IReadOnlyList<string> producer) =>
            ItemsOf(producer) ?? throw new ShellUncheckableException("the guard cannot check the paths a pipeline feeds into a write command");

        // Each match starts at a "$" and its member chain holds none, so matching stays linear; a timeout fails closed (the
        // guard denies what throws).
        [GeneratedRegex(@"\$(?:_|PSItem|\{_\}|\{PSItem\})\)?(?:\.\w+)*\.(?<method>\w+)\s*\(", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 500)]
        private static partial Regex ItemMethodCall();
    }

    // "%{ri": the command name in front of an attached block.
    private static string StageName(string programWord)
    {
        var brace = programWord.IndexOf('{', StringComparison.Ordinal);
        return ShellTokenizer.ProgramName(brace < 0 ? programWord : programWord[..brace]);
    }

    /// <summary>
    /// A piped ForEach-Object stage. T18: a method called on <c>$_</c> on the line, or a member the stage names ("% Delete",
    /// "-MemberName Delete"), acts on the items themselves: the items of a Get-ChildItem / Get-Item producer are checked as
    /// written; any other producer is uncheckable when the member is one that writes and left alone otherwise.
    /// N5: a writer of the stage's own words with <c>$_</c> / <c>$PSItem</c> in a path is checked against the producer
    /// (<see cref="CheckItemWriter"/>); <c>$_</c> as data ("-Value $_") is not a path.
    /// </summary>
    private static GuardDecision? EvaluateForEachBlock(
        string programWord, List<string> args, IReadOnlyList<string> producer, PipelineScope pipeline, string cwd, GuardContext context)
    {
        if (!s_forEachNames.Contains(StageName(programWord)))
        {
            return null;
        }

        var attached = programWord.Contains('{', StringComparison.Ordinal);
        var member = attached ? null : MemberName(args);
        var callsMember = pipeline.ItemMethods.Count > 0 || member is not null;
        var writes = pipeline.ItemMethods.Overlaps(s_itemWriteMethods) || (member is not null && s_itemWriteMethods.Contains(member));

        // B1: a Get-ChildItem / Get-Item item is a FileSystemInfo, whose members mostly read ("% Name", "$_.Name.ToUpper()");
        // only its write methods (and Replace, FileInfo.Replace) count.
        var replaces = pipeline.ItemMethods.Contains("Replace") || string.Equals(member, "Replace", StringComparison.OrdinalIgnoreCase);
        if (callsMember && (writes || (replaces && pipeline.ItemsOf(producer) is not null)) && pipeline.Items(producer).GuardedWhenWritten(cwd, context))
        {
            return s_protectedWrite;
        }

        // "%{ri $_}": the block's words with its braces taken off.
        var tokens = (attached ? args.Prepend(programWord[(programWord.IndexOf('{', StringComparison.Ordinal) + 1)..]) : args)
            .Select(word => word.Trim('{', '}', ';'))
            .Where(word => word.Length > 0)
            .ToList();
        for (var i = 0; i < tokens.Count; i++)
        {
            GuardDeadline.Check();
            var writer = ShellTokenizer.ProgramName(tokens[i]);
            if (!IsPipelineWriter(writer))
            {
                continue;
            }

            var end = tokens.FindIndex(i + 1, token => IsPipelineWriter(ShellTokenizer.ProgramName(token)));
            var writerArgs = tokens.GetRange(i + 1, (end < 0 ? tokens.Count : end) - i - 1);
            if (CheckItemWriter(writer, writerArgs, [producer], pipeline, cwd, context) is { } decision)
            {
                return decision;
            }
        }

        return null;
    }

    // "% Delete", "ForEach-Object -MemberName Delete" (any prefix, also "-m:Delete"): the member called on each item.
    private static string? MemberName(List<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Length > 1 && ShellWriteTargets.IsDash(arg[0])
                && "membername".StartsWith(arg[1..].Split(':')[0], StringComparison.OrdinalIgnoreCase))
            {
                return ShellWriteTargets.PowerShellColonValue(arg) is { Length: > 0 } value ? value : i + 1 < args.Count ? args[i + 1] : null;
            }
        }

        return args.Count > 0 && !args[0].StartsWith('{') && (args[0].Length < 2 || !ShellWriteTargets.IsDash(args[0][0])) ? args[0] : null;
    }

    /// <summary>
    /// I-1 / M1: a writer with <c>$_</c> / <c>$PSItem</c> in a path word (a source, -Destination, -NewName, a positional)
    /// acts on the items of <paramref name="producers"/>. A copy or move is read with each item in place of those words;
    /// unless the item is only a copy's source, the items are also written. Null when no path word holds the item (or
    /// nothing protected is written); no producer to check against is uncheckable.
    /// </summary>
    private static GuardDecision? CheckItemWriter(
        string name,
        List<string> args,
        List<IReadOnlyList<string>> producers,
        PipelineScope pipeline,
        string cwd,
        GuardContext context)
    {
        if (!args.Exists(IsPipelineItem))
        {
            return null;
        }

        var reading = s_pipelineRemovers.Contains(name) ? "remove-item" : name;
        var itemWords = ShellWriteTargets.PowerShellWritten(reading, args).Where(IsPipelineItem).ToList();
        if (itemWords.Count == 0)
        {
            return null;
        }

        if (producers.Count == 0)
        {
            throw new ShellUncheckableException("the guard cannot tell which items $_ stands for in a write command");
        }

        var copyMove = s_pipelineCopyMove.Contains(name);
        var sources = ShellWriteTargets.PowerShellSources(reading, args);
        var itemsWritten = !copyMove || ShellWriteTargets.IsMove(name) || !itemWords.TrueForAll(sources.Contains);
        var writer = string.Join('\0', [cwd, name, .. args]);
        foreach (var producer in producers.Where(producer => pipeline.FirstCheck(producer, writer)))
        {
            var items = pipeline.Items(producer);
            if ((itemsWritten && items.GuardedWhenWritten(cwd, context))
                || (copyMove && items.Items.Exists(item =>
                    ShellWriteTargets.CopyMoveWrites(name, args.ConvertAll(arg => IsPipelineItem(arg) ? item : arg), cwd, context))))
            {
                return s_protectedWrite;
            }
        }

        return null;
    }

    // $_, $_.FullName, $PSItem, "$($_.FullName)": the current pipeline item.
    private static bool IsPipelineItem(string word) =>
        word.Contains("$_", StringComparison.Ordinal) || word.Contains("${_}", StringComparison.Ordinal)
        || word.Contains("$PSItem", StringComparison.OrdinalIgnoreCase) || word.Contains("${PSItem}", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Item 7, M2: when the command xargs builds runs a command string (sh -c, pwsh -Command, eval, cmd /c), its input
    /// can become a command line the guard never sees, whatever the xargs flags ("-0I{}", "-rI{}", none).
    /// </summary>
    private static void CheckXargsReplacement(List<string> words)
    {
        var xargs = words.FindIndex(word => ShellTokenizer.ProgramName(word).Equals("xargs", StringComparison.OrdinalIgnoreCase));

        // From xargs on: the wrapper walk reaches eval, which the program index has already stepped past.
        if (xargs >= 0 && ShellTokenizer.RunsCommandLines(words.GetRange(xargs, words.Count - xargs)))
        {
            throw new ShellUncheckableException("xargs builds a command string from its input, which the guard cannot check");
        }
    }
}
