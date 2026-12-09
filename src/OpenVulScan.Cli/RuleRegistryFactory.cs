using System.Reflection;

namespace OpenVulScan;

internal static class RuleRegistryFactory
{
    public static RuleRegistry CreateFromBaseDirectory()
    {
        var registry = new RuleRegistry();
        var ruleDlls = Directory.GetFiles(AppContext.BaseDirectory, "OpenVulScan.Rules.*.dll");

        foreach (var dll in ruleDlls)
        {
#pragma warning disable CA1031
            try
            {
                var assembly = Assembly.LoadFrom(dll);
                registry.Scan(assembly);
            }
            catch
            {
                // Ignore unloadable assemblies
            }
#pragma warning restore CA1031
        }

        return registry;
    }
}
