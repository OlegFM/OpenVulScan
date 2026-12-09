namespace OpenVulScan;

/// <summary>
/// How the scanner finishes a word: unquoted braces expand as in bash (before the program is looked for), and a brace
/// that is not a group of its word is read two ways. A word past the brace cap stays as typed and is reported
/// (<see cref="ShellCommandLine.OverCapWords"/>); the guard decides where that is safe.
/// </summary>
internal static partial class ShellTokenizer
{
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
            if (_hereStringWord)
            {
                // "bash <<< {git,commit,-n}": the here-string is the text as typed, in both readings.
                _hereStringWord = false;
                _activeAt.Clear();
                AddWord(word, split: true, joined: true);
                return;
            }

            if (!_activeAt.Exists(i => word[i] is '{' or '}'))
            {
                _activeAt.Clear();
                AddWord(word, split: true, joined: true);
                return;
            }

            var active = new bool[word.Length];
            _activeAt.ForEach(i => active[i] = true);
            _activeAt.Clear();
            AddBraceWord(word, active);
        }

        // An unquoted "{" or "}" that is not a group of its word ("%{", "{Remove-Item", "ForEach-Object{", "x}", "}"):
        // bash keeps it literal ("rm foo} global.json" removes global.json; a "{" or "}" word opens or closes a group
        // only where a command starts), PowerShell reads a script block. The split reading ends a command at each such
        // brace; the joined reading keeps the simple command's words, braces included, and is emitted at the real
        // separator when a split happened inside the command. Either reading can deny.
        private void AddBraceWord(string word, bool[] active)
        {
            var splits = ShellBraces.ScriptBlockBraces(word, active);
            if (splits.Count == 0)
            {
                AddExpanded(word, active, split: true, joined: true);
                return;
            }

            var standalone = word is "{" or "}";
            _braceSplit |= !standalone || _joinedHasProgram;
            if (standalone)
            {
                AddWord(word, split: false, joined: true);
            }
            else
            {
                AddExpanded(word, active, split: false, joined: true);
            }

            var start = 0;
            foreach (var split in splits)
            {
                if (split > start)
                {
                    AddExpanded(word[start..split], active[start..split], split: true, joined: false);
                }

                SplitCommand();
                start = split + 1;
            }

            if (start < word.Length)
            {
                AddExpanded(word[start..], active[start..], split: true, joined: false);
            }
        }

        // bash expands braces before it looks for the program, so "{git,commit,-n}" is a whole command. Assignments in
        // front of the program do not expand; empty alternatives vanish ("{,sudo} git"); a word past the cap stays as
        // typed and is reported.
        private void AddExpanded(string word, bool[] active, bool split, bool joined)
        {
            var splitLiteral = _onlyAssignments && IsAssignment(word);
            var joinedLiteral = _joinedOnlyAssignments && IsAssignment(word);
            List<string>? alternatives = null;
            if ((split && !splitLiteral) || (joined && !joinedLiteral))
            {
                alternatives = ShellBraces.Expand(word, active, largeSequenceAsGlob: false);
                if (alternatives is null)
                {
                    overCapWords.Add(word);
                }
            }

            if (split && joined && splitLiteral == joinedLiteral)
            {
                Values(splitLiteral).ForEach(value => AddWord(value, split: true, joined: true));
                return;
            }

            if (split)
            {
                Values(splitLiteral).ForEach(value => AddWord(value, split: true, joined: false));
            }

            if (joined)
            {
                Values(joinedLiteral).ForEach(value => AddWord(value, split: false, joined: true));
            }

            List<string> Values(bool literal) => literal || alternatives is null ? [word] : alternatives.FindAll(a => a.Length > 0);
        }

        private void AddWord(string word, bool split, bool joined)
        {
            if (split)
            {
                _words.Add(word);
                var assignment = IsAssignment(word);
                _integerDeclarer |= _beforeProgram && s_integerDeclarers.Contains(word);
                _beforeProgram &= assignment || s_compoundKeywords.Contains(word);
                _onlyKeywords &= s_compoundKeywords.Contains(word);
                _onlyAssignments &= assignment;
            }

            if (joined)
            {
                _joined.Add(word);
                _joinedHasProgram |= !s_keywords.Contains(word);
                _joinedOnlyAssignments &= IsAssignment(word);
            }
        }
    }
}
