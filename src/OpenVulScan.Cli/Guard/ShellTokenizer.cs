using System.Buffers;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Splits a shell command line (bash, PowerShell or cmd flavoured) into simple commands of words. It is a
/// deliberately small scanner, not a shell: quotes (also <c>$'...'</c> with its escapes decoded), a few backslash
/// escapes, command separators, redirections (<c>&gt; &gt;&gt; &gt;| &amp;&gt; &gt;&amp;file</c>), heredocs (bodies are
/// data unless a shell reads them), command substitution (<c>$(...)</c> and backticks become commands of their own), and
/// the command lines run from strings (ShellNestedScripts.cs) or by wrappers (ShellWrappers.cs).
/// <c>x | xargs y</c> also yields <c>y</c> with the words of <c>x</c>. A quoted <c>&gt;</c> word is indistinguishable
/// from a redirection (a harmless over-approximation).
/// </summary>
internal static partial class ShellTokenizer
{
    private const int MaxNesting = 16;

    private static readonly SearchValues<char> s_nameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly SearchValues<char> s_wordEnd = SearchValues.Create(" \t\r\n;|&<>()");

    // Words after which "((" opens arithmetic rather than two subshells.
    private static readonly HashSet<string> s_compoundKeywords = new(StringComparer.Ordinal)
    {
        "if", "elif", "while", "until", "then", "do", "else", "!", "{", "time",
    };

    // declare -i / typeset -i / local -i: the values may be arithmetic.
    private static readonly HashSet<string> s_integerDeclarers = new(StringComparer.Ordinal) { "declare", "typeset", "local" };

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

    /// <summary>One pass over the text; nested scanners share the output list and continue at their own position.</summary>
    private sealed partial class Scanner(string text, List<IReadOnlyList<string>> commands, int depth)
    {
        private readonly List<string> _words = [];
        private readonly StringBuilder _word = new();
        private readonly List<Heredoc> _heredocs = [];
        private readonly List<int> _hereStringAt = [];
        private readonly List<string[]> _stages = [];
        private readonly HashSet<int> _readerPipelines = [];
        private bool _inWord;
        private bool _pipedInto;
        private int _pipelineId;
        private int _arithmeticParens;
        private int _arithmeticBrackets;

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
                    case '(' when _arithmeticParens > 0 || (!_inWord && Peek(1) == '(' && _words.All(s_compoundKeywords.Contains)):
                        // "(( ... ))", also after "if" / "while" / ...: arithmetic, not a subshell.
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
                    case '$' when Peek(1) == '\'':
                        Position++;
                        ReadAnsiCQuoted();
                        break;
                    case '$' when Peek(1) == '"':
                        // $"...": a translated string, otherwise double-quoted.
                        Position++;
                        break;
                    case '$' when Peek(1) == '[':
                        // $[ ... ]: the old arithmetic syntax.
                        _arithmeticBrackets++;
                        _word.Append("$[");
                        _inWord = true;
                        Position += 2;
                        break;
                    case ']' when _arithmeticBrackets > 0:
                        _arithmeticBrackets--;
                        _word.Append(']');
                        _inWord = true;
                        Position++;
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

        // "<<" is a shift in $(( )), (( )), $[ ] and in the arguments of let and declare -i / typeset -i (bash may read
        // a heredoc there; taking it as a shift scans the following lines, which is the safe side, so declare, typeset
        // and local always count).
        private bool IsShift()
        {
            if (InArithmetic || _arithmeticParens > 0 || _arithmeticBrackets > 0)
            {
                return true;
            }

            var program = FindProgram(_words);
            return program < _words.Count
                && (ProgramName(_words[program]) == "let" || s_integerDeclarers.Contains(ProgramName(_words[program])));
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
                // "( ... ) | sh": the next command is fed by a pipe whose producer is not a simple command.
                _pipedInto |= pipeNext;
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

            // A shell reading stdin runs what the earlier stages of the pipeline wrote: echo / Write-Output words are
            // checked, any other producer fails closed (see StagePayload).
            var pipedInto = _pipedInto;
            _pipedInto = pipeNext;
            if (pipedInto && IsStdinShell(command))
            {
                if (_stages.Count == 0)
                {
                    throw PipedScript();
                }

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
            if (_hereStringAt.Count == 0)
            {
                return values;
            }

            var taken = _hereStringAt.ToHashSet();
            var kept = new List<string>(_words.Count);
            for (var i = 0; i < _words.Count; i++)
            {
                (taken.Contains(i) ? values : kept).Add(_words[i]);
            }

            _words.Clear();
            _words.AddRange(kept);
            _hereStringAt.Clear();
            return values;
        }

        // "sudo --zz 3 git ...": the unknown option may take 3 as its value, so "git ..." is checked as a command too,
        // with what it runs from strings ("sudo --zz 3 bash -c '...'").
        private void AddAlternatePrograms(string[] command)
        {
            foreach (var alternate in AlternateStarts(command))
            {
                var alternative = command[alternate..];
                commands.Add(alternative);
                ExpandNested(alternative, commands, depth + 1);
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
                string[] synthesized = [.. command.Skip(program), .. source.Skip(FindProgram(source) + 1)];
                commands.Add(synthesized);
                ExpandNested(synthesized, commands, depth + 1);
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
