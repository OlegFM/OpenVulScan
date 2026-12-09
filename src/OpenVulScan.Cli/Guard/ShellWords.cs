namespace OpenVulScan;

/// <summary>
/// How the scanner finishes a word: unquoted braces expand as in bash (before the program is looked for), and a
/// standalone <c>{</c> or <c>}</c> separates commands (bash groups, PowerShell script blocks). A word past the brace cap
/// stays as typed where that is safe.
/// </summary>
internal static partial class ShellTokenizer
{
    // A word past the brace cap stays as typed. That is safe only for data: not up to and including the program
    // (assignments, wrappers, the program itself), not option-like (it may expand to "-n"), and not in a command that
    // runs a string of its own (sh -c, eval, env -S).
    private static void CheckOverCapWords(string[] command, HashSet<string> overCap)
    {
        var candidates = ProgramCandidates(command);
        var last = candidates.Count == 0 ? command.Length : candidates.Max();
        for (var i = 0; i < command.Length; i++)
        {
            var word = command[i];
            if (overCap.Contains(word)
                && (i <= last || word.StartsWith('-') || word.Contains("{-", StringComparison.Ordinal) || word.Contains(",-", StringComparison.Ordinal)))
            {
                throw TooManyAlternatives();
            }
        }

        if (NestedLines(command).Count > 0)
        {
            throw TooManyAlternatives();
        }
    }

    private static ShellUncheckableException TooManyAlternatives() =>
        new("the guard could not check a brace expansion with this many alternatives");

    private sealed partial class Scanner
    {
        private void FlushWord()
        {
            if (!_inWord)
            {
                return;
            }

            GuardDeadline.Check();
            var word = _word.ToString();
            _word.Clear();
            _inWord = false;
            if (!_activeAt.Exists(i => word[i] is '{' or '}'))
            {
                _activeAt.Clear();
                AddWord(word);
                return;
            }

            var active = new bool[word.Length];
            _activeAt.ForEach(i => active[i] = true);
            _activeAt.Clear();
            AddBraceWord(word, active);
        }

        // A standalone unquoted "{" or "}", or one glued to the front or back of a word without forming a group with it
        // ("{Remove-Item", "global.json}"), separates commands: bash groups and PowerShell script blocks. The rest of
        // the word brace-expands.
        private void AddBraceWord(string word, bool[] active)
        {
            if (word is "{" or "}")
            {
                EndCommand(pipeNext: false);
                return;
            }

            var (leadingOpen, trailingClose) = ShellBraces.BlockBraces(word, active);
            if (leadingOpen)
            {
                EndCommand(pipeNext: false);
                (word, active) = (word[1..], active[1..]);
            }

            if (trailingClose)
            {
                (word, active) = (word[..^1], active[..^1]);
            }

            if (word.Length > 0)
            {
                AddExpanded(word, active);
            }

            if (trailingClose)
            {
                EndCommand(pipeNext: false);
            }
        }

        // bash expands braces before it looks for the program, so "{git,commit,-n}" is a whole command. Assignments in
        // front of the program do not expand; empty alternatives vanish ("{,sudo} git"); a word past the cap stays as
        // typed (CheckOverCapWords decides whether that is safe).
        private void AddExpanded(string word, bool[] active)
        {
            if (_onlyAssignments && IsAssignment(word))
            {
                AddWord(word);
                return;
            }

            var alternatives = ShellBraces.Expand(word, active, largeSequenceAsGlob: false);
            if (alternatives is null)
            {
                _overCapWords.Add(word);
                AddWord(word);
                return;
            }

            foreach (var alternative in alternatives.Where(a => a.Length > 0))
            {
                AddWord(alternative);
            }
        }

        private void AddWord(string word)
        {
            _words.Add(word);
            _onlyKeywords &= s_compoundKeywords.Contains(word);
            _onlyAssignments &= IsAssignment(word);
            _integerDeclarer |= word == "let" || s_integerDeclarers.Contains(word);
        }
    }
}
