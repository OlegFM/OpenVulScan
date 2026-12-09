namespace OpenVulScan;

/// <summary>
/// Words past the brace cap stay as typed (the scanner reports them in <see cref="ShellCommandLine.OverCapWords"/>), so
/// the guard does not know what bash makes of them. That is safe only where such a word is data; anywhere it could be an
/// option, the program, a wrapper, a git subcommand or key, a gate subcommand, an environment assignment or a command
/// line run from a string, the command is denied. Where it is a path, <see cref="GuardedPaths.IsGuardedToken"/> fails
/// closed on its own.
/// </summary>
internal static partial class ShellCommandGuard
{
    private static void CheckOverCapWords(List<string> words, int program, IReadOnlySet<string> overCapWords)
    {
        if (overCapWords.Count == 0)
        {
            return;
        }

        var flagged = Enumerable.Range(0, words.Count).Where(i => overCapWords.Contains(words[i])).ToList();
        if (flagged.Count == 0)
        {
            return;
        }

        // "for i in {1..100}": the head of a for / select / case holds data; only an option-like word matters there.
        var head = ShellTokenizer.IsLoopOrCaseHead(words);
        if (flagged.Exists(i => HasOptionDash(words[i]) || (!head && i <= program)))
        {
            throw TooManyAlternatives();
        }

        if (head)
        {
            return;
        }

        var name = ShellTokenizer.ProgramName(words[program]);
        if (ShellTokenizer.RunsCommandLines(words)
            || IsOvsProgram(words[program], name)
            || s_envAssigners.Contains(name)
            || name.Equals("setx", StringComparison.OrdinalIgnoreCase)
            || (name.Equals("git", StringComparison.OrdinalIgnoreCase) && IsGitCommandWord(words, program, flagged)))
        {
            throw TooManyAlternatives();
        }
    }

    // git reads its global options, the subcommand and, for config / symbolic-ref, keys and refs as commands.
    private static bool IsGitCommandWord(List<string> words, int program, List<int> flagged)
    {
        var subcommand = program + 1;
        while (subcommand < words.Count && words[subcommand].StartsWith('-'))
        {
            subcommand += s_gitValueOptions.Contains(words[subcommand]) ? 2 : 1;
        }

        return flagged.Exists(i => i <= subcommand)
            || (subcommand < words.Count && words[subcommand] is "config" or "symbolic-ref");
    }

    // "-n", "{-n,…}", "{a,}-n", "{\-n,…}": a dash at the start of the word or of an alternative may start an option.
    private static bool HasOptionDash(string word)
    {
        for (var i = 0; i < word.Length; i++)
        {
            if (word[i] != '-')
            {
                continue;
            }

            var before = i - 1;
            while (before >= 0 && word[before] == '\\')
            {
                before--;
            }

            if (before < 0 || word[before] is '{' or ',' or '}')
            {
                return true;
            }
        }

        return false;
    }

    private static ShellUncheckableException TooManyAlternatives() =>
        new("the guard could not check a brace expansion with this many alternatives");
}
