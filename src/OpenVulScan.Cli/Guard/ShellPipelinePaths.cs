namespace OpenVulScan;

/// <summary>
/// Paths a PowerShell writer gets other than as its own words (rulings R85, R86): from a pipeline ("Get-ChildItem
/// global.json | Remove-Item", P1) or from a parenthesised or computed argument the scanner does not see as one
/// ("Remove-Item ('global.json')", P2). A writer that names a source of its own is left to the ordinary rules (a pipeline
/// cannot bind a path that is already given); a piped Rename-Item / Move-Item checks its producer anyway.
/// </summary>
internal static partial class ShellCommandGuard
{
    // PowerShell writers and their aliases (rm, cp, mv included: aliases on Windows) whose path a pipeline can bind.
    private static readonly HashSet<string> s_pipelineCopyMove = new(StringComparer.OrdinalIgnoreCase)
    {
        "copy-item", "cpi", "copy", "cp", "move-item", "mi", "move", "mv",
    };

    // Remove-Item to PowerShell.
    private static readonly HashSet<string> s_pipelineRemovers = new(StringComparer.OrdinalIgnoreCase) { "rm", "rmdir" };

    // Piped, these act on the pipeline's items whatever else they are given (N2).
    private static readonly HashSet<string> s_renamesAndMoves = new(StringComparer.OrdinalIgnoreCase)
    {
        "rename-item", "rni", "ren", "move-item", "mi", "move", "mv",
    };

    // The producers whose items the guard can place: Get-ChildItem and Get-Item with their aliases.
    private static readonly HashSet<string> s_itemProducers = new(StringComparer.OrdinalIgnoreCase)
    {
        "get-childitem", "gci", "ls", "dir", "get-item", "gi",
    };

    // Directories x name patterns a producer may list before the guard gives up (N4).
    private const int MaxListings = 64;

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

    // One directory (or item) a producer lists and the name pattern it lists it with; Recurse: at every depth below it.
    private readonly record struct Listing(string Base, string Pattern);

    /// <summary>
    /// P1 / P2. A writer without a source of its own that is not piped gets its path from something the guard cannot
    /// read (P2, uncheckable); piped, it writes what its producer lists (P1, <see cref="CheckProducer"/>). A program run
    /// through xargs gets its arguments from xargs, not the pipe. A ForEach-Object stage is read by
    /// <see cref="EvaluateForEachBlock"/> (N5).
    /// </summary>
    private static GuardDecision? EvaluatePipelinePaths(
        string name, List<string> args, List<string> words, int program, IReadOnlyList<string>? producer, string cwd, GuardContext context)
    {
        if (ShellTokenizer.RunsThroughXargs(words, program))
        {
            CheckXargsReplacement(words, program);
            return null;
        }

        if (producer is not null && EvaluateForEachBlock(words[program], args, producer, cwd, context) is { } blockDecision)
        {
            return blockDecision;
        }

        if (!IsPipelineWriter(name)
            || ((producer is null || !s_renamesAndMoves.Contains(name)) && HasOwnSource(name, args)))
        {
            return null;
        }

        return producer is null
            ? throw new ShellUncheckableException("the guard cannot check a write command whose path is not a plain word")
            : CheckProducer(name, args, producer, cwd, context);
    }

    private static bool IsPipelineWriter(string name) =>
        s_pipelineCopyMove.Contains(name) || s_powerShellWriters.Contains(name) || s_pipelineRemovers.Contains(name);

    // N1 / N2: only a source path counts (rm and rmdir read as Remove-Item).
    private static bool HasOwnSource(string name, List<string> args) =>
        ShellWriteTargets.PowerShellSources(s_pipelineRemovers.Contains(name) ? "remove-item" : name, args).Count > 0;

    /// <summary>
    /// The writer <paramref name="name"/> acting on what <paramref name="producer"/> lists: Get-ChildItem / Get-Item give
    /// items the guard can place, anything else is uncheckable. A copy gets them as sources; every other writer writes
    /// (removes, changes, renames, moves away) the items themselves.
    /// </summary>
    private static GuardDecision? CheckProducer(
        string name, List<string> args, IReadOnlyList<string> producer, string cwd, GuardContext context)
    {
        var producerWords = WithoutRedirections(producer);
        var producerProgram = ShellTokenizer.FindProgram(producerWords);
        if (producerProgram >= producerWords.Count || !s_itemProducers.Contains(ShellTokenizer.ProgramName(producerWords[producerProgram])))
        {
            throw new ShellUncheckableException("the guard cannot check the paths a pipeline feeds into a write command");
        }

        var (listings, recurse) = ReadItemQuery(producerWords.Skip(producerProgram + 1).ToList());
        var items = listings
            .SelectMany(listing => new[] { listing.Base, listing.Base.TrimEnd('/', '\\') + "/" + listing.Pattern })
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var copyMove = s_pipelineCopyMove.Contains(name);
        if (copyMove && ShellWriteTargets.CopyMoveWrites(name, [.. args, .. items], cwd, context))
        {
            return s_protectedWrite;
        }

        var written = (!copyMove || ShellWriteTargets.IsMove(name))
            && (items.Any(item => GuardedPaths.IsGuardedToken(item, cwd, context))
                || (recurse && listings.Any(listing => GuardedPaths.AnyGuardedBelow(listing.Base, listing.Pattern, cwd, context))));
        return written ? s_protectedWrite : null;
    }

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

    // Both array readings count, and path arrays are split (N3). No path means the current directory; so does an
    // unknown parameter, which may also take the next word as its value and may recurse (fail closed). -Name lists names
    // relative to the directory, which the writer resolves against the current one: every name below it may be meant.
    // Each directory is listed with each -Filter / -Include pattern, or "*"; with -Recurse and no pattern a wildcard
    // leaf is the pattern below its parent (N6: "gci -Recurse *.tmp" lists *.tmp at every depth).
    private static (List<Listing> Listings, bool Recurse) ReadItemQuery(List<string> args)
    {
        var bases = new List<string>();
        var patterns = new List<string>();
        var recurse = false;
        var currentDirectory = false;
        foreach (var reading in ShellWriteTargets.PowerShellReadings(args))
        {
            for (var i = 0; i < reading.Count; i++)
            {
                GuardDeadline.Check();
                var arg = reading[i];
                if (arg.Length < 2 || !ShellWriteTargets.IsDash(arg[0]) || !char.IsLetter(arg[1]))
                {
                    bases.AddRange(ShellWriteTargets.SplitArray(arg));
                    continue;
                }

                var colon = arg.IndexOf(':', StringComparison.Ordinal);
                var kind = ResolveItemParameter(colon < 0 ? arg[1..] : arg[1..colon]);
                var takesValue = kind is ItemParameter.Path or ItemParameter.Pattern or ItemParameter.Depth or ItemParameter.Value;
                var value = colon >= 0 ? arg[(colon + 1)..] : takesValue && i + 1 < reading.Count ? reading[++i] : null;
                switch (kind)
                {
                    case ItemParameter.Path when value is not null:
                        bases.AddRange(ShellWriteTargets.SplitArray(value));
                        break;
                    case ItemParameter.Pattern when value is not null:
                        patterns.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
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

        if (bases.Count == 0 || currentDirectory)
        {
            bases.Add(".");
        }

        var distinctBases = bases.Distinct(StringComparer.Ordinal).ToList();
        var distinctPatterns = patterns.Distinct(StringComparer.Ordinal).ToList();
        if ((long)distinctBases.Count * Math.Max(1, distinctPatterns.Count) > MaxListings)
        {
            throw new ShellUncheckableException("the pipeline lists too many paths for the guard to check");
        }

        var listings = distinctPatterns.Count > 0
            ? distinctBases.SelectMany(b => distinctPatterns.Select(p => new Listing(b, p))).ToList()
            : distinctBases.Select(b => recurse ? LeafPattern(b) : new Listing(b, "*")).ToList();
        return (listings, recurse);
    }

    // "src/*.tmp" recursed is *.tmp below src; a plain directory is everything below it.
    private static Listing LeafPattern(string path)
    {
        var slash = path.LastIndexOfAny(['/', '\\']);
        var leaf = path[(slash + 1)..];
        if (leaf.AsSpan().IndexOfAny("*?[") < 0)
        {
            return new Listing(path, "*");
        }

        return new Listing(slash < 0 ? "." : slash == 0 ? path[..1] : path[..slash], leaf);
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
