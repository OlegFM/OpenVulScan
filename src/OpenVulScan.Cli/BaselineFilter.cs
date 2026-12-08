using Microsoft.CodeAnalysis;

namespace OpenVulScan;

internal static class BaselineFilter
{
    /// <summary>Drops the diagnostics the baseline covers; diagnostics outside source are kept.</summary>
    public static IReadOnlyList<Diagnostic> Apply(
        IReadOnlyList<Diagnostic> diagnostics,
        IReadOnlyList<BaselineEntry> entries,
        string pathBase,
        Func<string, bool> pathExists)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(entries);

        if (entries.Count == 0)
        {
            return diagnostics;
        }

        var sourceIndexes = Enumerable.Range(0, diagnostics.Count)
            .Where(i => diagnostics[i].Location.IsInSource)
            .ToList();
        var findings = sourceIndexes
            .Select(i => BaselineFinding.FromDiagnostic(diagnostics[i], pathBase))
            .ToList();
        var result = BaselineMatcher.Match(findings, entries, pathExists);

        var suppressed = result.Matched.Select(m => sourceIndexes[m.FindingIndex]).ToHashSet();
        return diagnostics.Where((_, i) => !suppressed.Contains(i)).ToList();
    }
}
