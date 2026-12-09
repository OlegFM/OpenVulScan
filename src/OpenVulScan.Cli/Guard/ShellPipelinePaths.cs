namespace OpenVulScan;

/// <summary>
/// Paths a PowerShell writer gets other than as its own words (ruling R85): from a pipeline ("Get-ChildItem global.json |
/// Remove-Item", P1) or from a parenthesised or computed argument the scanner does not see as one ("Remove-Item
/// ('global.json')", P2). A writer with path words of its own is left to the ordinary rules (a pipeline cannot bind a
/// path that is already given).
/// </summary>
internal static partial class ShellCommandGuard
{
    // PowerShell writers and their aliases (rm, cp, mv included: aliases on Windows) whose path a pipeline can bind.
    private static readonly HashSet<string> s_pipelineCopyMove = new(StringComparer.OrdinalIgnoreCase)
    {
        "copy-item", "cpi", "copy", "cp", "move-item", "mi", "move", "mv",
    };

    private static readonly HashSet<string> s_pipelineRemovers = new(StringComparer.OrdinalIgnoreCase) { "rm", "rmdir" };

    // The producers whose items the guard can place: Get-ChildItem and Get-Item with their aliases.
    private static readonly HashSet<string> s_itemProducers = new(StringComparer.OrdinalIgnoreCase)
    {
        "get-childitem", "gci", "ls", "dir", "get-item", "gi",
    };

    private enum ItemParameter
    {
        Path,
        Pattern,
        Recurse,
        Depth,
        Value,
        Switch,
        Names,
    }

    // Get-ChildItem / Get-Item parameters and the common ones; a prefix that names one of them (and no other) is that one.
    private static readonly (string Name, ItemParameter Kind)[] s_itemParameters =
    [
        ("Path", ItemParameter.Path), ("LiteralPath", ItemParameter.Path), ("PSPath", ItemParameter.Path), ("LP", ItemParameter.Path),
        ("Filter", ItemParameter.Pattern), ("Include", ItemParameter.Pattern), ("Recurse", ItemParameter.Recurse),
        ("Depth", ItemParameter.Depth), ("Exclude", ItemParameter.Value), ("Attributes", ItemParameter.Value),
        ("Force", ItemParameter.Switch), ("File", ItemParameter.Switch), ("Directory", ItemParameter.Switch),
        ("Hidden", ItemParameter.Switch), ("System", ItemParameter.Switch), ("FollowSymlink", ItemParameter.Switch),
        ("Name", ItemParameter.Names),
        ("ErrorAction", ItemParameter.Value), ("EA", ItemParameter.Value), ("WarningAction", ItemParameter.Value),
        ("WA", ItemParameter.Value), ("InformationAction", ItemParameter.Value), ("ErrorVariable", ItemParameter.Value),
        ("OutVariable", ItemParameter.Value), ("Verbose", ItemParameter.Switch), ("Debug", ItemParameter.Switch),
    ];

    // Where a Get-ChildItem / Get-Item producer looks: its directories or items, the name patterns, and whether it recurses.
    private sealed record ItemQuery(List<string> Bases, List<string> Patterns, bool Recurse);

    /// <summary>
    /// P1 / P2 for a PowerShell writer without path words of its own. Not piped: its path comes from something the guard
    /// cannot read (P2, uncheckable). Piped from Get-ChildItem / Get-Item: the items those list are written (P1). Piped
    /// from anything else: uncheckable. A program run through xargs gets its arguments from xargs, not the pipe.
    /// </summary>
    private static GuardDecision? EvaluatePipelinePaths(
        string name, List<string> args, List<string> words, int program, IReadOnlyList<string>? producer, string cwd, GuardContext context)
    {
        var copyMove = s_pipelineCopyMove.Contains(name);
        if ((!copyMove && !s_powerShellWriters.Contains(name) && !s_pipelineRemovers.Contains(name))
            || ShellTokenizer.RunsThroughXargs(words, program)
            || HasOwnPath(name, args, copyMove))
        {
            return null;
        }

        if (producer is null)
        {
            throw new ShellUncheckableException("the guard cannot check a write command whose path is not a plain word");
        }

        var producerWords = WithoutRedirections(producer);
        var producerProgram = ShellTokenizer.FindProgram(producerWords);
        if (producerProgram >= producerWords.Count || !s_itemProducers.Contains(ShellTokenizer.ProgramName(producerWords[producerProgram])))
        {
            throw new ShellUncheckableException("the guard cannot check the paths a pipeline feeds into a write command");
        }

        var query = ReadItemQuery(producerWords.Skip(producerProgram + 1).ToList());
        var items = query.Bases
            .SelectMany(item => query.Patterns.Select(pattern => item.TrimEnd('/', '\\') + "/" + pattern).Prepend(item))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (copyMove && ShellWriteTargets.CopyMoveWrites(name, [.. args, .. items], cwd, context))
        {
            return s_protectedWrite;
        }

        // Every writer but a copy writes (removes, changes, moves away) the items themselves.
        var writesItems = !copyMove || ShellWriteTargets.IsMove(name);
        var written = writesItems
            && (items.Any(item => GuardedPaths.IsGuardedToken(item, cwd, context))
                || (query.Recurse && query.Bases.Any(item => GuardedPaths.AnyGuardedBelow(item, query.Patterns, cwd, context))));
        return written ? s_protectedWrite : null;
    }

    private static bool HasOwnPath(string name, List<string> args, bool copyMove) =>
        copyMove ? ShellWriteTargets.HasPowerShellSource(args)
        : s_pipelineRemovers.Contains(name) ? ShellWriteTargets.OperandsWritten(args).Count > 0
        : ShellWriteTargets.PowerShellWritten(name, args).Count > 0;

    private static List<string> WithoutRedirections(IReadOnlyList<string> tokens)
    {
        var words = new List<string>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] is ">" or ">>")
            {
                i++;
            }
            else
            {
                words.Add(tokens[i]);
            }
        }

        return words;
    }

    // Both array readings count. No path means the current directory; so does an unknown parameter, which may also take
    // the next word as its value and may recurse (fail closed). -Name lists names relative to the directory that the
    // writer resolves against the current one: every name below it may be meant.
    private static ItemQuery ReadItemQuery(List<string> args)
    {
        var query = new ItemQuery([], [], Recurse: false);
        var recurse = false;
        var currentDirectory = false;
        foreach (var reading in ShellWriteTargets.PowerShellReadings(args))
        {
            for (var i = 0; i < reading.Count; i++)
            {
                var arg = reading[i];
                if (arg.Length < 2 || !ShellWriteTargets.IsDash(arg[0]) || !char.IsLetter(arg[1]))
                {
                    query.Bases.Add(arg);
                    continue;
                }

                var colon = arg.IndexOf(':', StringComparison.Ordinal);
                var kind = ResolveItemParameter(colon < 0 ? arg[1..] : arg[1..colon]);
                var takesValue = kind is ItemParameter.Path or ItemParameter.Pattern or ItemParameter.Depth or ItemParameter.Value;
                var value = colon >= 0 ? arg[(colon + 1)..] : takesValue && i + 1 < reading.Count ? reading[++i] : null;
                switch (kind)
                {
                    case ItemParameter.Path when value is not null:
                        query.Bases.Add(value);
                        break;
                    case ItemParameter.Pattern when value is not null:
                        query.Patterns.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                        break;
                    case ItemParameter.Recurse or ItemParameter.Depth:
                        recurse = true;
                        break;
                    case ItemParameter.Names or null:
                        (recurse, currentDirectory) = (true, true);
                        break;
                    default:
                        break;
                }
            }
        }

        if (query.Bases.Count == 0 || currentDirectory)
        {
            query.Bases.Add(".");
        }

        if (query.Patterns.Count == 0)
        {
            query.Patterns.Add("*");
        }

        return query with
        {
            Bases = query.Bases.Distinct(StringComparer.Ordinal).ToList(),
            Patterns = query.Patterns.Distinct(StringComparer.Ordinal).ToList(),
            Recurse = recurse,
        };
    }

    // The kind an exact name or a unique prefix names ("-r" is -Recurse); null when it is unknown or names several ("-e").
    private static ItemParameter? ResolveItemParameter(string name)
    {
        var exact = Array.Find(s_itemParameters, p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact.Name is not null)
        {
            return exact.Kind;
        }

        var prefixed = s_itemParameters.Where(p => p.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return prefixed.Count == 1 ? prefixed[0].Kind : null;
    }
}
