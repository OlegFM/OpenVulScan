using System.CommandLine;
using System.CommandLine.Invocation;

namespace OpenVulScan;

/// <summary><c>ovs hook install|uninstall</c>: manages the git pre-commit hook that runs <c>dotnet ovs gate</c>.</summary>
internal sealed class HookCommand : Command
{
    public HookCommand()
        : base("hook", "Install or remove the git pre-commit hook that runs the commit gate")
    {
        AddCommand(new HookOperationCommand("install", "Write the pre-commit hook (never overwrites a foreign hook)", install: true));
        AddCommand(new HookOperationCommand("uninstall", "Remove the pre-commit hook written by 'hook install'", install: false));
    }
}

internal sealed class HookOperationCommand : Command
{
    public HookOperationCommand(string name, string description, bool install)
        : base(name, description)
    {
        this.SetHandler(async (InvocationContext context) =>
            context.ExitCode = await ExecuteAsync(
                Directory.GetCurrentDirectory(), install, Console.Out, Console.Error, context.GetCancellationToken())
                .ConfigureAwait(false));
    }

    internal static async Task<int> ExecuteAsync(
        string directory, bool install, TextWriter output, TextWriter error, CancellationToken ct)
    {
        try
        {
            var repo = await GitRepository.OpenAsync(directory, null, ct).ConfigureAwait(false);
            if (repo is null)
            {
                await error.WriteLineAsync("Error: not a git repository.").ConfigureAwait(false);
                return 2;
            }

            var result = install
                ? await HookInstaller.InstallAsync(repo, ct).ConfigureAwait(false)
                : await HookInstaller.UninstallAsync(repo, ct).ConfigureAwait(false);
            await (result.ExitCode == 1 ? error : output).WriteLineAsync(result.Message).ConfigureAwait(false);
            return result.ExitCode;
        }
        catch (Exception ex) when (ex is GitException or IOException or UnauthorizedAccessException)
        {
            await error.WriteLineAsync("Error: " + ex.Message).ConfigureAwait(false);
            return 2;
        }
    }
}
