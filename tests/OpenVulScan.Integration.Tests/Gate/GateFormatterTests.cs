using System.Text;
using System.Text.Json;
using Xunit;

namespace OpenVulScan.Tests;

public sealed class GateFormatterTests
{
    private static GateFinding Finding(int i = 1, bool inChanged = true, string path = "src/Orders/OrderService.cs") =>
        new(
            "V3080", "Possible null dereference", $"Possible null dereference of 'customer{i}'", path,
            42, 17, 42, 30, "var name = customer.Name;", "ABCD1234", inChanged);

    private static GateReport Blocked(params GateFinding[] findings) => new()
    {
        ExitCode = GateExitCode.Blocked,
        Status = "blocked",
        GateRules = ["V3080", "V3114"],
        BaselineEntries = 12,
        NewFindings = findings,
    };

    [Fact]
    public void DecideAppliesPrecedence()
    {
        foreach (var policy in new[] { false, true })
        {
            foreach (var didNotRun in new[] { false, true })
            {
                foreach (var blocking in new[] { false, true })
                {
                    var expected = policy ? GateExitCode.PolicyViolation
                        : didNotRun ? GateExitCode.DidNotRun
                        : blocking ? GateExitCode.Blocked
                        : GateExitCode.Pass;
                    Assert.Equal(expected, GateExitCodes.Decide(policy, didNotRun, blocking));
                }
            }
        }
    }

    [Fact]
    public void TextBlockedFollowsSpecLayout()
    {
        var text = GateTextFormatter.Format(Blocked(Finding(1), Finding(2)));
        var lines = text.Split('\n');

        Assert.Equal("✗ OpenVulScan gate: commit blocked — 2 new issues (vetted rules: 2, baseline: 12 entries)", lines[0]);
        Assert.Equal(
            "  V3080 " + "Possible null dereference".PadRight(48) + " src/Orders/OrderService.cs:42:17", lines[1]);
        Assert.Equal("        Possible null dereference of 'customer1'", lines[2]);
        Assert.Equal("        > var name = customer.Name;", lines[3]);
        Assert.Contains(
            "Policy: fix the code and commit again. Do not add suppressions, do not edit the baseline or\n"
            + ".openvulscan.json, do not bypass the hook. If you believe a finding is an analyzer false\n"
            + "positive, stop and show the human the finding and a minimal code example.\n",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TextListsBlockingCompileErrorsFirst()
    {
        var report = Blocked(Finding()) with
        {
            CompileErrors =
            [
                new GateCompileError("CS0103", "The name 'x' does not exist", "src/A.cs", 5, 9, true, true),
                new GateCompileError("CS0001", "ignored", "src/B.cs", 1, 1, false, false),
            ],
        };

        var text = GateTextFormatter.Format(report);

        Assert.Contains("  Compile errors this commit causes:\n", text, StringComparison.Ordinal);
        Assert.Contains(
            "src/A.cs:5:9 CS0103 The name 'x' does not exist "
            + "(this file has unstaged changes; the gate checks the staged version)",
            text,
            StringComparison.Ordinal);
        Assert.DoesNotContain("CS0001", text, StringComparison.Ordinal);
        Assert.True(
            text.IndexOf("Compile errors", StringComparison.Ordinal) < text.IndexOf("V3080", StringComparison.Ordinal));
    }

    [Fact]
    public void TextSeparatesFindingsOutsideChangedFiles()
    {
        var text = GateTextFormatter.Format(Blocked(Finding(1, true, "src/In.cs"), Finding(2, false, "src/Out.cs")));

        var marker = text.IndexOf("  In files this commit does not change (may predate it):", StringComparison.Ordinal);
        Assert.True(marker > 0);
        Assert.True(text.IndexOf("src/In.cs", StringComparison.Ordinal) < marker);
        Assert.True(text.IndexOf("src/Out.cs", StringComparison.Ordinal) > marker);
    }

    [Fact]
    public void TextCapsLongLists()
    {
        var findings = Enumerable.Range(0, 60).Select(i => Finding(i)).ToArray();

        var text = GateTextFormatter.Format(Blocked(findings));

        Assert.Equal(50, text.Split('\n').Count(l => l.StartsWith("  V3080 ", StringComparison.Ordinal)));
        Assert.Contains("  … and 10 more (use --format json for the full list)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TextDidNotRunShowsReasonFixForHumanAndStopProtocol()
    {
        var text = GateTextFormatter.Format(new GateReport
        {
            ExitCode = GateExitCode.DidNotRun,
            Status = "did-not-run",
            Notice = "project is not restored",
            Remedy = "dotnet restore",
        });

        Assert.Contains("✗ OpenVulScan gate: analysis did not run — project is not restored\n", text, StringComparison.Ordinal);
        Assert.Contains("Fix for the human: dotnet restore\n", text, StringComparison.Ordinal);
        Assert.Contains(
            "Do not bypass the hook and do not change the environment (restore, SDK, tool versions). "
            + "Leave the change uncommitted and tell the human.",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TextPolicyViolationListsEachViolationAndFallback()
    {
        var text = GateTextFormatter.Format(new GateReport
        {
            ExitCode = GateExitCode.PolicyViolation,
            Status = "policy-violation",
            PolicyViolations =
            [
                new PolicyViolation(PolicyViolationKind.SuppressionAdded, "src\\A.cs", 7, "added #pragma"),
                new PolicyViolation(PolicyViolationKind.ProtectedFileChanged, "global.json", null, "restore it"),
            ],
        });

        Assert.Contains(
            "✗ OpenVulScan gate: policy violation — 2 changes silence the analyzer or touch gate configuration",
            text,
            StringComparison.Ordinal);
        Assert.Contains("  suppression-added src/A.cs:7 added #pragma\n", text, StringComparison.Ordinal);
        Assert.Contains("  protected-file-changed global.json restore it\n", text, StringComparison.Ordinal);
        Assert.Contains(
            "Revert these changes. Only a human adds suppressions or baseline entries, or changes "
            + ".openvulscan.json, the ovs tool pin or global.json.",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "If you cannot revert them (the change is needed), do not bypass the hook: leave the change "
            + "uncommitted and tell the human.",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TextShowsNotAnalyzedNotice()
    {
        var report = new GateReport
        {
            Status = "passed",
            Solution = "App.slnx",
            GateRules = ["V3080"],
            NotAnalyzedFiles = ["x/A.cs", "x/B.cs"],
            StaleBaselineEntries = 1,
        };

        var text = GateTextFormatter.Format(report);

        Assert.Contains("✓ OpenVulScan gate: passed (vetted rules: 1, baseline: 0 entries)", text, StringComparison.Ordinal);
        Assert.Contains(
            "ℹ 2 changed C# files belong to no project in App.slnx and were not analyzed: x/A.cs, x/B.cs",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "ℹ 1 baseline entry for gate rules no longer reproduce — run 'dotnet ovs baseline prune'",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TextDidNotRunListsFailsMessages()
    {
        var text = GateTextFormatter.Format(new GateReport
        {
            Status = "did-not-run",
            Notice = "the solution failed to load twice: first",
            Fails = ["first", "second"],
        });

        Assert.Contains("  Messages:\n    first\n    second\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void TextDidNotRunListsNonBlockingCompileErrors()
    {
        var text = GateTextFormatter.Format(new GateReport
        {
            Status = "did-not-run",
            Notice = "compile errors exist at HEAD",
            CompileErrors = [new GateCompileError("CS0103", "missing x", "src\\A.cs", 5, 9, false, true)],
        });

        Assert.Contains("  Compile errors:\n", text, StringComparison.Ordinal);
        Assert.Contains(
            "  src/A.cs:5:9 CS0103 missing x (this file has unstaged changes; the gate checks the staged version)\n",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void TextShowsNoticeOnPolicyViolationAndPass()
    {
        var violation = GateTextFormatter.Format(new GateReport
        {
            Status = "policy-violation",
            Notice = "config parse error",
            PolicyViolations = [new PolicyViolation(PolicyViolationKind.BaselineGrew, "b.tsv", null, "d")],
        });
        var passed = GateTextFormatter.Format(new GateReport { Status = "passed", Notice = "policy range unavailable: x" });

        Assert.Contains("ℹ config parse error\n", violation, StringComparison.Ordinal);
        Assert.Contains("ℹ policy range unavailable: x\n", passed, StringComparison.Ordinal);
    }

    [Fact]
    public void TextUnknownStatusThrows()
    {
        Assert.Throws<ArgumentException>(() => GateTextFormatter.Format(new GateReport { Status = "bogus" }));
    }

    [Fact]
    public void TextListsOrphanMatches()
    {
        var report = Blocked(Finding()) with
        {
            OrphanMatches = [new GateOrphanMatch("V3080", "src\\New.cs", 7, "src\\Old.cs")],
        };

        var text = GateTextFormatter.Format(report);

        Assert.Contains(
            "ℹ 1 finding matched baseline entries of files that no longer exist in the index (treated as renames):\n"
            + "  V3080 src/New.cs:7 (baseline: src/Old.cs)\n",
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonContainsSpecFields()
    {
        var report = Blocked(Finding()) with
        {
            Solution = "App.slnx",
            CompileErrors = [new GateCompileError("CS1", "m", "a.cs", 1, 2, true, false)],
            PolicyViolations = [new PolicyViolation(PolicyViolationKind.BaselineGrew, "b.tsv", null, "d")],
            PolicyChangesForReview = [new PolicyViolation(PolicyViolationKind.EnableBlockRemoved, "c.cs", 3, "e")],
            Fails = ["f"],
            NotAnalyzedFiles = ["n.cs"],
            OrphanMatches = [new GateOrphanMatch("V3080", "a\\b.cs", 4, "old\\b.cs")],
        };

        using var doc = await ParseAsync(report);
        var root = doc.RootElement;

        foreach (var name in new[]
        {
            "status", "exitCode", "notice", "remedy", "solution", "gateRules", "baselineEntries", "baselinedCount",
            "newFindings", "compileErrors", "policyViolations", "fails", "staleBaselineEntries", "notAnalyzedFiles",
            "policyChangesForReview", "orphanMatches",
        })
        {
            Assert.True(root.TryGetProperty(name, out _), name);
        }

        Assert.Equal("blocked", root.GetProperty("status").GetString());
        Assert.Equal(1, root.GetProperty("exitCode").GetInt32());
        var finding = root.GetProperty("newFindings")[0];
        foreach (var name in new[]
        {
            "ruleId", "title", "message", "path", "line", "column", "endLine", "endColumn", "snippet",
            "fingerprint", "inChangedFile",
        })
        {
            Assert.True(finding.TryGetProperty(name, out _), name);
        }

        var orphan = root.GetProperty("orphanMatches")[0];
        Assert.Equal("V3080", orphan.GetProperty("ruleId").GetString());
        Assert.Equal("a/b.cs", orphan.GetProperty("path").GetString());
        Assert.Equal(4, orphan.GetProperty("line").GetInt32());
        Assert.Equal("old/b.cs", orphan.GetProperty("baselinePath").GetString());
        var error = root.GetProperty("compileErrors")[0];
        Assert.True(error.GetProperty("blocking").GetBoolean());
        Assert.False(error.GetProperty("hasUnstagedChanges").GetBoolean());
        var violation = root.GetProperty("policyViolations")[0];
        Assert.Equal("baseline-grew", violation.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Null, violation.GetProperty("line").ValueKind);
        Assert.Equal("enable-block-removed", root.GetProperty("policyChangesForReview")[0].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task JsonKeepsNonAsciiUnescaped()
    {
        const string message = "Переменная 'имя' — List<int> & co";
        var report = Blocked(Finding(1, true, "src/Заказы/A.cs") with { Message = message });

        using var stream = new MemoryStream();
        await GateJsonWriter.WriteAsync(report, stream, CancellationToken.None);
        var json = Encoding.UTF8.GetString(stream.ToArray());

        Assert.Contains(message, json, StringComparison.Ordinal);
        Assert.Contains("src/Заказы/A.cs", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\\u", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonEscapesBidiControls()
    {
        var report = Blocked(Finding(1, true, "src/A" + (char)0x2066 + ".cs") with { Message = "a" + (char)0x202E + "b" });

        using var stream = new MemoryStream();
        await GateJsonWriter.WriteAsync(report, stream, CancellationToken.None);
        var json = Encoding.UTF8.GetString(stream.ToArray());

        Assert.DoesNotContain(((char)0x202E).ToString(), json, StringComparison.Ordinal);
        Assert.DoesNotContain(((char)0x2066).ToString(), json, StringComparison.Ordinal);
        Assert.Contains("a\\u202Eb", json, StringComparison.Ordinal);
        Assert.Contains("src/A\\u2066.cs", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task JsonPathsUseForwardSlashes()
    {
        var report = Blocked(Finding(1, true, "src\\Orders\\A.cs")) with
        {
            PolicyViolations = [new PolicyViolation(PolicyViolationKind.SuppressionAdded, "src\\B.cs", 1, "d")],
            NotAnalyzedFiles = ["x\\C.cs"],
        };

        using var doc = await ParseAsync(report);
        var root = doc.RootElement;

        Assert.Equal("src/Orders/A.cs", root.GetProperty("newFindings")[0].GetProperty("path").GetString());
        Assert.Equal("src/B.cs", root.GetProperty("policyViolations")[0].GetProperty("path").GetString());
        Assert.Equal("x/C.cs", root.GetProperty("notAnalyzedFiles")[0].GetString());
    }

    private static async Task<JsonDocument> ParseAsync(GateReport report)
    {
        using var stream = new MemoryStream();
        await GateJsonWriter.WriteAsync(report, stream, CancellationToken.None).ConfigureAwait(false);
        return JsonDocument.Parse(Encoding.UTF8.GetString(stream.ToArray()));
    }
}
