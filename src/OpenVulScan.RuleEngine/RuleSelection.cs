namespace OpenVulScan;

public sealed record RuleSelectionResult(
    IReadOnlySet<string>? Codes,
    IReadOnlyList<string> UnknownCodes,
    IReadOnlyList<string> UnknownTags);

public static class RuleSelection
{
    /// <summary>
    /// Resolves explicit rule codes and family tags to the set of rule codes to run.
    /// <see cref="RuleSelectionResult.Codes"/> is <c>null</c> (all rules) when both inputs are empty.
    /// </summary>
    public static RuleSelectionResult Resolve(
        RuleRegistry registry,
        IReadOnlyCollection<string> codes,
        IReadOnlyCollection<string> tags)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(codes);
        ArgumentNullException.ThrowIfNull(tags);

        if (codes.Count == 0 && tags.Count == 0)
        {
            return new RuleSelectionResult(null, [], []);
        }

        var all = registry.GetAll();
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var unknownCodes = new List<string>();
        var unknownTags = new List<string>();

        foreach (var code in codes)
        {
            if (registry.GetByCode(code) is null)
            {
                unknownCodes.Add(code);
            }
            else
            {
                selected.Add(code);
            }
        }

        foreach (var tag in tags)
        {
            var carriers = all.Where(r => r.Tags.Contains(tag, StringComparer.Ordinal)).ToList();
            if (carriers.Count == 0)
            {
                unknownTags.Add(tag);
            }

            foreach (var rule in carriers)
            {
                selected.Add(rule.Code);
            }
        }

        return new RuleSelectionResult(selected, unknownCodes, unknownTags);
    }
}
