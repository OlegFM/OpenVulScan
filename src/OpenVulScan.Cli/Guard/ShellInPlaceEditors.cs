namespace OpenVulScan;

/// <summary>The files <c>sed -i</c> and <c>perl -i</c> change.</summary>
internal static partial class ShellWriteTargets
{
    // Short flags of sed and perl that neither take a value nor supply the script.
    private const string EditorFlagLetters = "nrEsuzpaw";

    private static readonly HashSet<string> s_editorLongOptions = new(StringComparer.Ordinal)
    {
        "--in-place", "--quiet", "--silent", "--regexp-extended", "--separate", "--null-data", "--zero-terminated",
        "--unbuffered", "--posix", "--debug", "--sandbox", "--follow-symlinks", "--line-length",
    };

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
}
