namespace OpenVulScan;

/// <summary>
/// Brace expansion as bash does it, on a raw word (before any path is resolved, so ".." inside a group stays inside
/// it): "{a,b}" groups, nested ones too ("{a,{b,c}}"); a "{x..y}" sequence becomes "*"; "{x}" without a comma stays
/// literal. Quoting is not tracked, so quoted braces expand too (more words, the safe side).
/// </summary>
internal static class ShellBraces
{
    /// <summary>"{a,b}{c,d}..." multiplies; past this many alternatives a word is not expanded (callers fail closed).</summary>
    public const int MaxAlternatives = 64;

    /// <summary>The alternatives of <paramref name="word"/> (the word itself when nothing expands); null past the cap.</summary>
    public static List<string>? Expand(string word)
    {
        ArgumentNullException.ThrowIfNull(word);
        if (!word.Contains('{', StringComparison.Ordinal))
        {
            return [word];
        }

        var done = new List<string>();
        var pending = new Stack<string>();
        pending.Push(word);
        while (pending.Count > 0)
        {
            var item = pending.Pop();
            if (FindGroup(item) is not { } group)
            {
                done.Add(item);
                continue;
            }

            // Checked before any alternative is built: "{a,a,...}" behind a long prefix must not allocate a copy per part.
            if (done.Count + pending.Count + group.Parts.Count > MaxAlternatives)
            {
                return null;
            }

            foreach (var part in group.Parts)
            {
                pending.Push(string.Concat(item.AsSpan(0, group.Open), part, item.AsSpan(group.Close + 1)));
            }
        }

        return done; // in bash's order: the operand order matters ("cp {../tpl/global.json,.}")
    }

    // The first "{...}" that expands: one with a comma outside nested groups (its parts) or a ".." sequence (one "*").
    private static Group? FindGroup(string text)
    {
        var closeOf = MatchBraces(text);
        for (var open = 0; open < text.Length; open++)
        {
            var close = closeOf[open];
            if (close < 0)
            {
                continue;
            }

            var parts = new List<string>();
            var start = open + 1;
            for (var i = open + 1; i < close; i++)
            {
                if (closeOf[i] >= 0)
                {
                    i = closeOf[i]; // a nested group belongs to the current part
                }
                else if (text[i] == ',')
                {
                    parts.Add(text[start..i]);
                    start = i + 1;
                }
            }

            if (parts.Count > 0)
            {
                parts.Add(text[start..close]);
                parts.Reverse(); // pushed in reverse, so they come out in order
                return new Group(open, close, parts);
            }

            if (text.AsSpan(open, close - open).Contains("..", StringComparison.Ordinal))
            {
                return new Group(open, close, ["*"]);
            }
        }

        return null;
    }

    // For each "{" the index of its "}", or -1 (also for every other character).
    private static int[] MatchBraces(string text)
    {
        var closeOf = new int[text.Length];
        Array.Fill(closeOf, -1);
        var opens = new Stack<int>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{')
            {
                opens.Push(i);
            }
            else if (text[i] == '}' && opens.Count > 0)
            {
                closeOf[opens.Pop()] = i;
            }
        }

        return closeOf;
    }

    private readonly record struct Group(int Open, int Close, List<string> Parts);
}
