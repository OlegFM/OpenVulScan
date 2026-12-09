using Xunit;

namespace OpenVulScan.Tests;

public class PathGlobTests
{
    [Fact]
    public void DoubleStarMatchesAnyDepth()
    {
        Assert.True(PathGlob.IsMatch("src/a/b.cs", "src/**"));
        Assert.True(PathGlob.IsMatch("src/a.cs", "src/**"));
        Assert.True(PathGlob.IsMatch("a/b/c.g.cs", "**/*.g.cs"));
        Assert.True(PathGlob.IsMatch("c.g.cs", "**/*.g.cs"));
    }

    [Fact]
    public void SingleStarStaysInSegment()
    {
        Assert.True(PathGlob.IsMatch("src/a.cs", "src/*.cs"));
        Assert.False(PathGlob.IsMatch("src/x/a.cs", "src/*.cs"));
    }

    [Fact]
    public void PrefixMustMatchWholeSegment()
    {
        Assert.False(PathGlob.IsMatch("tests/FixturesX/a.cs", "tests/Fixtures/**"));
        Assert.True(PathGlob.IsMatch("tests/Fixtures/a.cs", "tests/Fixtures/**"));
    }

    [Fact]
    public void BackslashesAreNormalised()
    {
        Assert.True(PathGlob.IsMatch(@"src\a\b.cs", "src/**"));
        Assert.True(PathGlob.IsMatch("src/a/b.cs", @"src\**"));
    }

    [Fact]
    public void QuestionMarkMatchesOneNonSeparatorCharacter()
    {
        Assert.True(PathGlob.IsMatch("src/a.cs", "src/?.cs"));
        Assert.False(PathGlob.IsMatch("src/ab.cs", "src/?.cs"));
        Assert.False(PathGlob.IsMatch("src//cs", "src/?cs"));
    }

    [Fact]
    public void MatchingIsAnchoredAndCaseInsensitive()
    {
        Assert.False(PathGlob.IsMatch("x/src/a.cs", "src/**"));
        Assert.True(PathGlob.IsMatch("SRC/A.cs", "src/*.CS"));
    }
}
