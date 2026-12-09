namespace OpenVulScan;

/// <summary>
/// The wrapper chain in front of a program: <c>NAME=value</c> assignments and <c>env</c>, <c>sudo</c>, <c>timeout 60</c>,
/// <c>nohup</c>, ... with their options. <c>env -S</c> and <c>eval</c> run a command line given as a string; it is
/// handed back for a nested scan.
/// </summary>
internal static partial class ShellTokenizer
{
    // Unknown wrapper options each add a program candidate; past this many the guard fails closed.
    private const int MaxAlternates = 8;

    private static readonly HashSet<string> s_wrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "command", "exec", "time", "nohup", "sudo", "builtin", "xargs", "nice", "timeout", "stdbuf",
    };

    // Reserved words in front of a command ("if git ...", "do rm ...", "! git ..."): skipped like wrappers. A "{" or "}"
    // word only gets here when quoted (unquoted ones separate commands); skipping it too matches more.
    private static readonly HashSet<string> s_keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "if", "then", "elif", "else", "fi", "do", "done", "while", "until", "esac", "coproc", "!", "{", "}", "(", ")",
    };

    // Heads that hold no command: "for x in ...", "case x in", "select x in ...", "function name".
    private static readonly HashSet<string> s_headKeywords = new(StringComparer.OrdinalIgnoreCase) { "for", "case", "select", "function" };

    // Short options of a wrapper: letters that take a value (the rest of the cluster, or the next word when last) and
    // letters that do not. Anything else is unknown.
    private sealed record WrapperOptions(string ValueLetters, string FlagLetters);

    private static readonly Dictionary<string, WrapperOptions> s_wrapperOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sudo"] = new("ugrtCDhp", "AbEHiKklnPSsVveB"),
        ["timeout"] = new("sk", "v"),
        ["nice"] = new("n", string.Empty),
        ["xargs"] = new("aInPdELs", "0oprtx"),
        ["stdbuf"] = new("ioe", string.Empty),
        ["exec"] = new("a", "cl"),
        ["time"] = new("fo", "pvaV"),
        ["command"] = new(string.Empty, "pvV"),
    };

    private static readonly HashSet<string> s_longValueOptions = new(StringComparer.Ordinal)
    {
        "--user", "--group", "--host", "--signal", "--kill-after", "--adjustment", "--chdir", "--role", "--type",
        "--prompt", "--close-from", "--other-user", "--command-timeout", "--arg0",
    };

    private static readonly HashSet<string> s_longFlagOptions = new(StringComparer.Ordinal)
    {
        "--foreground", "--preserve-status", "--verbose", "--help", "--version", "--login", "--shell", "--preserve-env",
        "--background", "--non-interactive", "--stdin", "--null", "--no-run-if-empty", "--open-tty", "--exit",
        "--portability", "--append",
    };

    private enum EnvArgument
    {
        None,
        Required,
        Optional,
    }

    // GNU env's long options; like getopt, a prefix that names exactly one of them is accepted.
    private static readonly (string Name, EnvArgument Argument)[] s_envLongOptions =
    [
        ("--ignore-environment", EnvArgument.None), ("--null", EnvArgument.None), ("--unset", EnvArgument.Required),
        ("--chdir", EnvArgument.Required), ("--split-string", EnvArgument.Required), ("--argv0", EnvArgument.Required),
        ("--block-signal", EnvArgument.Optional), ("--default-signal", EnvArgument.Optional),
        ("--ignore-signal", EnvArgument.Optional), ("--list-signal-handling", EnvArgument.None),
        ("--debug", EnvArgument.None), ("--help", EnvArgument.None), ("--version", EnvArgument.None),
    ];

    /// <summary>
    /// Index of the program word: leading <c>NAME=value</c> assignments and wrappers (<c>env</c>, <c>sudo</c>,
    /// <c>timeout 60</c>, ...) with their options are skipped. Returns <c>words.Count</c> when there is no program, also
    /// when <c>env -S</c> runs a command line of its own (the nested scan checks that one).
    /// </summary>
    public static int FindProgram(IReadOnlyList<string> words) => WalkWrappers(words, alternates: null, nested: null);

    /// <summary>The head of a for / select / case command ("for i in {1..100}"): its words are data, not a command.</summary>
    public static bool IsLoopOrCaseHead(IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        foreach (var word in words)
        {
            if (!IsAssignment(word) && !s_keywords.Contains(word))
            {
                return word is "for" or "select" or "case";
            }
        }

        return false;
    }

    // alternates: where a wrapper has an option the tables do not know, it may or may not take a value, so the word after
    // the next word is a second program candidate (fail closed: the guard evaluates both). nested: command lines that a
    // wrapper runs from a string (eval's joined arguments, env -S).
    private static int WalkWrappers(IReadOnlyList<string> words, List<int>? alternates, List<string>? nested)
    {
        ArgumentNullException.ThrowIfNull(words);
        var i = 0;
        while (i < words.Count)
        {
            var name = ProgramName(words[i]);
            if (IsAssignment(words[i]) || s_keywords.Contains(words[i]))
            {
                i++;
            }
            else if (s_headKeywords.Contains(words[i]))
            {
                return words.Count;
            }
            else if (name.Equals("env", StringComparison.OrdinalIgnoreCase))
            {
                i = SkipEnvArguments(words, i + 1, nested);
            }
            else if (name.Equals("eval", StringComparison.OrdinalIgnoreCase))
            {
                // eval joins its arguments with spaces and parses the result again, quotes included. That line holds
                // the rest of the chain, so later evals / env -S are found by its own scan.
                nested?.Add(string.Join(' ', words.Skip(i + 1)));
                nested = null;
                i++;
            }
            else if (s_wrappers.Contains(name))
            {
                i = SkipWrapperArguments(words, i + 1, name, alternates);
            }
            else
            {
                break;
            }
        }

        return i;
    }

    // Where alternate chains start ("sudo --zz 3 sudo --zz 3 git ..." has two), followed transitively; past the cap the
    // guard fails closed.
    private static List<int> AlternateStarts(string[] command)
    {
        var starts = new List<int>();
        for (var next = 0; next <= starts.Count; next++)
        {
            var start = next == 0 ? 0 : starts[next - 1];
            var alternates = new List<int>();
            WalkWrappers(new ArraySegment<string>(command, start, command.Length - start), alternates, nested: null);
            foreach (var alternate in alternates)
            {
                if (starts.Count == MaxAlternates)
                {
                    throw new ShellUncheckableException("the command has too many wrapper options for the guard to check");
                }

                starts.Add(start + alternate);
            }
        }

        return starts;
    }

    // Options with their values and, for timeout, the duration (always the first word after the options: when it is not
    // a valid duration, timeout runs nothing).
    private static int SkipWrapperArguments(IReadOnlyList<string> words, int index, string wrapper, List<int>? alternates)
    {
        var options = s_wrapperOptions.GetValueOrDefault(wrapper) ?? new WrapperOptions(string.Empty, string.Empty);
        var unknown = false;
        var i = index;
        while (i < words.Count && words[i].StartsWith('-') && words[i].Length > 1)
        {
            var option = words[i++];
            if (option == "--")
            {
                break;
            }

            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                var takesValue = s_longValueOptions.Contains(option);
                unknown |= !takesValue && !option.Contains('=', StringComparison.Ordinal) && !s_longFlagOptions.Contains(option);
                i += takesValue && i < words.Count ? 1 : 0;
                continue;
            }

            // A cluster is read letter by letter; a value letter takes the rest of the cluster or the next word.
            for (var k = 1; k < option.Length; k++)
            {
                if (options.ValueLetters.Contains(option[k], StringComparison.Ordinal))
                {
                    i += k == option.Length - 1 && i < words.Count ? 1 : 0;
                    break;
                }

                unknown |= !options.FlagLetters.Contains(option[k], StringComparison.Ordinal);
            }
        }

        if (unknown && i + 1 < words.Count)
        {
            alternates?.Add(i + 1);
        }

        if (string.Equals(wrapper, "timeout", StringComparison.OrdinalIgnoreCase) && i < words.Count)
        {
            i++;
        }

        return i;
    }

    // env [-i0v] [-u NAME] [-C DIR] [-a ARG] [-S STRING] [--long[=VALUE]] [-] [--] ...: an option env does not have fails
    // closed. -S / --split-string splits its value into words and reads options again from them; the remaining words
    // follow, so "env <value> <rest>" is handed back as a nested command line and the program is "none" here.
    private static int SkipEnvArguments(IReadOnlyList<string> words, int index, List<string>? nested)
    {
        var i = index;
        while (i < words.Count && words[i].StartsWith('-'))
        {
            var option = words[i++];
            if (option == "--")
            {
                break;
            }

            if (option == "-")
            {
                continue; // the same as -i
            }

            var split = option.StartsWith("--", StringComparison.Ordinal)
                ? ReadEnvLongOption(option, words, ref i)
                : ReadEnvCluster(option, words, ref i);
            if (split is not null)
            {
                // GNU env decodes escapes ("\_" is a space), expands ${VAR} and drops "#" comments in the string; the
                // scan below would read it differently.
                if (split.AsSpan().IndexOfAny('\\', '$', '#') >= 0)
                {
                    throw new ShellUncheckableException("the guard cannot check an env -S string with escapes, variables or comments");
                }

                nested?.Add("env " + split + string.Concat(words.Skip(i).Select(w => " " + QuoteWord(w))));
                return words.Count;
            }
        }

        return i;
    }

    // Returns the value of --split-string (or of an unambiguous prefix such as --split / --sp); null for other options.
    private static string? ReadEnvLongOption(string option, IReadOnlyList<string> words, ref int i)
    {
        var equals = option.IndexOf('=', StringComparison.Ordinal);
        var name = equals < 0 ? option : option[..equals];
        var matches = s_envLongOptions.Where(o => o.Name.StartsWith(name, StringComparison.Ordinal)).ToList();
        var exact = matches.FindIndex(o => o.Name == name);
        if (exact < 0 && matches.Count != 1)
        {
            throw new ShellUncheckableException("the guard does not know this env option");
        }

        var (fullName, argument) = matches[Math.Max(exact, 0)];
        var value = equals >= 0 ? option[(equals + 1)..]
            : argument == EnvArgument.Required && i < words.Count ? words[i++]
            : null;
        return fullName == "--split-string" ? value : null;
    }

    // Returns the value of -S; null for other options.
    private static string? ReadEnvCluster(string option, IReadOnlyList<string> words, ref int i)
    {
        for (var k = 1; k < option.Length; k++)
        {
            var letter = option[k];
            if (letter is 'u' or 'C' or 'S' or 'a')
            {
                var value = k < option.Length - 1 ? option[(k + 1)..] : i < words.Count ? words[i++] : null;
                return letter == 'S' ? value : null;
            }

            if (letter is not ('i' or '0' or 'v'))
            {
                throw new ShellUncheckableException("the guard does not know this env option");
            }
        }

        return null;
    }

    // A word as a single-quoted literal for a command line that is scanned again.
    private static string QuoteWord(string word) => "'" + word.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
