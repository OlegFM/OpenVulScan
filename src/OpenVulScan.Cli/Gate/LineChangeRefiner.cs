namespace OpenVulScan;

/// <summary>
/// Turns git's whitespace-insensitive line sets into the gate's. The diff ignores all whitespace (A9, R35) so that
/// reindenting is no change, but that also hides whitespace edits inside a line (<c>"Open VulScan"</c> to
/// <c>"OpenVulScan"</c>, <c>"Legacy /**"</c> to <c>"Legacy/**"</c>): an unchanged pair whose trimmed texts differ
/// becomes a removed and an added line (ruling R36). Pure; line numbers are 1-based in git's numbering.
/// </summary>
internal static class LineChangeRefiner
{
    /// <summary>
    /// The refined (added, removed) sets, or null when git's sets cannot be trusted for these texts (ruling R43): a
    /// lone CR or a U+0085, U+2028 or U+2029 (git and the parsers count lines differently; ruling R57 keeps git's
    /// line numbers equal to Roslyn's for every file not treated as new), a line number outside its text, or
    /// unchanged-line counts that disagree. The caller then treats every new line as added.
    /// </summary>
    public static (IReadOnlySet<int> Added, IReadOnlySet<int> Removed)? Refine(
        string oldText, string newText, IReadOnlySet<int> added, IReadOnlySet<int> removed)
    {
        ArgumentNullException.ThrowIfNull(oldText);
        ArgumentNullException.ThrowIfNull(newText);
        ArgumentNullException.ThrowIfNull(added);
        ArgumentNullException.ThrowIfNull(removed);

        if (HasLoneCarriageReturn(oldText) || HasLoneCarriageReturn(newText)
            || HasUnicodeLineBreak(oldText) || HasUnicodeLineBreak(newText))
        {
            return null;
        }

        var oldLines = new GitLines(oldText);
        var newLines = new GitLines(newText);
        if (removed.Any(line => line < 1 || line > oldLines.Count)
            || added.Any(line => line < 1 || line > newLines.Count)
            || oldLines.Count - removed.Count != newLines.Count - added.Count)
        {
            return null;
        }

        var refinedAdded = new HashSet<int>(added);
        var refinedRemoved = new HashSet<int>(removed);
        foreach (var (oldLine, newLine) in UnchangedPairs(oldLines.Count, newLines.Count, added, removed))
        {
            if (!string.Equals(oldLines[oldLine].Trim(), newLines[newLine].Trim(), StringComparison.Ordinal))
            {
                refinedAdded.Add(newLine);
                refinedRemoved.Add(oldLine);
            }
        }

        return (refinedAdded, refinedRemoved);
    }

    /// <summary>The i-th unchanged old line paired with the i-th unchanged new line, in order.</summary>
    public static IEnumerable<(int Old, int New)> UnchangedPairs(
        int oldCount, int newCount, IReadOnlySet<int> added, IReadOnlySet<int> removed)
    {
        ArgumentNullException.ThrowIfNull(added);
        ArgumentNullException.ThrowIfNull(removed);

        var newLine = 1;
        for (var oldLine = 1; oldLine <= oldCount; oldLine++)
        {
            if (removed.Contains(oldLine))
            {
                continue;
            }

            while (newLine <= newCount && added.Contains(newLine))
            {
                newLine++;
            }

            if (newLine > newCount)
            {
                yield break;
            }

            yield return (oldLine, newLine++);
        }
    }

    /// <summary>U+0085 (next line), U+2028 (line separator) or U+2029 (paragraph separator): line breaks to Roslyn, not to git.</summary>
    public static bool HasUnicodeLineBreak(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return text.AsSpan().IndexOfAny((char)0x85, (char)0x2028, (char)0x2029) >= 0;
    }

    public static bool HasLoneCarriageReturn(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        for (var i = text.IndexOf('\r', StringComparison.Ordinal); i >= 0; i = text.IndexOf('\r', i + 1))
        {
            if (i + 1 >= text.Length || text[i + 1] != '\n')
            {
                return true;
            }
        }

        return false;
    }
}
