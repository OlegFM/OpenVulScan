using System.Globalization;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// Text report for stderr: what an AI coding agent reads when its commit is blocked. The wording is a contract
/// (spec 6.3): fix the code, never suppress, and how to stop and hand over to a human. <c>maxItems</c> caps each
/// list separately.
/// </summary>
internal static class GateTextFormatter
{
    private const int TitleWidth = 48;
    private const string JsonHint = "(use --format json for the full list)";

    public static string Format(GateReport report, int maxItems = 50)
    {
        ArgumentNullException.ThrowIfNull(report);
        var cap = Math.Max(maxItems, 1);
        var sb = new StringBuilder();

        switch (report.Status)
        {
            case "fast-path":
                Line(sb, "✓ OpenVulScan gate: no C# or project changes staged — skipped");
                AppendNotice(sb, report);
                return sb.ToString();
            case "not-adopted":
                Line(sb, "OpenVulScan gate: not adopted on this branch (no .openvulscan.json) — skipped");
                AppendNotice(sb, report);
                return sb.ToString();
            case "did-not-run":
                Line(sb, "✗ OpenVulScan gate: analysis did not run — " + report.Notice);
                if (!string.IsNullOrEmpty(report.Remedy))
                {
                    Line(sb, "Fix for the human: " + report.Remedy);
                }

                AppendMessages(sb, report, cap);
                AppendAllCompileErrors(sb, report, cap);

                Line(
                    sb,
                    "Do not bypass the hook and do not change the environment (restore, SDK, tool versions). "
                    + "Leave the change uncommitted and tell the human.");
                break;
            case "policy-violation":
                AppendPolicyViolations(sb, report, cap);
                if (AppendFindings(sb, report, cap))
                {
                    AppendPolicyParagraph(sb);
                }

                break;
            case "blocked":
                AppendBlockedHeader(sb, report);
                AppendFindings(sb, report, cap);
                AppendPolicyParagraph(sb);
                break;
            case "passed":
                Line(
                    sb,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"✓ OpenVulScan gate: passed (vetted rules: {report.GateRules.Count}, baseline: {report.BaselineEntries} entries)"));
                break;
            default:
                throw new ArgumentException("Unknown gate status: " + report.Status, nameof(report));
        }

        if (report.Status != "did-not-run")
        {
            AppendNotice(sb, report);
        }

        AppendReview(sb, report, cap);
        AppendInfo(sb, report, cap);
        return sb.ToString();
    }

    internal static string Slash(string path) => path.Replace('\\', '/');

    internal static string Kebab(PolicyViolationKind kind)
    {
        var name = kind.ToString();
        var sb = new StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]))
            {
                if (i > 0)
                {
                    sb.Append('-');
                }

                sb.Append(char.ToLowerInvariant(name[i]));
            }
            else
            {
                sb.Append(name[i]);
            }
        }

        return sb.ToString();
    }

    private static void AppendBlockedHeader(StringBuilder sb, GateReport report)
    {
        var count = report.NewFindings.Count + report.CompileErrors.Count(e => e.Blocking);
        Line(
            sb,
            string.Create(
                CultureInfo.InvariantCulture,
                $"✗ OpenVulScan gate: commit blocked — {count} new {(count == 1 ? "issue" : "issues")} (vetted rules: {report.GateRules.Count}, baseline: {report.BaselineEntries} entries)"));
    }

    private static void AppendPolicyViolations(StringBuilder sb, GateReport report, int cap)
    {
        var n = report.PolicyViolations.Count;
        Line(
            sb,
            string.Create(
                CultureInfo.InvariantCulture,
                $"✗ OpenVulScan gate: policy violation — {n} {(n == 1 ? "change" : "changes")} silence the analyzer or touch gate configuration"));
        foreach (var v in report.PolicyViolations.Take(cap))
        {
            Line(sb, "  " + Describe(v));
        }

        AppendMore(sb, n, cap);
        Line(
            sb,
            "Revert these changes. Only a human adds suppressions or baseline entries, or changes "
            + ".openvulscan.json, the ovs tool pin or global.json.");
        Line(
            sb,
            "If you cannot revert them (the change is needed), do not bypass the hook: leave the change "
            + "uncommitted and tell the human.");
    }

    /// <summary>
    /// Blocking compile errors first, then findings in changed files, then those outside. Returns true when
    /// anything was listed.
    /// </summary>
    private static bool AppendFindings(StringBuilder sb, GateReport report, int cap)
    {
        var blockingErrors = report.CompileErrors.Where(e => e.Blocking).ToList();
        if (blockingErrors.Count > 0)
        {
            Line(sb, "  Compile errors this commit causes:");
            foreach (var e in blockingErrors.Take(cap))
            {
                Line(sb, CompileErrorLine(e));
            }

            AppendMore(sb, blockingErrors.Count, cap);
        }

        var inChanged = report.NewFindings.Where(f => f.InChangedFile).ToList();
        var outside = report.NewFindings.Where(f => !f.InChangedFile).ToList();
        AppendFindingList(sb, inChanged, cap);
        if (outside.Count > 0)
        {
            Line(sb, "  In files this commit does not change (may predate it):");
            AppendFindingList(sb, outside, cap);
        }

        return blockingErrors.Count > 0 || report.NewFindings.Count > 0;
    }

    private static string CompileErrorLine(GateCompileError e)
    {
        var where = e.Path is null ? string.Empty : Location(e.Path, e.Line, e.Column) + " ";
        var suffix = e.HasUnstagedChanges
            ? " (this file has unstaged changes; the gate checks the staged version)"
            : string.Empty;
        return $"  {where}{e.Id} {e.Message}{suffix}";
    }

    private static void AppendMessages(StringBuilder sb, GateReport report, int cap)
    {
        if (report.Fails.Count == 0)
        {
            return;
        }

        Line(sb, "  Messages:");
        foreach (var m in report.Fails.Take(cap))
        {
            Line(sb, "    " + m);
        }

        AppendMore(sb, report.Fails.Count, cap);
    }

    private static void AppendAllCompileErrors(StringBuilder sb, GateReport report, int cap)
    {
        if (report.CompileErrors.Count == 0)
        {
            return;
        }

        Line(sb, "  Compile errors:");
        foreach (var e in report.CompileErrors.Take(cap))
        {
            Line(sb, CompileErrorLine(e));
        }

        AppendMore(sb, report.CompileErrors.Count, cap);
    }

    private static void AppendNotice(StringBuilder sb, GateReport report)
    {
        if (!string.IsNullOrEmpty(report.Notice))
        {
            Line(sb, "ℹ " + report.Notice);
        }
    }

    private static void AppendFindingList(StringBuilder sb, List<GateFinding> findings, int cap)
    {
        foreach (var f in findings.Take(cap))
        {
            Line(sb, $"  {f.RuleId} {f.Title.PadRight(TitleWidth)} {Location(f.Path, f.Line, f.Column)}");
            Line(sb, "        " + f.Message);
            Line(sb, "        > " + f.Snippet);
        }

        AppendMore(sb, findings.Count, cap);
    }

    private static void AppendPolicyParagraph(StringBuilder sb)
    {
        Line(sb, "Policy: fix the code and commit again. Do not add suppressions, do not edit the baseline or");
        Line(sb, ".openvulscan.json, do not bypass the hook. If you believe a finding is an analyzer false");
        Line(sb, "positive, stop and show the human the finding and a minimal code example.");
    }

    private static void AppendReview(StringBuilder sb, GateReport report, int cap)
    {
        if (report.PolicyChangesForReview.Count == 0)
        {
            return;
        }

        Line(
            sb,
            string.Create(CultureInfo.InvariantCulture, $"Policy changes for review ({report.PolicyChangesForReview.Count}):"));
        foreach (var v in report.PolicyChangesForReview.Take(cap))
        {
            Line(sb, "  " + Describe(v));
        }

        AppendMore(sb, report.PolicyChangesForReview.Count, cap);
    }

    private static void AppendInfo(StringBuilder sb, GateReport report, int cap)
    {
        if (report.OrphanMatches.Count > 0 && report.Status != "did-not-run")
        {
            var n = report.OrphanMatches.Count;
            Line(
                sb,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"ℹ {n} {(n == 1 ? "finding" : "findings")} matched baseline entries of files that no longer exist in the index (treated as renames):"));
            foreach (var o in report.OrphanMatches.Take(cap))
            {
                Line(sb, $"  {o.RuleId} {Location(o.Path, o.Line, null)} (baseline: {Slash(o.BaselinePath)})");
            }

            AppendMore(sb, n, cap);
        }

        if (report.StaleBaselineEntries > 0)
        {
            var n = report.StaleBaselineEntries;
            Line(
                sb,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"ℹ {n} baseline {(n == 1 ? "entry" : "entries")} for gate rules no longer reproduce — run 'dotnet ovs baseline prune'"));
        }

        if (report.NotAnalyzedFiles.Count > 0)
        {
            var n = report.NotAnalyzedFiles.Count;
            var paths = string.Join(", ", report.NotAnalyzedFiles.Take(cap).Select(Slash));
            if (n > cap)
            {
                paths += string.Create(CultureInfo.InvariantCulture, $", … and {n - cap} more {JsonHint}");
            }

            Line(
                sb,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"ℹ {n} changed C# {(n == 1 ? "file belongs" : "files belong")} to no project in {report.Solution} and were not analyzed: {paths}"));
        }
    }

    private static void AppendMore(StringBuilder sb, int total, int cap)
    {
        if (total > cap)
        {
            Line(sb, string.Create(CultureInfo.InvariantCulture, $"  … and {total - cap} more {JsonHint}"));
        }
    }

    private static string Describe(PolicyViolation v) =>
        $"{Kebab(v.Kind)} {Location(v.Path, v.Line, null)} {v.Detail}";

    private static string Location(string path, int? line, int? column)
    {
        var p = Slash(path);
        if (line is null)
        {
            return p;
        }

        return column is null
            ? string.Create(CultureInfo.InvariantCulture, $"{p}:{line}")
            : string.Create(CultureInfo.InvariantCulture, $"{p}:{line}:{column}");
    }

    private static void Line(StringBuilder sb, string text) => sb.Append(text).Append('\n');
}
