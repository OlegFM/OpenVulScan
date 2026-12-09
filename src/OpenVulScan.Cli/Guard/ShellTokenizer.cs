using System.Text;

namespace OpenVulScan;

/// <summary>
/// Splits a shell command line (bash, PowerShell or cmd flavoured) into simple commands of words. It is a
/// deliberately small scanner, not a shell: it understands quotes, a few backslash escapes, command separators and
/// <c>&gt;</c> / <c>&gt;&gt;</c> redirections, and it expands the string argument of <c>bash -c</c>, <c>pwsh -Command</c>
/// and <c>cmd /c</c>. A quoted <c>&gt;</c> word is indistinguishable from a redirection (a harmless over-approximation).
/// </summary>
internal static class ShellTokenizer
{
    private const int MaxNesting = 4;

    private static readonly System.Buffers.SearchValues<char> s_nameChars =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");

    private static readonly HashSet<string> s_wrappers = new(StringComparer.OrdinalIgnoreCase)
    {
        "env", "command", "exec", "time", "nohup", "sudo", "builtin",
    };

    private static readonly HashSet<string> s_posixShells = new(StringComparer.OrdinalIgnoreCase) { "sh", "bash", "zsh", "dash" };
    private static readonly HashSet<string> s_powerShells = new(StringComparer.OrdinalIgnoreCase) { "pwsh", "powershell" };

    public static IReadOnlyList<IReadOnlyList<string>> SplitCommands(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        var commands = new List<IReadOnlyList<string>>();
        Split(commandLine, commands, 0);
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
    /// Index of the program word: leading <c>NAME=value</c> assignments and wrappers (<c>env</c>, <c>sudo</c>, ...) with
    /// their options are skipped. Returns <c>words.Count</c> when there is no program.
    /// </summary>
    public static int FindProgram(IReadOnlyList<string> words)
    {
        ArgumentNullException.ThrowIfNull(words);
        var i = 0;
        while (i < words.Count)
        {
            if (IsAssignment(words[i]))
            {
                i++;
            }
            else if (s_wrappers.Contains(ProgramName(words[i])))
            {
                i++;
                while (i < words.Count && words[i].StartsWith('-'))
                {
                    i++;
                }
            }
            else
            {
                break;
            }
        }

        return i;
    }

    private static void Split(string text, List<IReadOnlyList<string>> commands, int depth)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        var inWord = false;

        void FlushWord()
        {
            if (inWord)
            {
                words.Add(word.ToString());
                word.Clear();
                inWord = false;
            }
        }

        void EndCommand()
        {
            FlushWord();
            if (words.Count == 0)
            {
                return;
            }

            var command = words.ToArray();
            words.Clear();
            commands.Add(command);
            if (depth < MaxNesting)
            {
                ExpandNested(command, commands, depth + 1);
            }
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            switch (c)
            {
                case '\'':
                    inWord = true;
                    var close = text.IndexOf('\'', i + 1);
                    var end = close < 0 ? text.Length : close;
                    word.Append(text, i + 1, end - i - 1);
                    i = end;
                    break;
                case '"':
                    inWord = true;
                    i = ReadDoubleQuoted(text, i + 1, word);
                    break;
                case '\\':
                    i = ReadBackslash(text, i, word, ref inWord);
                    break;
                case ' ' or '\t' or '\r':
                    FlushWord();
                    break;
                case '\n' or ';' or '|' or '&' or '(' or ')':
                    EndCommand();
                    break;
                case '>':
                    // "2>" is a file-descriptor prefix, not a word.
                    if (inWord && word.ToString().All(char.IsAsciiDigit))
                    {
                        word.Clear();
                        inWord = false;
                    }

                    FlushWord();
                    var append = i + 1 < text.Length && text[i + 1] == '>';
                    i += append ? 1 : 0;
                    if (i + 1 < text.Length && text[i + 1] == '&')
                    {
                        // "2>&1": a descriptor duplication, no file involved.
                        i++;
                        while (i + 1 < text.Length && (char.IsAsciiDigit(text[i + 1]) || text[i + 1] == '-'))
                        {
                            i++;
                        }

                        break;
                    }

                    words.Add(append ? ">>" : ">");
                    break;
                default:
                    word.Append(c);
                    inWord = true;
                    break;
            }
        }

        EndCommand();
    }

    private static int ReadDoubleQuoted(string text, int start, StringBuilder word)
    {
        var i = start;
        for (; i < text.Length && text[i] != '"'; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '"' or '\\')
            {
                i++;
            }

            word.Append(text[i]);
        }

        return i;
    }

    // Outside quotes a backslash escapes only characters that matter to the scanner; before anything else it is a
    // path separator (Windows paths such as ..\global.json must survive).
    private static int ReadBackslash(string text, int index, StringBuilder word, ref bool inWord)
    {
        if (index + 1 >= text.Length)
        {
            word.Append('\\');
            inWord = true;
            return index;
        }

        var next = text[index + 1];
        if (next == '\n')
        {
            return index + 1;
        }

        if (next == '\r' && index + 2 < text.Length && text[index + 2] == '\n')
        {
            return index + 2;
        }

        if (" \t'\"\\;&|<>()$".Contains(next, StringComparison.Ordinal))
        {
            word.Append(next);
            inWord = true;
            return index + 1;
        }

        word.Append('\\');
        inWord = true;
        return index;
    }

    private static void ExpandNested(string[] command, List<IReadOnlyList<string>> commands, int depth)
    {
        var program = FindProgram(command);
        if (program >= command.Length)
        {
            return;
        }

        var name = ProgramName(command[program]);
        string? nested = null;
        if (s_posixShells.Contains(name))
        {
            // "-c", "-lc", "-ic": a short-option cluster containing 'c'; the next word is the script.
            var flag = Array.FindIndex(command, program + 1, w => w.Length > 1 && w[0] == '-' && w[1] != '-' && w.Contains('c', StringComparison.Ordinal));
            nested = flag >= 0 && flag + 1 < command.Length ? command[flag + 1] : null;
        }
        else if (s_powerShells.Contains(name))
        {
            var flag = Array.FindIndex(command, program + 1, w => w.Equals("-c", StringComparison.OrdinalIgnoreCase) || w.Equals("-command", StringComparison.OrdinalIgnoreCase));
            nested = flag >= 0 ? JoinRest(command, flag + 1) : null;
        }
        else if (string.Equals(name, "cmd", StringComparison.OrdinalIgnoreCase))
        {
            var flag = Array.FindIndex(command, program + 1, w => w.Equals("/c", StringComparison.OrdinalIgnoreCase) || w.Equals("/k", StringComparison.OrdinalIgnoreCase));
            nested = flag >= 0 ? JoinRest(command, flag + 1) : null;
        }

        if (!string.IsNullOrWhiteSpace(nested))
        {
            Split(nested, commands, depth);
        }
    }

    // A single word is already the script ("pwsh -Command 'git ...'"); several words are an unquoted command tail.
    private static string JoinRest(string[] command, int start) =>
        command.Length - start == 1
            ? command[start]
            : string.Join(' ', command.Skip(start).Select(w => w.Any(char.IsWhiteSpace) ? $"\"{w}\"" : w));
}
