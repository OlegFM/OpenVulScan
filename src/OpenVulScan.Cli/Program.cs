using System.CommandLine;

namespace OpenVulScan;

internal sealed class Program
{
    public static async Task<int> Main(string[] args)
    {
        var rootCommand = new RootCommand("OpenVulScan vulnerability scanner");
        rootCommand.AddCommand(new AnalyzeCommand());
        rootCommand.AddCommand(new RulesCommand());
        rootCommand.AddCommand(new BaselineCommand());
        rootCommand.AddCommand(new GateCommand());
        rootCommand.AddCommand(new HookCommand());
        rootCommand.AddCommand(new GuardCommand());
        return await rootCommand.InvokeAsync(args).ConfigureAwait(false);
    }
}
