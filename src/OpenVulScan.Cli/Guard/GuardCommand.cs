using System.CommandLine;
using System.CommandLine.Invocation;
using System.Text;

namespace OpenVulScan;

/// <summary>
/// <c>ovs guard claude-code</c>: a Claude Code PreToolUse hook. Reads the hook input from stdin, prints the deny JSON (or
/// nothing) to stdout as UTF-8 without BOM, and always exits 0.
/// </summary>
internal sealed class GuardCommand : Command
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false);

    public GuardCommand()
        : base("guard", "Guards for AI coding agent tool calls")
    {
        var claudeCode = new Command("claude-code", "Claude Code PreToolUse hook: deny gate bypasses and silencing edits");
        claudeCode.SetHandler(async (InvocationContext context) =>
        {
            var stdin = Console.OpenStandardInput();
            await using (stdin.ConfigureAwait(false))
            {
                var stdout = Console.OpenStandardOutput();
                await using (stdout.ConfigureAwait(false))
                {
                    context.ExitCode = await ExecuteAsync(stdin, stdout, context.GetCancellationToken()).ConfigureAwait(false);
                }
            }
        });
        AddCommand(claudeCode);
    }

    internal static async Task<int> ExecuteAsync(Stream stdin, Stream stdout, CancellationToken ct)
    {
        string input;
        using (var reader = new StreamReader(stdin, s_utf8, detectEncodingFromByteOrderMarks: true, bufferSize: -1, leaveOpen: true))
        {
            input = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        var decision = await ClaudeCodeGuard.EvaluateAsync(input, ReadFile, ct).ConfigureAwait(false);
        if (decision is not null)
        {
            var bytes = s_utf8.GetBytes(ClaudeCodeGuard.FormatDeny(decision));
            await stdout.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stdout.FlushAsync(ct).ConfigureAwait(false);
        }

        return 0;
    }

    private static string? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path, s_utf8) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
