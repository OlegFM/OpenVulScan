using Xunit;

namespace OpenVulScan.Tests;

public class RuleSelectionTests
{
    private static readonly string[] s_nullSafety = ["V3027", "V3080", "V3105", "V3148", "V3153", "V3168"];

    [Fact]
    public void ResolveUnionsCodesAndTags()
    {
        var registry = RuleRegistryFactory.CreateFromBaseDirectory();

        var result = RuleSelection.Resolve(registry, ["V3001"], ["null-safety"]);

        Assert.NotNull(result.Codes);
        Assert.Empty(result.UnknownCodes);
        Assert.Empty(result.UnknownTags);
        var expected = new HashSet<string>(s_nullSafety, StringComparer.Ordinal) { "V3001" };
        Assert.True(expected.SetEquals(result.Codes));
    }

    [Fact]
    public void ResolveReportsUnknownCodesAndTags()
    {
        var registry = RuleRegistryFactory.CreateFromBaseDirectory();

        var result = RuleSelection.Resolve(registry, ["V9999"], ["no-such-tag"]);

        Assert.Equal(["V9999"], result.UnknownCodes);
        Assert.Equal(["no-such-tag"], result.UnknownTags);
    }

    [Fact]
    public void ResolveWithNoInputReturnsNullCodes()
    {
        var registry = RuleRegistryFactory.CreateFromBaseDirectory();

        var result = RuleSelection.Resolve(registry, [], []);

        Assert.Null(result.Codes);
        Assert.Empty(result.UnknownCodes);
        Assert.Empty(result.UnknownTags);
    }
}
