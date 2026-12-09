using System.Buffers;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Splits a shell command line (bash, PowerShell or cmd flavoured) into simple commands of words. It is a
/// deliberately small scanner, not a shell: quotes (also <c>$'...'</c> with its escapes decoded), a few backslash
/// escapes, command separators, redirections (<c>&gt; &gt;&gt; &gt;| &amp;&gt; &gt;&amp;file</c>), heredocs (bodies are
/// data unless a shell reads them, ShellHeredocs.cs), command substitution (<c>$(...)</c> and backticks become commands
/// of their own), and the command lines run from strings (ShellNestedScripts.cs) or by wrappers (ShellWrappers.cs).
/// Unquoted braces expand as in bash (ShellBraces.cs). A <c>{</c> or <c>}</c> that is not a group of its word is read
/// both ways: bash keeps it literal, PowerShell ends a command there (script blocks); both readings are emitted
/// (ShellWords.cs). <c>x | xargs y</c> also yields <c>y</c> with the words of <c>x</c>. A quoted <c>&gt;</c> word is
/// indistinguishable from a redirection (a harmless over-approximation).
/// </summary>
internal static partial class ShellTokenizer
{
    private const int MaxNesting = 16;

    private static readonly SearchValues<char> s_nameChars =
        SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly SearchValues<char> s_wordEnd = SearchValues.Create(" \t\r\n;|&<>()");

    // xargs splits its input into arguments at these.
    private static readonly char[] s_blanks = [' ', '\t', '\n', '\r'];

    // Words after which "((" opens arithmetic rather than two subshells.
    private static readonly HashSet<string> s_compoundKeywords = new(StringComparer.Ordinal)
    {
        "if", "elif", "while", "until", "then", "do", "else", "!", "{", "time",
    };

    // let / declare -i / typeset -i / local -i as the program: the values may be arithmetic.
    private static readonly HashSet<string> s_integerDeclarers = new(StringComparer.Ordinal) { "let", "declare", "typeset", "local" };

    /// <summary>
    /// The simple commands of <paramref name="commandLine"/>, the words left as typed past the brace cap, and the stage
    /// a pipe feeds each piped command from.
    /// </summary>
    public static ShellCommandLine SplitCommands(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var commands = new List<IReadOnlyList<string>>();
        var overCapWords = new HashSet<string>(StringComparer.Ordinal);
        var producers = NewProducers();
        new Scanner(commandLine, commands, overCapWords, producers, 0).ScanCommands(untilCloseParen: false);
        return new ShellCommandLine(commands, overCapWords, producers);
    }

    /// <summary>Whether xargs is a word of the wrapper chain in front of the program ("sudo xargs rm", "X=1 xargs rm").</summary>
    public static bool RunsThroughXargs(IReadOnlyList<string> words, int program)
    {
        ArgumentNullException.ThrowIfNull(words);
        return words.Take(program).Any(w => ProgramName(w).Equals("xargs", StringComparison.OrdinalIgnoreCase));
    }

    // Keyed by the command array itself: equal word lists from different places are different commands.
    private static Dictionary<IReadOnlyList<string>, IReadOnlyList<string>> NewProducers() => new(ReferenceEqualityComparer.Instance);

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
    /// One pass over the text; nested scanners share the output (commands and over-cap words) and continue at their own
    /// position.
    /// </summary>
    private sealed partial class Scanner(
        string text,
        List<IReadOnlyList<string>> commands,
        HashSet<string> overCapWords,
        Dictionary<IReadOnlyList<string>, IReadOnlyList<string>> producers,
        int depth)
    {
        private readonly List<string> _words = [];
        private readonly StringBuilder _word = new();
        private readonly List<Heredoc> _heredocs = [];
        private readonly List<int> _hereStringAt = [];
        private readonly List<string[]> _stages = [];
        private readonly HashSet<int> _readerPipelines = [];

        // Where the current word has an unquoted "{", "}" or ",": only those take part in brace expansion.
        private readonly List<int> _activeAt = [];

        // The joined (bash) reading of the current simple command: its words without the script-block splits.
        private readonly List<string> _joined = [];
        private readonly List<int> _joinedHereStringAt = [];

        private bool _inWord;
        private bool _hereStringWord;
        private bool _pipedInto;
        private int _pipelineId;
        private int _heredocsInPipeline;
        private int _arithmeticParens;
        private int _arithmeticBrackets;

        // Facts about the words of the current command (of the split reading) so far, kept as they are added.
        private bool _onlyKeywords = true;
        private bool _onlyAssignments = true;
        private bool _beforeProgram = true;
        private bool _integerDeclarer;

        // The same for the joined reading: whether a brace split happened inside it, whether it has a word other than a
        // reserved word, whether it is all assignments, and whether a pipe feeds it.
        private bool _braceSplit;
        private bool _joinedHasProgram;
        private bool _joinedOnlyAssignments = true;
        private bool _joinedPipedInto;

        public int Position { get; private set; }

        /// <summary>Inside <c>$(( ... ))</c>: <c>&lt;&lt;</c> is a shift, not a heredoc.</summary>
        public bool InArithmetic { get; init; }

        /// <summary>
        /// Whether heredoc / herestring receivers and pipes into a shell are detected. Off for the extra scans that look
        /// for a reader behind <c>eval</c> / <c>env -S</c> / <c>sh -c</c> (the main scan checks those lines in full).
        /// </summary>
        public bool ReaderChecks { get; init; } = true;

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
                    case '(' when _arithmeticParens > 0 || (!_inWord && Peek(1) == '(' && _onlyKeywords):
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
                        // Here-string: its word is data fed to the command (see EmitCommand), in either reading. bash does
                        // not brace-expand it; a script reading it does (ShellWords.cs FlushWord).
                        FlushWord();
                        _hereStringAt.Add(_words.Count);
                        _joinedHereStringAt.Add(_joined.Count);
                        _hereStringWord = true;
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
                        if (c is '{' or '}' or ',')
                        {
                            _activeAt.Add(_word.Length);
                        }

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
            GuardDeadline.Check();
            if (depth > MaxNesting)
            {
                throw new ShellUncheckableException("the command is nested too deeply for the guard to check");
            }
        }

        // "<<" is a shift in $(( )), (( )), $[ ] and in the arguments of let and declare -i / typeset -i as the program
        // (bash may read a heredoc there; taking it as a shift scans the following lines, which is the safe side, so any
        // let, declare, typeset or local program counts; as an argument, "cat local <<'EOF'", it is a heredoc).
        private bool IsShift() => InArithmetic || _arithmeticParens > 0 || _arithmeticBrackets > 0 || _integerDeclarer;

        // A real separator (; & | newline ( ) or the end) ends the simple command: the split reading's last piece and,
        // where a brace split happened inside the command, the joined reading are emitted (the joined one is the stage a
        // pipe feeds on). FlushWord and the brace handling of words: ShellWords.cs.
        private void EndCommand(bool pipeNext)
        {
            FlushWord();
            _hereStringWord = false;
            ResetPieceFacts();
            var emitted = EmitCommand(_words, _hereStringAt, _pipedInto, stage: !_braceSplit);
            if (_braceSplit)
            {
                emitted |= EmitCommand(_joined, _joinedHereStringAt, _joinedPipedInto, stage: true);
            }

            _joined.Clear();
            _joinedHereStringAt.Clear();
            (_braceSplit, _joinedHasProgram, _joinedOnlyAssignments) = (false, false, true);
            if (!emitted)
            {
                // "( ... ) | sh": the next command is fed by a pipe whose producer is not a simple command.
                _pipedInto |= pipeNext;
            }
            else
            {
                _pipedInto = pipeNext;
                if (!pipeNext)
                {
                    _stages.Clear();
                    _pipelineId++;
                    _heredocsInPipeline = 0;
                }
            }

            _joinedPipedInto = _pipedInto;
        }

        // A brace PowerShell reads as a script block ends a command of the split reading only: the pipeline goes on, and
        // what follows is not fed by the pipe.
        private void SplitCommand()
        {
            ResetPieceFacts();
            if (EmitCommand(_words, _hereStringAt, _pipedInto, stage: false))
            {
                _pipedInto = false;
            }
        }

        private void ResetPieceFacts() => (_onlyKeywords, _onlyAssignments, _beforeProgram, _integerDeclarer) = (true, true, true, false);

        // One command of either reading, with what it runs from strings, alternate program starts, the xargs command it
        // builds, and the scripts it reads (heredocs, here-strings, a pipe into a shell). False when it has no words.
        private bool EmitCommand(List<string> words, List<int> hereStringAt, bool pipedInto, bool stage)
        {
            var hereStrings = TakeHereStrings(words, hereStringAt);
            if (words.Count == 0)
            {
                return false;
            }

            var command = words.ToArray();
            words.Clear();
            commands.Add(command);
            if (pipedInto)
            {
                // The stage the pipe feeds it from; none ("( ... ) | x") when that is not a simple command.
                producers[command] = _stages.Count > 0 ? _stages[^1] : [];
            }

            ExpandNested(command);
            AddAlternatePrograms(command);
            if (pipedInto && _stages.Count > 0)
            {
                AddXargsCommand(command, _stages[^1]);
            }

            if (ReaderChecks && (hereStrings.Count > 0 || _heredocsInPipeline > 0) && IsScriptReader(command, depth))
            {
                _readerPipelines.Add(_pipelineId);
                hereStrings.ForEach(ScanLine);
            }

            // A shell reading stdin runs what the earlier stages of the pipeline wrote: echo / Write-Output words are
            // checked, any other producer fails closed (see StagePayload).
            if (ReaderChecks && pipedInto && IsStdinShell(command, depth))
            {
                if (_stages.Count == 0)
                {
                    throw PipedScript();
                }

                _stages.Select(StagePayload).OfType<string>().ToList().ForEach(ScanLine);
            }

            if (stage)
            {
                _stages.Add(command);
            }

            return true;
        }

        private void ScanLine(string line) => Nested(line).ScanCommands(untilCloseParen: false);

        // A scanner for text nested in this one (a substitution, a heredoc body, a payload): one level deeper, same mode.
        private Scanner Nested(string line) => new(line, commands, overCapWords, producers, depth + 1) { ReaderChecks = ReaderChecks };

        // The words after "<<<" are data for the command; take them out of its arguments.
        private static List<string> TakeHereStrings(List<string> words, List<int> hereStringAt)
        {
            var values = new List<string>();
            if (hereStringAt.Count == 0)
            {
                return values;
            }

            var taken = hereStringAt.ToHashSet();
            var kept = new List<string>(words.Count);
            for (var i = 0; i < words.Count; i++)
            {
                (taken.Contains(i) ? values : kept).Add(words[i]);
            }

            words.Clear();
            words.AddRange(kept);
            hereStringAt.Clear();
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
                ExpandNested(alternative);
            }
        }

        // "x a b | xargs rm": rm runs on the words x produced, split at blanks as xargs does ("echo 'a b' | xargs rm"
        // removes a and b), so check "rm a b" as well. A piece of an over-cap word is over-cap too. xargs may stand
        // anywhere in the wrapper chain ("sudo xargs rm"); as an option value ("sudo -u xargs rm") it matches too much,
        // the safe side.
        private void AddXargsCommand(string[] command, string[] source)
        {
            var program = FindProgram(command);
            if (program >= command.Length || !RunsThroughXargs(command, program))
            {
                return;
            }

            var input = new List<string>();
            foreach (var word in source.Skip(FindProgram(source) + 1))
            {
                var pieces = word.Split(s_blanks, StringSplitOptions.RemoveEmptyEntries);
                if (overCapWords.Contains(word))
                {
                    overCapWords.UnionWith(pieces);
                }

                input.AddRange(pieces);
            }

            string[] synthesized = [.. command.Skip(program), .. input];
            commands.Add(synthesized);
            ExpandNested(synthesized);
        }

        private void ReadSubstitution()
        {
            var nested = new Scanner(text, commands, overCapWords, producers, depth + 1)
            {
                Position = Position + 2,
                InArithmetic = Peek(2) == '(',
                ReaderChecks = ReaderChecks,
            };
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

            Nested(body.ToString()).ScanCommands(untilCloseParen: false);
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

            // Both readings; a redirection is no word of the command, so the facts about its words stay.
            _words.Add(append ? ">>" : ">");
            _joined.Add(append ? ">>" : ">");
        }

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
#pragma warning restore CA1064, CA1032
