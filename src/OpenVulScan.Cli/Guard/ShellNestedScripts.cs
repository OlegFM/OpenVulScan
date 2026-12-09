namespace OpenVulScan;

/// <summary>
/// Command lines that run from a string or from stdin: <c>bash -c</c>, <c>pwsh -Command</c>, <c>cmd /c</c>,
/// <c>eval</c>, <c>env -S</c>, heredocs and herestrings fed to a shell, and pipes into a shell that reads stdin.
/// </summary>
internal static partial class ShellTokenizer
{
    private static readonly HashSet<string> s_posixShells = new(StringComparer.OrdinalIgnoreCase) { "sh", "bash", "zsh", "dash", "ksh" };

    private static readonly HashSet<string> s_powerShells = new(StringComparer.OrdinalIgnoreCase) { "pwsh", "powershell" };

    // pwsh switches without a value, and options with one (a prefix is accepted, as pwsh does). Any other option, or a
    // prefix of both kinds ("-i", "-s"), is not checked: the command is denied.
    private static readonly string[] s_powerShellFlags =
    [
        "noprofile", "nologo", "noninteractive", "noexit", "sta", "mta", "login", "interactive", "noprofileloadtime",
        "help",
    ];

    private static readonly string[] s_powerShellValueOptions =
    [
        "executionpolicy", "workingdirectory", "configurationname", "configurationfile", "outputformat", "inputformat",
        "windowstyle", "settingsfile", "custompipename", "psconsolefile",
        "version", // a value in Windows PowerShell ("-Version 2"); pwsh prints its version and runs nothing
    ];

    // Short forms that are not a prefix of their option, or that pwsh reads as the value option ("-in" = -InputFormat).
    private static readonly HashSet<string> s_powerShellValueAliases = new(StringComparer.OrdinalIgnoreCase) { "ep", "wd", "of", "if", "in" };

    private static readonly HashSet<string> s_cmdCommandSwitches = new(StringComparer.OrdinalIgnoreCase) { "/c", "/k", "//c", "//k" };

    private static readonly HashSet<string> s_sourceCommands = new(StringComparer.Ordinal) { "source", "." };

    private static readonly HashSet<string> s_payloadWriters = new(StringComparer.OrdinalIgnoreCase) { "echo", "write-output" };

    private enum ScriptSource
    {
        None,
        CommandString,
        File,
        Stdin,
    }

    // Where a shell takes its script from; Text is the command string.
    private readonly record struct ShellScript(ScriptSource Source, string? Text);

    /// <summary>Whether the command runs a command line from a string (eval, env -S, sh -c, pwsh -Command, cmd /c).</summary>
    public static bool RunsCommandLines(IReadOnlyList<string> command) => NestedLines(command).Count > 0;

    // The command lines a command runs from strings: eval's joined arguments, env -S, sh -c / pwsh -Command / cmd /c.
    private static List<string> NestedLines(IReadOnlyList<string> command)
    {
        var nested = new List<string>();
        var program = WalkWrappers(command, alternates: null, nested);
        if (program < command.Count && ReadShellInvocation(command, program) is { Source: ScriptSource.CommandString, Text: { } script })
        {
            nested.Add(script);
        }

        nested.RemoveAll(string.IsNullOrWhiteSpace);
        return nested;
    }

    // The receiver of a heredoc or herestring runs it: source / . / eval, or a shell that is not given a -c / -Command /
    // cmd /c string (a script file operand counts too: matching more is the safe side), also behind env -S, eval or
    // sh -c ("env -S bash <<EOF").
    private static bool IsScriptReader(string[] command, int depth) =>
        ReaderCandidates(command, depth).Exists(c => IsDirectReader(c, stdinOnly: false));

    private static bool IsStdinShell(string[] command, int depth) =>
        ReaderCandidates(command, depth).Exists(c => IsDirectReader(c, stdinOnly: true));

    // The command and, where it (or an alternate chain) runs command lines from strings, the commands of those lines,
    // scanned once more without reader checks of their own: that list already holds every deeper level, and the main
    // scan checks the same lines in full. Any of them may read the input (matching more is the safe side).
    private static List<IReadOnlyList<string>> ReaderCandidates(string[] command, int depth)
    {
        var candidates = new List<IReadOnlyList<string>> { command };
        foreach (var start in AlternateStarts(command).Prepend(0))
        {
            foreach (var line in NestedLines(new ArraySegment<string>(command, start, command.Length - start)))
            {
                var overCapWords = new HashSet<string>(StringComparer.Ordinal);
                new Scanner(line, candidates, overCapWords, NewProducers(), depth + 1) { ReaderChecks = false }
                    .ScanCommands(untilCloseParen: false);
            }
        }

        return candidates;
    }

    private static bool IsDirectReader(IReadOnlyList<string> command, bool stdinOnly)
    {
        var words = command as string[] ?? [.. command];
        var chain = words.Take(FindProgram(words)).ToList();
        if (IsXargsChain(chain))
        {
            return false;
        }

        if (!stdinOnly && chain.Exists(w => ProgramName(w).Equals("eval", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return ProgramCandidates(words).Exists(p =>
            (!stdinOnly && s_sourceCommands.Contains(ProgramName(words[p])))
            || ReadShellInvocation(words, p).Source switch
            {
                ScriptSource.Stdin => true,
                ScriptSource.File => !stdinOnly,
                _ => false,
            });
    }

    // xargs runs its program with operands and stdin from /dev/null ("ls | xargs sh" reads no script), unless -a /
    // --arg-file leaves stdin to the program. Only xargs as the first word after assignments counts: in
    // "env -u xargs bash" or "sudo -u xargs bash" it is an option value, and bash reads stdin.
    private static bool IsXargsChain(List<string> chain)
    {
        var first = chain.FindIndex(w => !IsAssignment(w));
        return first >= 0 && ProgramName(chain[first]).Equals("xargs", StringComparison.OrdinalIgnoreCase) && !chain.Skip(first + 1).Any(w =>
            w.StartsWith("--a", StringComparison.Ordinal)
            || (w.Length > 1 && w[0] == '-' && w[1] != '-' && w.Contains('a', StringComparison.Ordinal)));
    }

    // The program word and, where a wrapper option the tables do not know may have taken a value, the program of each
    // alternate chain (see AlternateStarts).
    private static List<int> ProgramCandidates(string[] command)
    {
        var candidates = new List<int>();
        foreach (var start in AlternateStarts(command).Prepend(0))
        {
            var program = start + FindProgram(new ArraySegment<string>(command, start, command.Length - start));
            if (program < command.Length)
            {
                candidates.Add(program);
            }
        }

        return candidates;
    }

    private static ShellScript ReadShellInvocation(IReadOnlyList<string> command, int program)
    {
        var name = ProgramName(command[program]);
        if (s_posixShells.Contains(name))
        {
            return ReadPosixShell(command, program + 1);
        }

        if (s_powerShells.Contains(name))
        {
            return ReadPowerShell(command, program + 1, positionalIsCommand: name.Equals("powershell", StringComparison.OrdinalIgnoreCase));
        }

        return name.Equals("cmd", StringComparison.OrdinalIgnoreCase) ? ReadCmd(command, program + 1) : default;
    }

    // sh [-abc...] [-o opt] [+o opt] [--rcfile f] [--] [operand ...]: with c the first operand is the script; with s, or
    // without an operand, or with "-" / "/dev/stdin", the script comes from stdin; otherwise the operand is a script file.
    private static ShellScript ReadPosixShell(IReadOnlyList<string> command, int start)
    {
        var commandString = false;
        var stdin = false;
        var i = start;
        for (; i < command.Count; i++)
        {
            var word = command[i];
            if (word is "-" or "--")
            {
                i++;
                break;
            }

            if (word.Length < 2 || word[0] is not ('-' or '+'))
            {
                break;
            }

            if (word.StartsWith("--", StringComparison.Ordinal))
            {
                i += word is "--rcfile" or "--init-file" ? 1 : 0;
                continue;
            }

            commandString |= word.Contains('c', StringComparison.Ordinal);
            stdin |= word.Contains('s', StringComparison.Ordinal);
            i += word.Contains('o', StringComparison.OrdinalIgnoreCase) ? 1 : 0; // -o / -O take the next word
        }

        var operand = i < command.Count ? command[i] : null;
        if (commandString)
        {
            return new ShellScript(ScriptSource.CommandString, operand);
        }

        return stdin || operand is null or "-" or "/dev/stdin"
            ? new ShellScript(ScriptSource.Stdin, null)
            : new ShellScript(ScriptSource.File, operand);
    }

    // pwsh [-NoProfile ...] [-ExecutionPolicy x ...] -Command <words...> | -File <path> | <positional>: "-Command -" and
    // "-File -" read stdin, as does pwsh without a command. The positional is -File for pwsh and -Command for powershell.
    private static ShellScript ReadPowerShell(IReadOnlyList<string> command, int start, bool positionalIsCommand)
    {
        for (var i = start; i < command.Count; i++)
        {
            var word = command[i];
            if (word == "-")
            {
                return new ShellScript(ScriptSource.Stdin, null); // "-Command -" / "-File -" as a positional
            }

            if (PowerShellSwitch(word) is not { } name)
            {
                return positionalIsCommand ? new ShellScript(ScriptSource.CommandString, JoinRest(command, i))
                    : new ShellScript(ScriptSource.File, word);
            }

            if (IsPrefixOf(name, "command") || IsPrefixOf(name, "commandwithargs") || name.Equals("cwa", StringComparison.OrdinalIgnoreCase))
            {
                var script = JoinRest(command, i + 1);
                return script == "-" ? new ShellScript(ScriptSource.Stdin, null) : new ShellScript(ScriptSource.CommandString, script);
            }

            if (IsPrefixOf(name, "file"))
            {
                var file = i + 1 < command.Count ? command[i + 1] : "-";
                return file == "-" ? new ShellScript(ScriptSource.Stdin, null) : new ShellScript(ScriptSource.File, file);
            }

            // "-e", "-ec", "-enc", ... -EncodedCommand: base64 the guard does not decode.
            if (IsPrefixOf(name, "encodedcommand") || name.Equals("ec", StringComparison.OrdinalIgnoreCase))
            {
                throw new ShellUncheckableException("the guard cannot check an encoded PowerShell command");
            }

            if (!s_powerShellValueAliases.Contains(name))
            {
                var flag = s_powerShellFlags.Any(f => IsPrefixOf(name, f));
                if (flag == s_powerShellValueOptions.Any(o => IsPrefixOf(name, o)))
                {
                    throw new ShellUncheckableException("the guard does not know this PowerShell option");
                }

                if (flag)
                {
                    continue;
                }
            }

            i++; // the option's value (-ExecutionPolicy Bypass, -WorkingDirectory dir, ...)
        }

        return new ShellScript(ScriptSource.Stdin, null);
    }

    // The switch name in "-Name", "--name" or "/Name" (pwsh also reads the Unicode dashes as "-"); null for a positional.
    // "/x/y" is a path, not a switch.
    private static string? PowerShellSwitch(string word)
    {
        if (word.Length < 2)
        {
            return null;
        }

        var first = word[0];
        var dash = first is '-' or '–' or '—' or '―';
        if (!dash && (first != '/' || word.IndexOf('/', 1) >= 0))
        {
            return null;
        }

        var name = word[(dash && word[1] == first ? 2 : 1)..];
        return name.Length > 0 ? name : throw new ShellUncheckableException("the guard does not know this PowerShell option");
    }

    // cmd [/q /d ...] /c|/k <command...>; "//c" is how Git Bash passes /c. Without /c or /k cmd reads stdin.
    private static ShellScript ReadCmd(IReadOnlyList<string> command, int start)
    {
        for (var i = start; i < command.Count; i++)
        {
            if (s_cmdCommandSwitches.Contains(command[i]))
            {
                return new ShellScript(ScriptSource.CommandString, JoinRest(command, i + 1));
            }
        }

        return new ShellScript(ScriptSource.Stdin, null);
    }

    private static bool IsPrefixOf(string prefix, string word) => word.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);

    // pwsh -Command and cmd /c join the remaining words with spaces and parse the result, quotes included.
    private static string JoinRest(IReadOnlyList<string> command, int start) => string.Join(' ', command.Skip(start));

    // What a pipeline stage writes into a shell that reads stdin, as a command line: the words of echo / Write-Output
    // (echo's own -n/-E dropped). Any other producer (cat file, curl, printf) and echo escapes (-e, any backslash) cannot
    // be checked, so they fail closed.
    private static string? StagePayload(string[] stage)
    {
        var program = FindProgram(stage);
        if (program >= stage.Length)
        {
            // Only assignments write nothing; "env -S ..." runs a command the guard cannot see from here.
            if (stage.All(IsAssignment))
            {
                return null;
            }

            throw PipedScript();
        }

        var name = ProgramName(stage[program]);
        if (!s_payloadWriters.Contains(name))
        {
            throw PipedScript();
        }

        var words = stage.Skip(program + 1).ToList();
        if (name.Equals("echo", StringComparison.OrdinalIgnoreCase))
        {
            var options = words.TakeWhile(w => w.Length > 1 && w[0] == '-' && w.Skip(1).All(c => c is 'n' or 'e' or 'E')).Count();
            if (words.Take(options).Any(o => o.Contains('e', StringComparison.Ordinal)) || words.Any(w => w.Contains('\\', StringComparison.Ordinal)))
            {
                throw PipedScript();
            }

            words = words.Skip(options).ToList();
        }

        return string.Join(' ', words);
    }

    private static ShellUncheckableException PipedScript() => new("the guard cannot check a script piped into a shell");

    private sealed partial class Scanner
    {
        // Scans the command lines the command runs from strings, one level deeper, into the same output.
        private void ExpandNested(IReadOnlyList<string> command)
        {
            foreach (var line in NestedLines(command))
            {
                new Scanner(line, commands, overCapWords, producers, depth + 1) { ReaderChecks = ReaderChecks }
                    .ScanCommands(untilCloseParen: false);
            }
        }
    }
}
