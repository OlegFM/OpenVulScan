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

    // Hook input larger than this is denied unread.
    private const int MaxInputBytes = 8 * 1024 * 1024;

    internal static async Task<int> ExecuteAsync(Stream stdin, Stream stdout, CancellationToken ct)
    {
        GuardDecision? decision;
        try
        {
            var input = await ReadInputAsync(stdin, ct).ConfigureAwait(false);
            decision = input is null
                ? new GuardDecision("the tool call is too large for the guard to read")
                : await ClaudeCodeGuard.EvaluateAsync(input, ReadFile, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
#pragma warning disable CA1031 // A hook must never fail open: whatever goes wrong, the tool call is denied.
            decision = new GuardDecision($"guard could not check the tool call ({ex.GetType().Name})");
#pragma warning restore CA1031
        }

        if (decision is not null)
        {
            var bytes = s_utf8.GetBytes(ClaudeCodeGuard.FormatDeny(decision));
            await stdout.WriteAsync(bytes, ct).ConfigureAwait(false);
            await stdout.FlushAsync(ct).ConfigureAwait(false);
        }

        return 0;
    }

    // Null when the input exceeds MaxInputBytes.
    private static async Task<string?> ReadInputAsync(Stream stdin, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stdin.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxInputBytes)
            {
                return null;
            }

            await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
        }

        return s_utf8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    // Null only when the file does not exist; any other failure propagates and the guard denies.
    private static string? ReadFile(string path) => ReadFile(path, EditGuard.MaxText);

    // Read on the handle in chunks and stopped as soon as the cap is exceeded: the length of a symbolic link, a device or a
    // growing file says nothing about what a read would return.
    internal static string? ReadFile(string path, long maxBytes)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new ShellUncheckableException("the existing file is too large for the guard to check");
            }

            buffer.Write(chunk, 0, read);
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, s_utf8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}
