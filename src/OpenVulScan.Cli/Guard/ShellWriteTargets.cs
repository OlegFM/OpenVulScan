using System.Text;

namespace OpenVulScan;

/// <summary>
/// Which words of a copy/move/link, a PowerShell write cmdlet or an in-place editor (<c>sed -i</c>, <c>perl -i</c>,
/// ShellInPlaceEditors.cs) are files it writes. Where the options leave that unclear, more words count as written:
/// over-matching is the safe side of a deny-list.
/// </summary>
internal static partial class ShellWriteTargets
{
    // The POSIX ones take clustered short options ("-vt DIR").
    private static readonly HashSet<string> s_posixCopyMove = new(StringComparer.OrdinalIgnoreCase) { "cp", "mv", "ln" };

    // Moving also removes the sources.
    private static readonly HashSet<string> s_moves = new(StringComparer.OrdinalIgnoreCase) { "mv", "move-item", "move", "mi" };

    // With an unknown option each operand is a possible destination for all the others.
    private const int MaxAmbiguousOperands = 64;

    // Short flags of cp, mv and ln (no value); 't' (target directory) and 'S' (backup suffix) take one.
    private const string CopyMoveFlagLetters = "abdfFHilLnPpRrsTuvxZ";

    private static readonly System.Buffers.SearchValues<char> s_letters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz");

    private enum Argument
    {
        None,
        Required,
        Optional,
    }

    // The long options of GNU cp, mv and ln together. Like getopt, a prefix that names exactly one of them is that one
    // (one that is unique here is unique in each program, or unknown there and the command fails).
    private static readonly (string Name, Argument Argument)[] s_copyMoveLongOptions =
    [
        ("--archive", Argument.None), ("--attributes-only", Argument.None), ("--backup", Argument.Optional),
        ("--copy-contents", Argument.None), ("--debug", Argument.None), ("--dereference", Argument.None),
        ("--force", Argument.None), ("--interactive", Argument.None), ("--link", Argument.None),
        ("--no-clobber", Argument.None), ("--no-dereference", Argument.None), ("--preserve", Argument.Optional),
        ("--no-preserve", Argument.Required), ("--parents", Argument.None), ("--recursive", Argument.None),
        ("--reflink", Argument.Optional), ("--remove-destination", Argument.None), ("--sparse", Argument.Required),
        ("--strip-trailing-slashes", Argument.None), ("--suffix", Argument.Required), ("--symbolic-link", Argument.None),
        ("--target-directory", Argument.Required), ("--no-target-directory", Argument.None), ("--update", Argument.Optional),
        ("--verbose", Argument.None), ("--keep-directory-symlink", Argument.None), ("--one-file-system", Argument.None),
        ("--context", Argument.Optional), ("--help", Argument.None), ("--version", Argument.None),
        ("--exchange", Argument.None), ("--no-copy", Argument.None), ("--directory", Argument.None),
        ("--logical", Argument.None), ("--physical", Argument.None), ("--relative", Argument.None),
        ("--symbolic", Argument.None),
    ];

    private enum PowerShellParameter
    {
        Path,
        NewName,
        Destination,
        Name,
        Data,
        Switch,
    }

    // Parameters of the PowerShell file cmdlets (Set-Content, Out-File, New-Item, Copy-Item, Remove-Item, ...) and the
    // common parameters. A prefix is accepted as PowerShell does; one that fits parameters of different kinds, or none,
    // is unknown and every other word then counts as a path.
    private static readonly (string Name, PowerShellParameter Kind)[] s_powerShellParameters =
    [
        ("Path", PowerShellParameter.Path), ("LiteralPath", PowerShellParameter.Path), ("PSPath", PowerShellParameter.Path),
        ("LP", PowerShellParameter.Path), ("FilePath", PowerShellParameter.Path), ("NewName", PowerShellParameter.NewName),
        ("Destination", PowerShellParameter.Destination), ("Name", PowerShellParameter.Name),
        ("Value", PowerShellParameter.Data), ("InputObject", PowerShellParameter.Data), ("Encoding", PowerShellParameter.Data),
        ("ItemType", PowerShellParameter.Data), ("Type", PowerShellParameter.Data), ("Stream", PowerShellParameter.Data),
        ("Filter", PowerShellParameter.Data), ("Include", PowerShellParameter.Data), ("Exclude", PowerShellParameter.Data),
        ("Credential", PowerShellParameter.Data), ("Width", PowerShellParameter.Data), ("Target", PowerShellParameter.Data),
        ("FromSession", PowerShellParameter.Data), ("ToSession", PowerShellParameter.Data),
        ("ErrorAction", PowerShellParameter.Data), ("WarningAction", PowerShellParameter.Data),
        ("InformationAction", PowerShellParameter.Data), ("ErrorVariable", PowerShellParameter.Data),
        ("WarningVariable", PowerShellParameter.Data), ("InformationVariable", PowerShellParameter.Data),
        ("OutVariable", PowerShellParameter.Data), ("OutBuffer", PowerShellParameter.Data),
        ("PipelineVariable", PowerShellParameter.Data), ("ProgressAction", PowerShellParameter.Data),
        ("EA", PowerShellParameter.Data), ("WA", PowerShellParameter.Data), ("INFA", PowerShellParameter.Data),
        ("EV", PowerShellParameter.Data), ("WV", PowerShellParameter.Data), ("IV", PowerShellParameter.Data),
        ("OV", PowerShellParameter.Data), ("OB", PowerShellParameter.Data), ("PV", PowerShellParameter.Data),
        ("PassThru", PowerShellParameter.Switch), ("Force", PowerShellParameter.Switch), ("NoNewline", PowerShellParameter.Switch),
        ("AsByteStream", PowerShellParameter.Switch), ("Append", PowerShellParameter.Switch),
        ("NoClobber", PowerShellParameter.Switch), ("Container", PowerShellParameter.Switch),
        ("Recurse", PowerShellParameter.Switch), ("WhatIf", PowerShellParameter.Switch), ("Confirm", PowerShellParameter.Switch),
        ("Verbose", PowerShellParameter.Switch), ("Debug", PowerShellParameter.Switch), ("WI", PowerShellParameter.Switch),
        ("CF", PowerShellParameter.Switch), ("VB", PowerShellParameter.Switch), ("DB", PowerShellParameter.Switch),
    ];

    // Their second positional parameter is data (-Value, -Encoding), not a path.
    private static readonly HashSet<string> s_dataSecondPositional = new(StringComparer.OrdinalIgnoreCase)
    {
        "set-content", "sc", "add-content", "ac", "out-file",
    };

    // New-Item's -Path is optional (the current directory): its -Name names the item.
    private static readonly HashSet<string> s_newItem = new(StringComparer.OrdinalIgnoreCase) { "new-item", "ni" };

    // What the PowerShell parameter parser found: values of path parameters, new names, destinations, New-Item names,
    // positionals.
    private sealed record PowerShellArguments(
        List<string> Paths,
        List<string> NewNames,
        List<string> Destinations,
        List<string> Names,
        List<string> Positionals,
        bool Ambiguous);

    /// <summary>
    /// cp/mv/ln/Copy-Item/Move-Item: the destination is <c>-t DIR</c> / <c>--target-directory[=]DIR</c> /
    /// <c>-Destination DIR</c> or else the last operand; the other operands are sources. A destination directory
    /// receives each source under its own name ("cp ../tpl/global.json ." writes ./global.json); a move also removes
    /// its sources. An option the tables do not know may take a value, so then every operand is a possible destination.
    /// Copy-Item / Move-Item are read word by word and with "a, b" arrays joined (<see cref="PowerShellReadings"/>).
    /// </summary>
    public static bool CopyMoveWrites(string name, List<string> args, string cwd, GuardContext context) =>
        s_posixCopyMove.Contains(name)
            ? CopyMoveWrites(name, ReadPosixCopyMove(args), cwd, context)
            : PowerShellReadings(args).Any(reading => CopyMoveWrites(name, ReadPowerShellCopyMove(reading), cwd, context));

    private static bool CopyMoveWrites(
        string name, (List<string> Operands, string? TargetDirectory, bool Ambiguous) parsed, string cwd, GuardContext context)
    {
        var (operands, targetDirectory, ambiguous) = parsed;
        if (s_moves.Contains(name) && operands.Any(o => GuardedPaths.IsGuardedToken(o, cwd, context)))
        {
            return true;
        }

        if (targetDirectory is not null)
        {
            if (Writes(targetDirectory, operands, isDirectory: true, cwd, context))
            {
                return true;
            }

            if (!ambiguous)
            {
                return false;
            }

            // An unknown option ("cp -Destination ." through PowerShell's cp alias) may have taken the value that looks
            // like the target directory: every operand is a possible destination as well.
        }

        if (operands.Count == 0)
        {
            return false;
        }

        if (operands.Count == 1 && string.Equals(name, "ln", StringComparison.OrdinalIgnoreCase))
        {
            // "ln SRC" links SRC's name into the current directory.
            return Writes(".", operands, isDirectory: true, cwd, context);
        }

        if (ambiguous && operands.Count > MaxAmbiguousOperands)
        {
            return true; // every operand against every other is too much to check: fail closed
        }

        var first = ambiguous ? 0 : operands.Count - 1;
        for (var d = first; d < operands.Count; d++)
        {
            var destination = d;
            if (Writes(operands[d], operands.Where((_, index) => index != destination), isDirectory: false, cwd, context))
            {
                return true;
            }
        }

        return false;
    }

    // Short clusters letter by letter: t (target directory) and S (suffix) take the rest of the cluster or the next word.
    // Long options are resolved like getopt (any unique prefix); a required value is glued with "=" or the next word, an
    // optional one only glued. An unknown or ambiguous option, or a value given to one that takes none, leaves it unclear
    // which words are operands: every operand is then a possible destination.
    private static (List<string> Operands, string? TargetDirectory, bool Ambiguous) ReadPosixCopyMove(List<string> args)
    {
        var operands = new List<string>();
        string? targetDirectory = null;
        var ambiguous = false;
        var endOfOptions = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (!endOfOptions && PowerShellColonValue(arg) is { } colonValue)
            {
                // cp / mv are Copy-Item / Move-Item in Windows PowerShell: "-Destination:." names a path.
                operands.Add(colonValue);
                ambiguous = true;
            }
            else if (!endOfOptions && arg.Length > 1 && arg[0] != '-' && IsDash(arg[0]))
            {
                // "–Destination ." (an en dash) is a PowerShell parameter: it may take the next word as its value.
                operands.Add(arg);
                ambiguous = true;
            }
            else if (endOfOptions || arg.Length < 2 || arg[0] != '-')
            {
                operands.Add(arg);
            }
            else if (arg == "--")
            {
                endOfOptions = true;
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = arg.IndexOf('=', StringComparison.Ordinal);
                var option = ResolveLongOption(equals < 0 ? arg : arg[..equals]);
                var value = equals >= 0 ? arg[(equals + 1)..] : null;
                if (option is not { } known || (known.Argument == Argument.None && value is not null))
                {
                    ambiguous = true;
                    continue;
                }

                if (known.Argument == Argument.Required && value is null && i + 1 < args.Count)
                {
                    value = args[++i];
                }

                targetDirectory = known.Name == "--target-directory" ? value : targetDirectory;
            }
            else
            {
                for (var k = 1; k < arg.Length; k++)
                {
                    if (arg[k] is 't' or 'S')
                    {
                        var value = k < arg.Length - 1 ? arg[(k + 1)..] : i + 1 < args.Count ? args[++i] : null;
                        targetDirectory = arg[k] == 't' ? value : targetDirectory;
                        break;
                    }

                    ambiguous |= !CopyMoveFlagLetters.Contains(arg[k], StringComparison.Ordinal);
                }
            }
        }

        // "a.json,global.json" is an array to Copy-Item / Move-Item: its parts are operands too, of unclear roles.
        if (operands.Exists(o => o.Contains(',', StringComparison.Ordinal)))
        {
            operands = operands.Concat(SplitArrays(operands)).Distinct(StringComparer.Ordinal).ToList();
            ambiguous = true;
        }

        return (operands, targetDirectory, ambiguous);
    }

    // The option an exact name or a unique prefix names; null when none or several do.
    private static (string Name, Argument Argument)? ResolveLongOption(string name)
    {
        (string Name, Argument Argument)? found = null;
        foreach (var option in s_copyMoveLongOptions)
        {
            if (option.Name == name)
            {
                return option;
            }

            if (option.Name.StartsWith(name, StringComparison.Ordinal))
            {
                if (found is not null)
                {
                    return null;
                }

                found = option;
            }
        }

        return found;
    }

    // Copy-Item / Move-Item (and copy/move): sources are -Path / -LiteralPath or the first positional, the destination is
    // -Destination or the second positional, else the current directory. When that binding is unclear every word is a
    // possible destination too.
    private static (List<string> Operands, string? TargetDirectory, bool Ambiguous) ReadPowerShellCopyMove(List<string> args)
    {
        var parsed = ReadPowerShellArguments(args);
        var sources = parsed.Paths.ToList();
        var destination = parsed.Destinations.LastOrDefault();
        var next = 0;
        if (sources.Count == 0 && next < parsed.Positionals.Count)
        {
            sources.Add(parsed.Positionals[next++]);
        }

        if (destination is null && next < parsed.Positionals.Count)
        {
            destination = parsed.Positionals[next++];
        }

        var ambiguous = parsed.Ambiguous || next < parsed.Positionals.Count || parsed.Destinations.Count > 1;

        // Unclear: the word taken as the destination may be a source ("Copy-Item -Zz . ../tpl/global.json").
        var operands = ambiguous
            ? [.. sources, .. parsed.Destinations, .. parsed.Positionals]
            : sources;
        return (SplitArrays(operands).Distinct(StringComparer.Ordinal).ToList(), destination ?? ".", ambiguous);
    }

    /// <summary>
    /// The paths a PowerShell write cmdlet (Set-Content, Out-File, New-Item, Remove-Item, Rename-Item, ...) writes: the
    /// values of -Path / -LiteralPath / -FilePath / -NewName (as any unique prefix, "-Param value" or "-Param:value"),
    /// New-Item's -Name, and the positionals, except the second positional of Set-Content / Add-Content / Out-File
    /// (-Value / -Encoding). -Value, -InputObject, -Encoding and the like are data. An unknown parameter makes every
    /// other word a path. "a,b" arrays are split. Both readings of <see cref="PowerShellReadings"/> count.
    /// </summary>
    public static List<string> PowerShellWritten(string name, List<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return PowerShellReadings(args).SelectMany(reading => WrittenIn(name, reading)).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The words of a PowerShell command, as they are and with "a, b" / "a ,b" / "a , b" joined into one array word
    /// ("a,b"). The scanner drops quotes, so a quoted comma ("-Value 'x,' global.json") cannot be told from an array
    /// comma: a deny-list checks both readings.
    /// </summary>
    public static IEnumerable<List<string>> PowerShellReadings(List<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        yield return args;
        var joined = JoinArrays(args);
        if (joined.Count != args.Count)
        {
            yield return joined;
        }
    }

    /// <summary>Whether the command moves (and so removes its sources).</summary>
    public static bool IsMove(string name) => s_moves.Contains(name);

    /// <summary>
    /// The items a PowerShell file cmdlet names itself, in either reading (R86): the -Path / -LiteralPath / -PSPath / -LP /
    /// -FilePath values, else the first positional (after an unknown parameter every positional), and New-Item's -Name.
    /// -NewName and -Destination name no source: a pipeline still binds the items they act on.
    /// </summary>
    public static List<string> PowerShellSources(string name, List<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var sources = new List<string>();
        foreach (var reading in PowerShellReadings(args))
        {
            var parsed = ReadPowerShellArguments(reading);
            sources.AddRange(parsed.Paths);
            sources.AddRange(parsed.Ambiguous ? parsed.Positionals : parsed.Positionals.Take(parsed.Paths.Count > 0 ? 0 : 1));
            sources.AddRange(s_newItem.Contains(name) ? parsed.Names : []);
        }

        return sources;
    }

    private static List<string> WrittenIn(string name, List<string> args)
    {
        var parsed = ReadPowerShellArguments(args);
        var paths = parsed.Paths.Concat(parsed.NewNames).Concat(parsed.Destinations).ToList();
        var positionals = parsed.Positionals;
        if (!parsed.Ambiguous && s_dataSecondPositional.Contains(name))
        {
            positionals = paths.Count > 0 ? [] : positionals.Take(1).ToList();
        }

        var written = SplitArrays(paths.Concat(positionals)).ToList();
        foreach (var itemName in SplitArrays(parsed.Names))
        {
            written.Add(itemName);
            written.AddRange(SplitArrays(paths).Select(path => path.TrimEnd('/', '\\') + "/" + itemName));
        }

        return written;
    }

    /// <summary>
    /// rm, tee, chmod and the like: every word but an option is written. rm is Remove-Item in Windows PowerShell, so a
    /// "-Path:x" word (also with a Unicode dash) names x, and "a.cs,global.json" names both parts as well.
    /// </summary>
    public static List<string> OperandsWritten(List<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var written = new List<string>();
        foreach (var arg in args)
        {
            var operand = arg.StartsWith('-') ? PowerShellColonValue(arg) : PowerShellColonValue(arg) ?? arg;
            if (operand is not null)
            {
                // One name to bash ("x,/../global.json" is ./global.json), an array to PowerShell's rm.
                written.Add(operand);
                written.AddRange(operand.Contains(',', StringComparison.Ordinal) ? SplitArray(operand) : []);
            }
        }

        return written;
    }

    // "-Name value", "-Name:value" and switches; any other word is a positional. Arrays are split where they are used.
    private static PowerShellArguments ReadPowerShellArguments(List<string> args)
    {
        var parsed = new PowerShellArguments([], [], [], [], [], Ambiguous: false);
        var ambiguous = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.Length < 2 || !IsDash(arg[0]) || !char.IsLetter(arg[1]))
            {
                parsed.Positionals.Add(arg);
                continue;
            }

            // "-Name: value" (T19): the value is the next word, except for a switch, whose next word stays a path.
            var colon = arg.IndexOf(':', StringComparison.Ordinal);
            var kind = ResolvePowerShellParameter(colon < 0 ? arg[1..] : arg[1..colon]);
            var value = colon < 0 || colon == arg.Length - 1 ? null : arg[(colon + 1)..];
            if (kind is null)
            {
                ambiguous = true;
                if (value is not null)
                {
                    parsed.Positionals.Add(value);
                }

                continue;
            }

            if (kind == PowerShellParameter.Switch)
            {
                continue;
            }

            if (value is null && i + 1 < args.Count)
            {
                value = args[++i];
            }

            var target = kind switch
            {
                PowerShellParameter.Path => parsed.Paths,
                PowerShellParameter.NewName => parsed.NewNames,
                PowerShellParameter.Destination => parsed.Destinations,
                PowerShellParameter.Name => parsed.Names,
                _ => null,
            };
            if (value is not null)
            {
                target?.Add(value);
            }
        }

        return parsed with { Ambiguous = ambiguous };
    }

    // The kind an exact name or a prefix names; null when it is unknown or fits parameters of different kinds.
    private static PowerShellParameter? ResolvePowerShellParameter(string name)
    {
        foreach (var (parameter, kind) in s_powerShellParameters)
        {
            if (parameter.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return kind;
            }
        }

        var kinds = s_powerShellParameters
            .Where(p => p.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Kind)
            .Distinct()
            .ToList();
        return kinds.Count == 1 ? kinds[0] : null;
    }

    /// <summary>
    /// The value of a PowerShell "-Name:value" word ("-Path:global.json"), which a POSIX reading of the same command
    /// (rm, cp, mv are PowerShell aliases on Windows) would skip as an option; null for anything else.
    /// </summary>
    public static string? PowerShellColonValue(string arg)
    {
        ArgumentNullException.ThrowIfNull(arg);
        var colon = arg.IndexOf(':', StringComparison.Ordinal);
        return colon >= 2 && IsDash(arg[0]) && !arg.AsSpan(1, colon - 1).ContainsAnyExcept(s_letters) ? arg[(colon + 1)..] : null;
    }

    /// <summary>PowerShell takes the en dash, em dash and horizontal bar for "-" in front of a parameter name.</summary>
    public static bool IsDash(char c) => c is '-' or '\u2013' or '\u2014' or '\u2015';

    // Linear in the total length (a word appended to a string per step was quadratic).
    private static List<string> JoinArrays(List<string> args)
    {
        var joined = new List<string>(args.Count);
        StringBuilder? current = null;
        foreach (var arg in args)
        {
            GuardDeadline.Check();
            if (current is not null && ((current.Length > 0 && current[^1] == ',') || arg.StartsWith(',')))
            {
                current.Append(arg);
                continue;
            }

            if (current is not null)
            {
                joined.Add(current.ToString());
            }

            current = new StringBuilder(arg);
        }

        if (current is not null)
        {
            joined.Add(current.ToString());
        }

        return joined;
    }

    // PowerShell arrays: "a.cs,global.json" names two paths. A brace group past the cap ("{global.json,a1,...}") stays
    // whole as well: the path check must meet it to fail closed.
    private static IEnumerable<string> SplitArrays(IEnumerable<string> values) => values.SelectMany(SplitArray);

    /// <summary>The items of one PowerShell array word ("bin,global.json"); a brace word past the cap stays whole too.</summary>
    public static IEnumerable<string> SplitArray(string value)
    {
        if (!value.Contains(',', StringComparison.Ordinal))
        {
            return [value];
        }

        var parts = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return value.Contains('{', StringComparison.Ordinal) ? parts.Prepend(value) : parts;
    }

    // The destination itself, or, when it is a directory, each source's name inside it.
    private static bool Writes(string destination, IEnumerable<string> sources, bool isDirectory, string cwd, GuardContext context)
    {
        if (GuardedPaths.IsGuardedToken(destination, cwd, context))
        {
            return true;
        }

        var destinationPath = GuardedPaths.Resolve(destination, cwd);
        if (destinationPath is null)
        {
            return false;
        }

        isDirectory = isDirectory || destination.EndsWith('/') || destination.EndsWith('\\') || destination is "." or ".."
            || (!GuardedPaths.IsNetworkPath(destinationPath) && Directory.Exists(destinationPath));
        // As a word: a source name with braces past the cap is "could not check", not a protected path.
        return isDirectory && sources.Distinct(StringComparer.Ordinal).Any(source =>
        {
            var name = FileName(source);
            return name.Length > 0 && GuardedPaths.IsGuardedToken(Path.Combine(destinationPath, name), cwd, context);
        });
    }

    // The last segment of a source, without a Windows drive ("C:*.txt" is "*.txt").
    private static string FileName(string source)
    {
        var trimmed = source.TrimEnd('/', '\\');
        if (trimmed.Length >= 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]))
        {
            trimmed = trimmed[2..];
        }

        return trimmed[(trimmed.LastIndexOfAny(['/', '\\']) + 1)..];
    }
}
