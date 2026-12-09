namespace OpenVulScan;

/// <summary>
/// Which words of a copy/move/link or an in-place editor (<c>sed -i</c>, <c>perl -i</c>) are files it writes. Where the
/// options leave that unclear, more words count as written: over-matching is the safe side of a deny-list.
/// </summary>
internal static class ShellWriteTargets
{
    // The POSIX ones take clustered short options ("-vt DIR").
    private static readonly HashSet<string> s_posixCopyMove = new(StringComparer.OrdinalIgnoreCase) { "cp", "mv", "ln" };

    // Moving also removes the sources.
    private static readonly HashSet<string> s_moves = new(StringComparer.OrdinalIgnoreCase) { "mv", "move-item", "move", "mi" };

    // With an unknown option each operand is a possible destination for all the others.
    private const int MaxAmbiguousOperands = 64;

    // Short flags of cp, mv and ln (no value); 't' (target directory) and 'S' (backup suffix) take one.
    private const string CopyMoveFlagLetters = "abdfFHilLnPpRrsTuvxZ";

    private static readonly HashSet<string> s_copyMoveLongFlags = new(StringComparer.Ordinal)
    {
        "--archive", "--attributes-only", "--backup", "--copy-contents", "--debug", "--dereference", "--force",
        "--interactive", "--link", "--logical", "--no-clobber", "--no-dereference", "--no-preserve", "--no-target-directory",
        "--one-file-system", "--parents", "--physical", "--preserve", "--recursive", "--reflink", "--relative",
        "--remove-destination", "--sparse", "--strip-trailing-slashes", "--symbolic", "--symbolic-link", "--update",
        "--verbose", "--context", "--exchange", "--no-copy", "--keep-directory-symlink", "--help", "--version",
    };

    // Short flags of sed and perl that neither take a value nor supply the script.
    private const string EditorFlagLetters = "nrEsuzpaw";

    private static readonly HashSet<string> s_editorLongOptions = new(StringComparer.Ordinal)
    {
        "--in-place", "--quiet", "--silent", "--regexp-extended", "--separate", "--null-data", "--zero-terminated",
        "--unbuffered", "--posix", "--debug", "--sandbox", "--follow-symlinks", "--line-length",
    };

    /// <summary>
    /// cp/mv/ln/Copy-Item/Move-Item: the destination is <c>-t DIR</c> / <c>--target-directory[=]DIR</c> /
    /// <c>-Destination DIR</c> or else the last operand; the other operands are sources. A destination directory
    /// receives each source under its own name ("cp ../tpl/global.json ." writes ./global.json); a move also removes
    /// its sources. An option the tables do not know may take a value, so then every operand is a possible destination.
    /// </summary>
    public static bool CopyMoveWrites(string name, List<string> args, string cwd, GuardContext context)
    {
        var (operands, targetDirectory, ambiguous) = s_posixCopyMove.Contains(name)
            ? ReadPosixCopyMove(args)
            : ReadPowerShellCopyMove(args);

        if (s_moves.Contains(name) && operands.Any(o => GuardedPaths.IsGuardedToken(o, cwd, context)))
        {
            return true;
        }

        if (targetDirectory is not null)
        {
            return Writes(targetDirectory, operands, isDirectory: true, cwd, context);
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

    /// <summary>
    /// The files an in-place editor changes: its operands minus the script. The script is the value of <c>-e</c> /
    /// <c>-f</c> / <c>--expression</c> / <c>--file</c>, also glued (<c>-es/a/b/</c>, <c>-pe's/a/b/'</c>); without one
    /// it is the first operand. An option the tables do not know leaves it unclear which word is the script, so then
    /// every operand counts.
    /// </summary>
    public static List<string> FileOperands(List<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var files = new List<string>();
        var scriptGiven = false;
        var ambiguous = false;
        var endOfOptions = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (endOfOptions || arg.Length < 2 || arg[0] != '-')
            {
                files.Add(arg);
            }
            else if (arg == "--")
            {
                endOfOptions = true;
            }
            else if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                var equals = arg.IndexOf('=', StringComparison.Ordinal);
                var option = equals < 0 ? arg : arg[..equals];
                if (option is "--expression" or "--file")
                {
                    scriptGiven = true;
                    i += equals < 0 ? 1 : 0;
                }
                else
                {
                    ambiguous |= !s_editorLongOptions.Contains(option);
                }
            }
            else
            {
                switch (ReadEditorCluster(arg))
                {
                    case EditorCluster.ScriptInNextWord:
                        scriptGiven = true;
                        i++;
                        break;
                    case EditorCluster.ScriptGlued:
                        scriptGiven = true;
                        break;
                    case EditorCluster.Unknown:
                        ambiguous = true;
                        break;
                    default:
                        break;
                }
            }
        }

        if (!scriptGiven && !ambiguous && files.Count > 0)
        {
            files.RemoveAt(0);
        }

        return files;
    }

    /// <summary>sed or perl with an in-place flag: <c>-i</c>, <c>-i.bak</c>, <c>-pi</c>, <c>--in-place</c>.</summary>
    public static bool IsInPlaceEditor(string name, List<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return (string.Equals(name, "sed", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "perl", StringComparison.OrdinalIgnoreCase))
            && args.Any(a => a.StartsWith("--in-place", StringComparison.Ordinal) || IsInPlaceCluster(a));
    }

    // A short cluster with 'i' before any script letter (e/f): "-i", "-i.bak", "-pi", "-0i"; not "-pe's/i/x/'".
    private static bool IsInPlaceCluster(string arg) =>
        arg.Length > 1 && arg[0] == '-' && arg[1] != '-' && arg.Skip(1).TakeWhile(c => c is not ('e' or 'f')).Contains('i');

    private enum EditorCluster
    {
        Flags,
        ScriptInNextWord,
        ScriptGlued,
        Unknown,
    }

    // e/f followed by more characters: the rest is the script. Otherwise letter by letter: i takes the rest as a backup
    // suffix ("-ie" is suffix "e"), a final e/f takes the next word, flags go on, anything else is unknown.
    private static EditorCluster ReadEditorCluster(string arg)
    {
        var scriptLetter = arg.IndexOfAny(['e', 'f'], 1);
        if (scriptLetter > 0 && scriptLetter < arg.Length - 1)
        {
            return EditorCluster.ScriptGlued;
        }

        for (var k = 1; k < arg.Length; k++)
        {
            var letter = arg[k];
            if (letter == 'i')
            {
                return EditorCluster.Flags;
            }

            if (letter is 'e' or 'f')
            {
                return EditorCluster.ScriptInNextWord;
            }

            if (!EditorFlagLetters.Contains(letter, StringComparison.Ordinal))
            {
                return EditorCluster.Unknown;
            }
        }

        return EditorCluster.Flags;
    }

    // Short clusters letter by letter: t (target directory) and S (suffix) take the rest of the cluster or the next word.
    // Long options: --target-directory and --suffix take a value (also as unambiguous prefixes); other values are glued.
    private static (List<string> Operands, string? TargetDirectory, bool Ambiguous) ReadPosixCopyMove(List<string> args)
    {
        var operands = new List<string>();
        string? targetDirectory = null;
        var ambiguous = false;
        var endOfOptions = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (endOfOptions || arg.Length < 2 || arg[0] != '-')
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
                var option = equals < 0 ? arg : arg[..equals];
                var value = equals >= 0 ? arg[(equals + 1)..] : null;
                if (IsLongPrefix(option, "--target-directory"))
                {
                    targetDirectory = value ?? (i + 1 < args.Count ? args[++i] : null);
                }
                else if (IsLongPrefix(option, "--suffix"))
                {
                    i += value is null ? 1 : 0;
                }
                else
                {
                    ambiguous |= value is null && !s_copyMoveLongFlags.Contains(option);
                }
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

        return (operands, targetDirectory, ambiguous);
    }

    // Copy-Item / Move-Item (and copy/move): -Destination DIR; other dash words are ignored and their values count as
    // sources (the destination is the last operand).
    private static (List<string> Operands, string? TargetDirectory, bool Ambiguous) ReadPowerShellCopyMove(List<string> args)
    {
        var operands = new List<string>();
        string? targetDirectory = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].Equals("-destination", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Count)
            {
                targetDirectory = args[++i];
            }
            else if (!args[i].StartsWith('-'))
            {
                operands.Add(args[i]);
            }
        }

        return (operands, targetDirectory, false);
    }

    // At least "--ta" / "--su": getopt accepts an unambiguous prefix of a long option.
    private static bool IsLongPrefix(string option, string longOption) =>
        option.Length >= 4 && longOption.StartsWith(option, StringComparison.Ordinal);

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
        return isDirectory && sources.Distinct(StringComparer.Ordinal).Any(source =>
        {
            var name = FileName(source);
            return name.Length > 0 && GuardedPaths.IsGuarded(Path.Combine(destinationPath, name), context);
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
