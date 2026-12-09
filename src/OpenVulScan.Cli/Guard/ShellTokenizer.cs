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
    private const int MaxNesting = 4;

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
    public static int FindProgram(IReadOnlyList<string> words)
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
                i = SkipWrapperArguments(words, i + 1, name);
            }
            else
            {
                break;
            }
        }

        return i;
    }

    // One-letter options of each wrapper that take the next word as their value; long options take it unless glued with '='.
    private static readonly Dictionary<string, string> s_wrapperValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sudo"] = "ughpCDRTU",
        ["timeout"] = "sk",
        ["nice"] = "n",
        ["xargs"] = "nILPsEd",
        ["env"] = "uCS",
    };

    private static readonly HashSet<string> s_longValueOptions = new(StringComparer.Ordinal)
    {
        "--user", "--group", "--host", "--signal", "--kill-after", "--adjustment", "--unset", "--chdir",
    };

    // Options with their values and, for timeout, the duration.
    private static int SkipWrapperArguments(IReadOnlyList<string> words, int index, string wrapper)
    {
        var valueOptions = s_wrapperValueOptions.GetValueOrDefault(wrapper, string.Empty);
        var i = index;
        while (i < words.Count && words[i].StartsWith('-'))
        {
            var option = words[i++];
            var takesValue = option.Length == 2 && option[1] != '-'
                ? valueOptions.Contains(option[1], StringComparison.Ordinal)
                : s_longValueOptions.Contains(option);
            if (takesValue && i < words.Count)
            {
                i++;
            }
        }

        if (string.Equals(wrapper, "timeout", StringComparison.OrdinalIgnoreCase) && i < words.Count && char.IsAsciiDigit(words[i][0]))
        {
            i++;
        }

        return i;
    }

    private static void ExpandNested(string[] command, List<IReadOnlyList<string>> commands, int depth)
    {
        string? nested = null;
        var first = Array.FindIndex(command, w => !IsAssignment(w));
        if (first >= 0 && string.Equals(ProgramName(command[first]), "eval", StringComparison.OrdinalIgnoreCase))
        {
            nested = JoinRest(command, first + 1);
        }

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
            : string.Join(' ', command.Skip(start).Select(w => w.Any(char.IsWhiteSpace) ? $"\"{w}\"" : w));

    /// <summary>One pass over the text; nested scanners share the output list and continue at their own position.</summary>
    private sealed class Scanner(string text, List<IReadOnlyList<string>> commands, int depth)
    {
        private readonly List<string> _words = [];
        private readonly StringBuilder _word = new();
        private readonly List<Heredoc> _heredocs = [];
        private bool _inWord;
        private string[]? _pipeSource;

        public int Position { get; private set; }

        public void ScanCommands(bool untilCloseParen)
        {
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
                    case '<' when Peek(1) == '<' && Peek(2) != '<':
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
            if (_words.Count == 0)
            {
                return;
            }

            var command = _words.ToArray();
            _words.Clear();
            var source = _pipeSource;
            _pipeSource = pipeNext ? command : null;
            commands.Add(command);
            if (depth < MaxNesting)
            {
                ExpandNested(command, commands, depth + 1);
            }

            if (source is not null)
            {
                AddXargsCommand(command, source);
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
            var nested = new Scanner(text, commands, depth) { Position = Position + 2 };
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

            new Scanner(body.ToString(), commands, depth).ScanCommands(untilCloseParen: false);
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

            // A shell reading the body runs it; with an unquoted delimiter the shell expands $(...) and backticks in it.
            var program = FindProgram(_words);
            var isScript = program < _words.Count && s_scriptReaders.Contains(ProgramName(_words[program]));
            _heredocs.Add(new Heredoc(delimiter.ToString(), stripTabs, Expands: !quoted, isScript));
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

                var nested = new Scanner(body.ToString(), commands, depth);
                if (heredoc.IsScript)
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

        private readonly record struct Heredoc(string Delimiter, bool StripTabs, bool Expands, bool IsScript);
    }
}
