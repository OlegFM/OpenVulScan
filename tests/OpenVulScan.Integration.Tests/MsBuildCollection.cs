using Xunit;

namespace OpenVulScan.Tests;

#pragma warning disable CA1515, CA1711 // xUnit requires a public collection definition; the name follows the xUnit convention
[CollectionDefinition(MsBuildCollection.Name, DisableParallelization = true)]
public sealed class MsBuildCollection
{
    public const string Name = "MSBuild";
}
#pragma warning restore CA1515, CA1711
