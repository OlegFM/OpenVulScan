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

    // FileSystem provider parameters: a static parameter with the same prefix wins ("-fi" is -Filter, "-fo" is -Force;
    // "-f" stays ambiguous between -Filter and -Force; PowerShell 7.6).
    private static readonly HashSet<string> s_dynamicItemParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "File", "Directory", "Hidden", "System", "FollowSymlink", "Attributes",
    };

    // One directory (or item) a producer lists and the name pattern it lists it with; Recurse: at every depth below it.
    private readonly record struct Listing(string Base, string Pattern);

    /// <summary>
    /// What a Get-ChildItem / Get-Item producer lists, read once per command line (M6): its listings, whether they recurse,
    /// and the items (each base and base/pattern). Whether writing them changes a protected path is kept per directory.
    /// </summary>
    private sealed class ProducerItems(List<Listing> listings, bool recurse)
    {
        private readonly Dictionary<string, bool> _guardedFrom = new(StringComparer.Ordinal);

        public List<Listing> Listings { get; } = listings;

        public List<string> Items { get; } = listings
            .SelectMany(listing => new[] { listing.Base, listing.Base.TrimEnd('/', '\\') + "/" + listing.Pattern })
            .Distinct(StringComparer.Ordinal)
            .ToList();

        public bool GuardedWhenWritten(string cwd, GuardContext context)
        {
            if (!_guardedFrom.TryGetValue(cwd, out var guarded))
            {
                guarded = Items.Exists(item => GuardedPaths.IsGuardedToken(item, cwd, context))
                    || (recurse && Listings.Exists(listing => GuardedPaths.AnyGuardedBelow(listing.Base, listing.Pattern, cwd, context)));
                _guardedFrom[cwd] = guarded;
            }

            return guarded;
        }
    }

    /// <summary>
    /// P1 / P2. A writer without a source of its own that is not piped gets its path from something the guard cannot
    /// read (P2, uncheckable); piped, it writes what its producer lists (P1, <see cref="CheckProducer"/>). A program run
    /// through xargs gets its arguments from xargs, not the pipe. A ForEach-Object stage is read by
    /// <see cref="EvaluateForEachBlock"/> (N5, T18); a writer with <c>$_</c> in a path, wherever it stands, by
    /// <see cref="CheckItemWriter"/> against every ForEach-Object stage of the line and its own Get-ChildItem /
    /// Get-Item producer (I-1).
    /// </summary>
    private static GuardDecision? EvaluatePipelinePaths(
        string name,
        List<string> args,
        List<string> words,
        int program,
        IReadOnlyList<string>? producer,
        PipelineScope pipeline,
        string cwd,
        GuardContext context)
    {
        if (ShellTokenizer.RunsThroughXargs(words, program))
        {
            CheckXargsReplacement(words);
            return null;
        }

        if (producer is not null && EvaluateForEachBlock(words[program], args, producer, pipeline, cwd, context) is { } blockDecision)
        {
            return blockDecision;
        }

        if (!IsPipelineWriter(name))
        {
            return null;
        }

        // The producer is read only where it matters (a cap breach is uncheckable).
        bool ListsItems() => producer is not null && pipeline.ItemsOf(producer) is not null;
        if (args.Exists(IsPipelineItem)
            && CheckItemWriter(name, args, ListsItems() ? [.. pipeline.ScriptBlockProducers, producer!] : pipeline.ScriptBlockProducers, pipeline, cwd, context)
                is { } itemDecision)
        {
            return itemDecision;
        }

        // M3: only a Get-ChildItem / Get-Item producer is acted on whatever a Rename-Item / Move-Item is given.
        if (!(s_renamesAndMoves.Contains(name) && ListsItems()) && HasOwnSource(name, args, piped: producer is not null))
        {
            return null;
        }

        return producer is null
            ? throw new ShellUncheckableException("the guard cannot check a write command whose path is not a plain word")
            : CheckProducer(name, args, producer, pipeline, cwd, context);
    }

    private static bool IsPipelineWriter(string name) =>
        s_pipelineCopyMove.Contains(name) || s_powerShellWriters.Contains(name) || s_pipelineRemovers.Contains(name);

    // N1 / N2: only a source path counts (rm and rmdir read as Remove-Item). T19: piped, a "-Param:" the parameter tables
    // leave unclear ("-Zz: x", "-Force: x") may take the next word, so the producer is checked as well.
    private static bool HasOwnSource(string name, List<string> args, bool piped) =>
        ShellWriteTargets.PowerShellSources(s_pipelineRemovers.Contains(name) ? "remove-item" : name, args).Count > 0
        && !(piped && args.Exists(arg => arg.Length > 2 && ShellWriteTargets.IsDash(arg[0]) && char.IsLetter(arg[1]) && arg[^1] == ':'));

    /// <summary>
    /// The writer <paramref name="name"/> fed what <paramref name="producer"/> lists: a copy gets the items as sources,
    /// every other writer writes (removes, changes, renames, moves away) the items themselves.
    /// </summary>
    private static GuardDecision? CheckProducer(
        string name, List<string> args, IReadOnlyList<string> producer, PipelineScope pipeline, string cwd, GuardContext context)
    {
        var items = pipeline.Items(producer);
        var copyMove = s_pipelineCopyMove.Contains(name);
        if (copyMove && ShellWriteTargets.CopyMoveWrites(name, [.. args, .. items.Items], cwd, context))
        {
            return s_protectedWrite;
        }

        return (!copyMove || ShellWriteTargets.IsMove(name)) && items.GuardedWhenWritten(cwd, context) ? s_protectedWrite : null;
    }

    // Get-ChildItem / Get-Item and what they list; null for any other producer.
    private static ProducerItems? ReadProducer(IReadOnlyList<string> producer)
    {
        var producerWords = WithoutRedirections(producer);
        var producerProgram = ShellTokenizer.FindProgram(producerWords);
        if (producerProgram >= producerWords.Count || !s_itemProducers.Contains(ShellTokenizer.ProgramName(producerWords[producerProgram])))
        {
            return null;
        }

        var (listings, recurse) = ReadItemQuery(producerWords.Skip(producerProgram + 1).ToList());
        return new ProducerItems(listings, recurse);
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
    // Each directory is listed with each -Filter / -Include pattern, or "*"; with -Recurse and no pattern a leaf is also
    // the pattern below its parent (N6, M4). "-Param: value" takes the next word (T19).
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
                var value = colon >= 0 && colon < arg.Length - 1 ? arg[(colon + 1)..] : takesValue && i + 1 < reading.Count ? reading[++i] : null;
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
            : distinctBases.SelectMany(b => recurse ? LeafPatterns(b) : [new Listing(b, "*")]).ToList();
        return (listings, recurse);
    }

    // "src/*.tmp" recursed is *.tmp below src. A literal leaf is everything below it and, where it does not exist at the
    // top, that name at every depth below its parent (M4: "gci -Recurse pre-commit" finds .husky/pre-commit).
    private static Listing[] LeafPatterns(string path)
    {
        var slash = path.LastIndexOfAny(['/', '\\']);
        var leaf = path[(slash + 1)..];
        var below = new Listing(slash < 0 ? "." : slash == 0 ? path[..1] : path[..slash], leaf);
        return leaf.AsSpan().IndexOfAny("*?[") >= 0 ? [below]
            : leaf is "" or "." or ".." ? [new Listing(path, "*")]
            : [new Listing(path, "*"), below];
    }

    // The kind an exact name or a unique prefix names ("-r" is -Recurse, M5: "-fi" is -Filter over the provider's -File);
    // null when it is unknown or names several ("-e", "-f").
    private static ItemParameter? ResolveItemParameter(string name)
    {
        var exact = Array.Find(s_itemParameters, p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (exact.Name is not null)
        {
            return exact.Kind;
        }

        var prefixed = s_itemParameters.Where(p => p.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (prefixed.Count > 1)
        {
            prefixed.RemoveAll(p => s_dynamicItemParameters.Contains(p.Name));
        }

        return prefixed.Count == 1 ? prefixed[0].Kind : null;
    }
}
