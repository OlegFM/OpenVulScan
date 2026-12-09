namespace OpenVulScan.Tests;

public class RuleMetadataTests
{
    private static RuleRegistry Scan()
    {
        var registry = new RuleRegistry();
        registry.Scan(typeof(AstRulesPlaceholder).Assembly);
        registry.Scan(typeof(DataFlowRulesPlaceholder).Assembly);
        return registry;
    }

    [Fact]
    public void EveryProductionRuleHasTitleAndKnownTags()
    {
        var all = Scan().GetAll();

        Assert.NotEmpty(all);
        foreach (var d in all)
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Title), $"{d.Code} has no title");
            Assert.NotEmpty(d.Tags);
            foreach (var tag in d.Tags)
            {
                Assert.Contains(tag, RuleTags.All);
            }
        }
    }

    [Fact]
    public void TitleComesFromDiagnosticDescriptor()
    {
        var registry = Scan();

        Assert.Equal("Possible null dereference", registry.GetByCode("V3080")!.Title);
        Assert.Equal("Identical sub-expressions", registry.GetByCode("V3001")!.Title);
    }
}
