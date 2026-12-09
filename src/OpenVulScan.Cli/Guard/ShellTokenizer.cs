using System.Buffers;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Splits a shell command line (bash, PowerShell or cmd flavoured) into simple commands of words. It is a
/// deliberately small scanner, not a shell: quotes, a few backslash escapes, command separators, redirections
/// (<c>&gt; &gt;&gt; &gt;| &amp;&gt; &gt;&amp;file</c>), heredocs (bodies are data and skipped), command substitution
/// (<c>$(...)</c> and backticks become commands of their own), and the string argument of <c>bash -c</c>,
/// <c>pwsh -Command</c>, <c>cmd /c</c> and <c>eval</c>. <c>x | xargs y</c> also yields <c>y</c> with the words of <c>x</c>.
/// A quoted <c>&gt;</c> word is indistinguishable from a redirection (a harmless over-approximation).
/// </summary>
internal static class ShellTokenizer
{
    private const int MaxNesting = 16;

    private static readonly SearchValues<char> s_nameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly SearchValues<char> s_wordEnd = SearchValues.Create(" \t\r\n;|&<>()");

    private static readonly HashSet<string> s_wrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "env", "command", "exec", "time", "nohup", "sudo", "builtin", "eval", "xargs", "nice", "timeout", "stdbuf",
    };

    private static readonly HashSet<string> s_posixShells = new(StringComparer.OrdinalIgnoreCase) { "sh", "bash", "zsh", "dash" };
    // Programs that execute what they read on stdin.
    private static readonly HashSet<string> s_scriptReaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "ksh", "pwsh", "powershell", "cmd", "eval", "source", ".",
    };

    private static readonly HashSet<string> s_stdinShells = new(StringComparer.OrdinalIgnoreCase)
    {
        "sh", "bash", "zsh", "dash", "ksh", "pwsh", "powershell", "cmd",
    };

    private static readonly HashSet<string> s_payloadWriters = new(StringComparer.OrdinalIgnoreCase)
    {
        "echo", "write-output",
    };

    private static readonly HashSet<string> s_powerShells = new(StringComparer.OrdinalIgnoreCase) { "pwsh", "powershell" };

    public static IReadOnlyList<IReadOnlyList<string>> SplitCommands(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var commands = new List<IReadOnlyList<string>>();
        new Scanner(commandLine, commands, 0).ScanCommands(untilCloseParen: false);
        return commands;
    }

    /// <summary>File name of a program token without directories and a trailing <c>.exe</c>.</summary>
    public static string ProgramName(string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        var name = token[(token.LastIndexOfAny(['/', '\\']) + 1)..];
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary><c>NAME=value</c> (a shell variable assignment).</summary>
    public static bool IsAssignment(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        var equals = word.IndexOf('=', StringComparison.Ordinal);
        if (equals <= 0 || char.IsAsciiDigit(word[0]))
        {
            return false;
        }

        return word.AsSpan(0, equals).IndexOfAnyExcept(s_nameChars) < 0;
    }

    /// <summary>
    /// Index of the program word: leading <c>NAME=value</c> assignments and wrappers (<c>env</c>, <c>sudo</c>,
    /// <c>timeout 60</c>, ...) with their options are skipped. Returns <c>words.Count</c> when there is no program.
    /// </summary>
    public static int FindProgram(IReadOnlyList<string> words) => FindProgram(words, null);

    // Where a wrapper has an option the tables do not know, it may or may not take a value: the word after the next
    // word is then a second program candidate, collected in alternates (fail closed: the guard evaluates both).
    private static int FindProgram(IReadOnlyList<string> words, List<int>? alternates)
    {
        ArgumentNullException.ThrowIfNull(words);
        var i = 0;
        while (i < words.Count)
        {
            var name = ProgramName(words[i]);
            if (IsAssignment(words[i]))
            {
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

    // Short options of a wrapper: letters that take a value (the rest of the cluster, or the next word when last) and
    // letters that do not. Anything else is unknown.
    private sealed record WrapperOptions(string ValueLetters, string FlagLetters);

    private static readonly Dictionary<string, WrapperOptions> s_wrapperOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sudo"] = new("ugrtCDhp", "AbEHiKklnPSsVveB"),
        ["timeout"] = new("sk", "v"),
        ["nice"] = new("n", string.Empty),
        ["xargs"] = new("aInPdELs", "0oprtx"),
        ["env"] = new("uCS", "i0v"),
        ["stdbuf"] = new("ioe", string.Empty),
        ["exec"] = new("a", "cl"),
        ["time"] = new("fo", "pvaV"),
        ["command"] = new(string.Empty, "pvV"),
        ["nohup"] = new(string.Empty, string.Empty),
        ["builtin"] = new(string.Empty, string.Empty),
        ["eval"] = new(string.Empty, string.Empty),
    };

    private static readonly HashSet<string> s_longValueOptions = new(StringComparer.Ordinal)
    {
        "--user", "--group", "--host", "--signal", "--kill-after", "--adjustment", "--unset", "--chdir", "--role", "--type",
        "--prompt", "--close-from", "--other-user", "--command-timeout", "--arg0", "--split-string",
    };

    private static readonly HashSet<string> s_longFlagOptions = new(StringComparer.Ordinal)
    {
        "--foreground", "--preserve-status", "--verbose", "--help", "--version", "--login", "--shell", "--preserve-env",
        "--background", "--non-interactive", "--stdin", "--ignore-environment", "--null", "--no-run-if-empty",
        "--open-tty", "--exit", "--portability", "--append",
    };

    // Options with their values and, for timeout, the duration.
    private static int SkipWrapperArguments(IReadOnlyList<string> words, int index, string wrapper, List<int>? alternates)
    {
        var options = s_wrapperOptions.GetValueOrDefault(wrapper) ?? new WrapperOptions(string.Empty, string.Empty);
        var unknown = false;
        var i = index;
        while (i < words.Count && words[i].StartsWith('-') && words[i].Length > 1)
        {
            var option = words[i++];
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

        if (string.Equals(wrapper, "timeout", StringComparison.OrdinalIgnoreCase) && i < words.Count && char.IsAsciiDigit(words[i][0]))
        {
            i++;
        }

        return i;
    }

    private static bool IsScriptReader(string[] command)
    {
        var first = Array.FindIndex(command, w => !IsAssignment(w));
        if (first >= 0 && string.Equals(ProgramName(command[first]), "eval", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var program = FindProgram(command);
        return program < command.Length && s_scriptReaders.Contains(ProgramName(command[program]));
    }

    // A shell that reads its commands from stdin: no script operand and no -c / -Command / cmd /c.
    private static bool IsStdinShell(string[] command)
    {
        var program = FindProgram(command);
        if (program >= command.Length || !s_stdinShells.Contains(ProgramName(command[program])))
        {
            return false;
        }

        return !command.Skip(program + 1).Any(a =>
            !a.StartsWith('-') && !a.StartsWith('/')
            || a.Equals("-c", StringComparison.OrdinalIgnoreCase) || a.Equals("-command", StringComparison.OrdinalIgnoreCase)
            || a.Equals("/c", StringComparison.OrdinalIgnoreCase) || a.Equals("/k", StringComparison.OrdinalIgnoreCase)
            || (a.Length > 1 && a[0] == '-' && a[1] != '-' && a.Contains('c', StringComparison.Ordinal)));
    }

    // What a pipeline stage feeds a shell that reads stdin, as one command line. echo and Write-Output are read (echo's
    // own leading -n/-e/-E are dropped, every later word stays); printf cannot be evaluated, so it fails closed.
    private static string? StagePayload(string[] stage)
    {
        var program = FindProgram(stage);
        if (program >= stage.Length)
        {
            return null;
        }

        var name = ProgramName(stage[program]);
        if (string.Equals(name, "printf", StringComparison.OrdinalIgnoreCase))
        {
            throw new ShellUncheckableException("the guard cannot check a script piped into a shell");
        }

        if (!s_payloadWriters.Contains(name))
        {
            return null;
        }

        var words = stage.Skip(program + 1);
        if (string.Equals(name, "echo", StringComparison.OrdinalIgnoreCase))
        {
            words = words.SkipWhile(w => w.Length > 1 && w[0] == '-' && w.Skip(1).All(c => c is 'n' or 'e' or 'E'));
        }

        return string.Join(' ', words);
    }

    // env -S "cmd args": the argument is split into the wrapped command. Options are read per letter; an option the
    // tables do not know fails closed.
    private static string? EnvSplitString(string[] command, int first)
    {
        if (first < 0 || !string.Equals(ProgramName(command[first]), "env", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var options = s_wrapperOptions["env"];
        for (var i = first + 1; i < command.Length && command[i].StartsWith('-') && command[i].Length > 1; i++)
        {
            var option = command[i];
            if (option.StartsWith("--", StringComparison.Ordinal))
            {
                if (option.StartsWith("--split-string=", StringComparison.Ordinal))
                {
                    return option["--split-string=".Length..];
                }

                if (option == "--split-string")
                {
                    return i + 1 < command.Length ? command[i + 1] : null;
                }

                CheckKnownLongEnvOption(option);
                i += s_longValueOptions.Contains(option) ? 1 : 0;
                continue;
            }

            for (var k = 1; k < option.Length; k++)
            {
                var letter = option[k];
                if (letter == 'S')
                {
                    return k < option.Length - 1 ? option[(k + 1)..] : i + 1 < command.Length ? command[i + 1] : null;
                }

                if (options.ValueLetters.Contains(letter, StringComparison.Ordinal))
                {
                    i += k == option.Length - 1 ? 1 : 0;
                    break;
                }

                if (!options.FlagLetters.Contains(letter, StringComparison.Ordinal))
                {
                    throw new ShellUncheckableException("the guard does not know this env option");
                }
            }
        }

        return null;
    }

    private static void CheckKnownLongEnvOption(string option)
    {
        if (!option.Contains('=', StringComparison.Ordinal) && !s_longValueOptions.Contains(option) && !s_longFlagOptions.Contains(option))
        {
            throw new ShellUncheckableException("the guard does not know this env option");
        }
    }

    private static void ExpandNested(string[] command, List<IReadOnlyList<string>> commands, int depth)
    {
        string? nested = null;
        var first = Array.FindIndex(command, w => !IsAssignment(w));
        if (first >= 0 && string.Equals(ProgramName(command[first]), "eval", StringComparison.OrdinalIgnoreCase))
        {
            nested = JoinRest(command, first + 1);
        }

        nested ??= EnvSplitString(command, first);

        var program = FindProgram(command);
        if (nested is null && program < command.Length)
        {
            nested = NestedScript(command, program);
        }

        if (!string.IsNullOrWhiteSpace(nested))
        {
            new Scanner(nested, commands, depth).ScanCommands(untilCloseParen: false);
        }
    }

    private static string? NestedScript(string[] command, int program)
    {
        var name = ProgramName(command[program]);
        if (s_posixShells.Contains(name))
        {
            // "-c", "-lc", "-ic": a short-option cluster containing 'c'; the next word is the script.
            var flag = Array.FindIndex(command, program + 1, w => w.Length > 1 && w[0] == '-' && w[1] != '-' && w.Contains('c', StringComparison.Ordinal));
            return flag >= 0 && flag + 1 < command.Length ? command[flag + 1] : null;
        }

        if (s_powerShells.Contains(name))
        {
            var flag = Array.FindIndex(command, program + 1, w => w.Equals("-c", StringComparison.OrdinalIgnoreCase) || w.Equals("-command", StringComparison.OrdinalIgnoreCase));
            return flag >= 0 ? JoinRest(command, flag + 1) : null;
        }

        if (string.Equals(name, "cmd", StringComparison.OrdinalIgnoreCase))
        {
            var flag = Array.FindIndex(command, program + 1, w => w.Equals("/c", StringComparison.OrdinalIgnoreCase) || w.Equals("/k", StringComparison.OrdinalIgnoreCase));
            return flag >= 0 ? JoinRest(command, flag + 1) : null;
        }

        return null;
    }

    // A single word is already the script ("pwsh -Command 'git ...'"); several words are an unquoted command tail.
    private static string JoinRest(string[] command, int start) =>
        command.Length - start == 1
            ? command[start]
            : string.Join(' ', command.Skip(start).Select(QuoteForRejoin));

    private static string QuoteForRejoin(string word) =>
        word.Any(char.IsWhiteSpace) || word.Contains('"', StringComparison.Ordinal)
            ? "\"" + word.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : word;

    /// <summary>One pass over the text; nested scanners share the output list and continue at their own position.</summary>
    private sealed class Scanner(string text, List<IReadOnlyList<string>> commands, int depth)
    {
        private readonly List<string> _words = [];
        private readonly StringBuilder _word = new();
        private readonly List<Heredoc> _heredocs = [];
        private readonly List<int> _hereStringAt = [];
        private readonly List<string[]> _stages = [];
        private readonly HashSet<int> _readerPipelines = [];
        private bool _inWord;
        private int _pipelineId;
        private int _arithmeticParens;

        public int Position { get; private set; }

        /// <summary>Inside <c>$(( ... ))</c>: <c>&lt;&lt;</c> is a shift, not a heredoc.</summary>
        public bool InArithmetic { get; init; }

        public void ScanCommands(bool untilCloseParen)
        {
            CheckDepth();
            var parens = 0;
            while (Position < text.Length)
            {
                var c = text[Position];
                switch (c)
                {
                    case '\'':
                        ReadSingleQuoted();
                        break;
                    case '"':
                        _inWord = true;
                        Position++;
                        ReadDoubleQuoted();
                        break;
                    case '\\':
                        ReadBackslash();
                        break;
                    case ' ' or '\t' or '\r':
                        FlushWord();
                        Position++;
                        break;
                    case '\n':
                        EndCommand(pipeNext: false);
                        Position++;
                        SkipHeredocBodies();
                        break;
                    case ';':
                        EndCommand(pipeNext: false);
                        Position++;
                        break;
                    case '|':
                        var doublePipe = Peek(1) == '|';
                        Position += doublePipe ? 2 : 1;
                        EndCommand(pipeNext: !doublePipe);
                        break;
                    case '&' when Peek(1) == '>':
                        Position++;
                        ReadRedirect();
                        break;
                    case '&':
                        EndCommand(pipeNext: false);
                        Position++;
                        break;
                    case '(' when _arithmeticParens > 0 || (_words.Count == 0 && !_inWord && Peek(1) == '('):
                        // "(( ... ))": arithmetic, not a subshell.
                        _arithmeticParens++;
                        Position++;
                        break;
                    case ')' when _arithmeticParens > 0:
                        _arithmeticParens--;
                        Position++;
                        break;
                    case '(':
                        EndCommand(pipeNext: false);
                        Position++;
                        parens++;
                        break;
                    case ')':
                        EndCommand(pipeNext: false);
                        Position++;
                        if (parens > 0)
                        {
                            parens--;
                        }
                        else if (untilCloseParen)
                        {
                            return;
                        }

                        break;
                    case '$' when Peek(1) == '(':
                        ReadSubstitution();
                        break;
                    case '`':
                        ReadBackticks();
                        break;
                    case '<' when Peek(1) == '<' && Peek(2) == '<':
                        // Here-string: its word is data fed to the command (see EndCommand).
                        FlushWord();
                        _hereStringAt.Add(_words.Count);
                        Position += 3;
                        break;
                    case '<' when Peek(1) == '<' && IsShift():
                        _word.Append("<<");
                        _inWord = true;
                        Position += 2;
                        break;
                    case '<' when Peek(1) == '<':
                        ReadHeredocStart();
                        break;
                    case '>':
                        ReadRedirect();
                        break;
                    default:
                        _word.Append(c);
                        _inWord = true;
                        Position++;
                        break;
                }
            }

            EndCommand(pipeNext: false);
        }

        private char Peek(int offset) => Position + offset < text.Length ? text[Position + offset] : '\0';

        private void CheckDepth()
        {
            if (depth > MaxNesting)
            {
                throw new ShellUncheckableException("the command is nested too deeply for the guard to check");
            }
        }

        // "<<" is a shift in $(( )), (( )) and as an argument of let.
        private bool IsShift()
        {
            if (InArithmetic || _arithmeticParens > 0)
            {
                return true;
            }

            var program = FindProgram(_words);
            return program < _words.Count && string.Equals(ProgramName(_words[program]), "let", StringComparison.Ordinal);
        }

        private void FlushWord()
        {
            if (_inWord)
            {
                _words.Add(_word.ToString());
                _word.Clear();
                _inWord = false;
            }
        }

        private void EndCommand(bool pipeNext)
        {
            FlushWord();
            var hereStrings = TakeHereStrings();
            if (_words.Count == 0)
            {
                return;
            }

            var command = _words.ToArray();
            _words.Clear();
            var source = _stages.Count > 0 ? _stages[^1] : null;
            commands.Add(command);
            ExpandNested(command, commands, depth + 1);
            AddAlternatePrograms(command);
            if (source is not null)
            {
                AddXargsCommand(command, source);
            }

            if (IsScriptReader(command))
            {
                _readerPipelines.Add(_pipelineId);
                hereStrings.ForEach(ScanLine);
            }

            // A shell reading stdin runs what earlier echo/printf stages of the pipeline wrote.
            if (IsStdinShell(command))
            {
                _stages.Select(StagePayload).OfType<string>().ToList().ForEach(ScanLine);
            }

            _stages.Add(command);
            if (!pipeNext)
            {
                _stages.Clear();
                _pipelineId++;
            }
        }

        private void ScanLine(string line) => new Scanner(line, commands, depth + 1).ScanCommands(untilCloseParen: false);

        // The words after "<<<" are data for the command; take them out of its arguments.
        private List<string> TakeHereStrings()
        {
            var values = new List<string>();
            foreach (var index in _hereStringAt.OrderDescending())
            {
                if (index < _words.Count)
                {
                    values.Add(_words[index]);
                    _words.RemoveAt(index);
                }
            }

            _hereStringAt.Clear();
            return values;
        }

        // "sudo --zz 3 git ...": the unknown option may take 3 as its value, so "git ..." is checked as a command too.
        private void AddAlternatePrograms(string[] command)
        {
            var alternates = new List<int>();
            FindProgram(command, alternates);
            foreach (var alternate in alternates)
            {
                commands.Add(command[alternate..]);
            }
        }

        // "x a b | xargs rm": rm runs on the words x produced, so check "rm a b" as well.
        private void AddXargsCommand(string[] command, string[] source)
        {
            if (!string.Equals(ProgramName(command[0]), "xargs", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var program = FindProgram(command);
            if (program < command.Length)
            {
                commands.Add([.. command.Skip(program), .. source.Skip(FindProgram(source) + 1)]);
            }
        }

        private void ReadSingleQuoted()
        {
            _inWord = true;
            var close = text.IndexOf('\'', Position + 1);
            var end = close < 0 ? text.Length : close;
            _word.Append(text, Position + 1, end - Position - 1);
            Position = Math.Min(end + 1, text.Length);
        }

        // Position is just after the opening quote; leaves it after the closing one.
        private void ReadDoubleQuoted()
        {
            while (Position < text.Length)
            {
                var c = text[Position];
                if (c == '"')
                {
                    Position++;
                    return;
                }

                if (c == '\\' && Peek(1) is '"' or '\\' or '$' or '`')
                {
                    _word.Append(text[Position + 1]);
                    Position += 2;
                }
                else if (c == '$' && Peek(1) == '(')
                {
                    ReadSubstitution();
                }
                else if (c == '`')
                {
                    ReadBackticks();
                }
                else
                {
                    _word.Append(c);
                    Position++;
                }
            }
        }

        private void ReadSubstitution()
        {
            var nested = new Scanner(text, commands, depth + 1) { Position = Position + 2, InArithmetic = Peek(2) == '(' };
            nested.ScanCommands(untilCloseParen: true);
            Position = nested.Position;
            _inWord = true;
        }

        private void ReadBackticks()
        {
            var end = Position + 1;
            var body = new StringBuilder();
            for (; end < text.Length && text[end] != '`'; end++)
            {
                if (text[end] == '\\' && end + 1 < text.Length && text[end + 1] == '`')
                {
                    end++;
                }

                body.Append(text[end]);
            }

            new Scanner(body.ToString(), commands, depth + 1).ScanCommands(untilCloseParen: false);
            Position = Math.Min(end + 1, text.Length);
            _inWord = true;
        }

        // Outside quotes a backslash escapes only characters that matter to the scanner; before anything else it is a
        // path separator (Windows paths such as ..\global.json must survive).
        private void ReadBackslash()
        {
            var next = Peek(1);
            if (next == '\n')
            {
                Position += 2;
            }
            else if (next == '\r' && Peek(2) == '\n')
            {
                Position += 3;
            }
            else if (next != '\0' && " \t'\"\\;&|<>()$`".Contains(next, StringComparison.Ordinal))
            {
                _word.Append(next);
                _inWord = true;
                Position += 2;
            }
            else
            {
                _word.Append('\\');
                _inWord = true;
                Position++;
            }
        }

        // Position is on '>' (or just after the '&' of "&>").
        private void ReadRedirect()
        {
            // "2>" is a file-descriptor prefix, not a word.
            if (_inWord && _word.Length > 0 && _word.ToString().All(char.IsAsciiDigit))
            {
                _word.Clear();
                _inWord = false;
            }

            FlushWord();
            Position++;
            var append = Peek(0) == '>';
            Position += append ? 1 : 0;
            if (Peek(0) == '|')
            {
                Position++;
            }
            else if (Peek(0) == '&')
            {
                if (char.IsAsciiDigit(Peek(1)) || Peek(1) == '-')
                {
                    // "2>&1": a descriptor duplication, no file involved.
                    Position++;
                    while (char.IsAsciiDigit(Peek(0)) || Peek(0) == '-')
                    {
                        Position++;
                    }

                    return;
                }

                Position++;
            }

            _words.Add(append ? ">>" : ">");
        }

        // "<<WORD", "<<'WORD'", "<<\"WORD\"", "<<-WORD": remember the delimiter; the body starts at the next line.
        private void ReadHeredocStart()
        {
            FlushWord();
            Position += 2;
            var stripTabs = Peek(0) == '-';
            Position += stripTabs ? 1 : 0;
            while (Peek(0) is ' ' or '\t')
            {
                Position++;
            }

            var delimiter = new StringBuilder();
            var quoted = false;
            while (Position < text.Length && !s_wordEnd.Contains(text[Position]))
            {
                if (text[Position] is '\'' or '"')
                {
                    quoted = true;
                    var quote = text[Position++];
                    while (Position < text.Length && text[Position] != quote)
                    {
                        delimiter.Append(text[Position++]);
                    }
                }
                else if (text[Position] != '\\')
                {
                    delimiter.Append(text[Position]);
                }
                else
                {
                    quoted = true;
                }

                Position++;
            }

            // Whether a shell reads the body is known once the pipeline has ended (EndCommand fills _readerPipelines).
            _heredocs.Add(new Heredoc(delimiter.ToString(), stripTabs, Expands: !quoted, _pipelineId));
        }

        // The body is data, except where a shell runs it or the delimiter is unquoted (then only its substitutions run).
        private void SkipHeredocBodies()
        {
            foreach (var heredoc in _heredocs)
            {
                var body = new StringBuilder();
                while (Position < text.Length)
                {
                    var lineEnd = text.IndexOf('\n', Position);
                    var line = lineEnd < 0 ? text[Position..] : text[Position..lineEnd];
                    Position = lineEnd < 0 ? text.Length : lineEnd + 1;
                    line = line.TrimEnd('\r');
                    if ((heredoc.StripTabs ? line.TrimStart('\t') : line) == heredoc.Delimiter)
                    {
                        break;
                    }

                    body.Append(line).Append('\n');
                }

                var nested = new Scanner(body.ToString(), commands, depth + 1);
                if (_readerPipelines.Contains(heredoc.Pipeline))
                {
                    nested.ScanCommands(untilCloseParen: false);
                }
                else if (heredoc.Expands)
                {
                    nested.ScanSubstitutions();
                }
            }

            _heredocs.Clear();
        }

        // Only $(...) and backticks of text that is otherwise data.
        private void ScanSubstitutions()
        {
            CheckDepth();
            while (Position < text.Length)
            {
                if (text[Position] == '\\')
                {
                    Position += 2;
                }
                else if (text[Position] == '$' && Peek(1) == '(')
                {
                    ReadSubstitution();
                }
                else if (text[Position] == '`')
                {
                    ReadBackticks();
                }
                else
                {
                    Position++;
                }
            }
        }

        private readonly record struct Heredoc(string Delimiter, bool StripTabs, bool Expands, int Pipeline);
    }
}

// Control flow only: the guard turns it into a deny (a command it cannot check must not pass).
#pragma warning disable CA1064, CA1032 // Internal on purpose, one fixed message; never leaves the guard.
internal sealed class ShellUncheckableException : Exception
{
    public ShellUncheckableException(string reason)
        : base(reason)
    {
    }
}
#pragma warning restore CA1064
