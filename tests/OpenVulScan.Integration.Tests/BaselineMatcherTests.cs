using Xunit;

namespace OpenVulScan.Tests;

public class BaselineMatcherTests
{
    private static readonly Func<string, bool> s_exists = _ => true;

    private static BaselineFinding F(string path, int line, string fp = "AAAAAAAA", string rule = "V3001") =>
        new(rule, path, line, 1, fp);

    private static BaselineEntry E(string path, int line, string fp = "AAAAAAAA", string rule = "V3001") =>
        new(rule, path, line, 1, fp);

    [Fact]
    public void MatchSurvivesLineMoveOfAnyDistance()
    {
        var result = BaselineMatcher.Match([F("a.cs", 250)], [E("a.cs", 10)], s_exists);

        Assert.Empty(result.NewFindings);
        Assert.Single(result.Matched);
        Assert.False(result.Matched[0].IsOrphanMatch);
        Assert.Empty(result.StaleEntries);
    }

    [Fact]
    public void DuplicatesMatchAsMultiset()
    {
        var findings = new[] { F("a.cs", 1), F("a.cs", 2), F("a.cs", 3) };
        var entries = new[] { E("a.cs", 1), E("a.cs", 2) };

        var result = BaselineMatcher.Match(findings, entries, s_exists);

        Assert.Single(result.NewFindings);
        Assert.Equal(2, result.Matched.Count);
        Assert.Empty(result.StaleEntries);
    }

    [Fact]
    public void NearestLineWins()
    {
        var result = BaselineMatcher.Match([F("a.cs", 20)], [E("a.cs", 5), E("a.cs", 18)], s_exists);

        var pair = Assert.Single(result.Matched);
        Assert.Equal(18, pair.Entry.Line);
        Assert.Equal(5, Assert.Single(result.StaleEntries).Line);
    }

    [Fact]
    public void UnconsumedEntriesAreStale()
    {
        var result = BaselineMatcher.Match([], [E("a.cs", 1)], s_exists);

        Assert.Single(result.StaleEntries);
        Assert.Empty(result.Matched);
    }

    [Fact]
    public void OrphanEntryCoversRenamedFile()
    {
        var result = BaselineMatcher.Match(
            [F("src/New.cs", 7)], [E("src/Old.cs", 7)], p => p != "src/Old.cs");

        Assert.Empty(result.NewFindings);
        Assert.True(Assert.Single(result.Matched).IsOrphanMatch);
    }

    [Fact]
    public void OrphanNotUsedWhenEntryPathExists()
    {
        var result = BaselineMatcher.Match([F("src/New.cs", 7)], [E("src/Old.cs", 7)], s_exists);

        Assert.Single(result.NewFindings);
        Assert.Single(result.StaleEntries);
    }

    [Fact]
    public void SamePathPreferredOverOrphan()
    {
        var entries = new[] { E("src/Old.cs", 7), E("src/New.cs", 7) };

        var result = BaselineMatcher.Match([F("src/New.cs", 7)], entries, p => p != "src/Old.cs");

        var pair = Assert.Single(result.Matched);
        Assert.False(pair.IsOrphanMatch);
        Assert.Equal("src/New.cs", pair.Entry.FilePath);
        Assert.Equal("src/Old.cs", Assert.Single(result.StaleEntries).FilePath);
    }

    [Fact]
    public void DifferentFingerprintIsNew()
    {
        var result = BaselineMatcher.Match([F("a.cs", 1, "BBBBBBBB")], [E("a.cs", 1)], s_exists);

        Assert.Single(result.NewFindings);
        Assert.Single(result.StaleEntries);
    }

    [Fact]
    public void EqualDistanceTiesBreakByColumnThenFingerprintRegardlessOfEntryOrder()
    {
        var a = new BaselineEntry("V3001", "a.cs", 5, 2, "AAAAAAAA");
        var b = new BaselineEntry("V3001", "a.cs", 5, 9, "AAAAAAAA");
        var c = new BaselineEntry("V3001", "a.cs", 5, 9, "aaaaaaaa");
        var finding = F("a.cs", 5);

        foreach (var entries in new[] { new[] { a, b, c }, [c, b, a], [b, a, c], [c, a, b] })
        {
            var result = BaselineMatcher.Match([finding], entries, s_exists);

            Assert.Same(a, Assert.Single(result.Matched).Entry);
            Assert.Equal([b, c], result.StaleEntries.OrderBy(e => e.Fingerprint, StringComparer.Ordinal).ToList());
        }

        foreach (var entries in new[] { new[] { b, c }, [c, b] })
        {
            var result = BaselineMatcher.Match([finding], entries, s_exists);

            Assert.Same(b, Assert.Single(result.Matched).Entry);
            Assert.Same(c, Assert.Single(result.StaleEntries));
        }
    }
}
