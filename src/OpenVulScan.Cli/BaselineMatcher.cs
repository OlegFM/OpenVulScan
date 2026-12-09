using Microsoft.CodeAnalysis;

namespace OpenVulScan;

internal sealed record BaselineFinding(string RuleCode, string FilePath, int Line, int Column, string Fingerprint)
{
    public static BaselineFinding FromDiagnostic(Diagnostic diagnostic, string pathBase)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        ArgumentNullException.ThrowIfNull(pathBase);

        var span = diagnostic.Location.GetLineSpan();
        var full = string.IsNullOrEmpty(span.Path) ? string.Empty : Path.GetFullPath(span.Path);
        var path = full.Length == 0
            ? string.Empty
            : RepoPaths.ToRepoRelative(pathBase, full) ?? full.Replace('\\', '/');

        return new BaselineFinding(
            diagnostic.Id,
            path,
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            BaselineFile.ComputeFingerprint(diagnostic));
    }
}

internal sealed record BaselineMatchPair(int FindingIndex, BaselineEntry Entry, bool IsOrphanMatch);

internal sealed record BaselineMatchResult(
    IReadOnlyList<int> NewFindings,
    IReadOnlyList<BaselineMatchPair> Matched,
    IReadOnlyList<BaselineEntry> StaleEntries);

/// <summary>
/// Multiset matcher shared by the baseline filter, the commit gate and the baseline commands.
/// Pass 1 pairs a finding with an entry of the same rule, path and fingerprint (nearest line first);
/// pass 2 lets the remaining findings consume entries whose file no longer exists (renamed files).
/// </summary>
internal static class BaselineMatcher
{
    public static BaselineMatchResult Match(
        IReadOnlyList<BaselineFinding> findings,
        IReadOnlyList<BaselineEntry> entries,
        Func<string, bool> pathExists)
    {
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentNullException.ThrowIfNull(pathExists);

        var order = Enumerable.Range(0, findings.Count)
            .OrderBy(i => findings[i].RuleCode, StringComparer.Ordinal)
            .ThenBy(i => findings[i].FilePath, StringComparer.Ordinal)
            .ThenBy(i => findings[i].Line)
            .ThenBy(i => findings[i].Column)
            .ToList();

        var consumed = new bool[entries.Count];
        var matchedBy = new (int Entry, bool Orphan)?[findings.Count];

        foreach (var i in order)
        {
            var f = findings[i];
            var best = PickNearest(f, entries, consumed, e =>
                string.Equals(e.RuleCode, f.RuleCode, StringComparison.Ordinal)
                && string.Equals(e.FilePath, f.FilePath, StringComparison.Ordinal)
                && SameFingerprint(e, f));
            if (best >= 0)
            {
                consumed[best] = true;
                matchedBy[i] = (best, false);
            }
        }

        foreach (var i in order)
        {
            if (matchedBy[i] is not null)
            {
                continue;
            }

            var f = findings[i];
            var best = PickOrphan(f, entries, consumed, pathExists);
            if (best >= 0)
            {
                consumed[best] = true;
                matchedBy[i] = (best, true);
            }
        }

        var newFindings = new List<int>();
        var matched = new List<BaselineMatchPair>();
        for (var i = 0; i < findings.Count; i++)
        {
            if (matchedBy[i] is { } m)
            {
                matched.Add(new BaselineMatchPair(i, entries[m.Entry], m.Orphan));
            }
            else
            {
                newFindings.Add(i);
            }
        }

        var stale = entries.Where((_, idx) => !consumed[idx]).ToList();
        return new BaselineMatchResult(newFindings, matched, stale);
    }

    private static bool SameFingerprint(BaselineEntry entry, BaselineFinding finding) =>
        string.Equals(entry.Fingerprint, finding.Fingerprint, StringComparison.OrdinalIgnoreCase);

    private static int PickNearest(
        BaselineFinding finding,
        IReadOnlyList<BaselineEntry> entries,
        bool[] consumed,
        Func<BaselineEntry, bool> isCandidate)
    {
        var best = -1;
        for (var j = 0; j < entries.Count; j++)
        {
            if (consumed[j] || !isCandidate(entries[j]))
            {
                continue;
            }

            if (best < 0 || IsBetter(finding, entries[j], entries[best]))
            {
                best = j;
            }
        }

        return best;
    }

    private static int PickOrphan(
        BaselineFinding finding,
        IReadOnlyList<BaselineEntry> entries,
        bool[] consumed,
        Func<string, bool> pathExists)
    {
        var best = -1;
        for (var j = 0; j < entries.Count; j++)
        {
            var e = entries[j];
            if (consumed[j]
                || !string.Equals(e.RuleCode, finding.RuleCode, StringComparison.Ordinal)
                || !SameFingerprint(e, finding)
                || pathExists(e.FilePath))
            {
                continue;
            }

            if (best < 0)
            {
                best = j;
                continue;
            }

            var pathOrder = string.CompareOrdinal(e.FilePath, entries[best].FilePath);
            if (pathOrder < 0 || (pathOrder == 0 && IsBetter(finding, e, entries[best])))
            {
                best = j;
            }
        }

        return best;
    }

    private static bool IsBetter(BaselineFinding finding, BaselineEntry candidate, BaselineEntry current)
    {
        var dc = Math.Abs((long)candidate.Line - finding.Line);
        var dk = Math.Abs((long)current.Line - finding.Line);
        if (dc != dk)
        {
            return dc < dk;
        }

        // Final tie-breaks make the pick independent of the order the entries arrive in.
        if (candidate.Line != current.Line)
        {
            return candidate.Line < current.Line;
        }

        if (candidate.Column != current.Column)
        {
            return candidate.Column < current.Column;
        }

        return string.CompareOrdinal(candidate.Fingerprint, current.Fingerprint) < 0;
    }
}
