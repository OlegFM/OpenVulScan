namespace OpenVulScan;

/// <summary>
/// Pipelines whose items reach a writer other than by binding (ruling R86): a ForEach-Object block that passes
/// <c>$_</c> on as a path (N5), and xargs building a command string from its input (item 7).
/// </summary>
internal static partial class ShellCommandGuard
{
    private static readonly HashSet<string> s_forEachNames = new(StringComparer.OrdinalIgnoreCase) { "foreach-object", "%", "foreach" };

    /// <summary>
    /// N5: a piped ForEach-Object stage ("gci *.json | ForEach-Object { Remove-Item $_ }", read whole in the joined
    /// reading) with a writer whose source word holds <c>$_</c> or <c>$PSItem</c> writes what the stage is fed: that
    /// writer is checked against the producer as if it were piped from it (<see cref="CheckProducer"/>; a Where-Object or
    /// any other producer is uncheckable). <c>$_</c> as data ("-Value $_") is not a path.
    /// </summary>
    private static GuardDecision? EvaluateForEachBlock(
        string programWord, List<string> args, IReadOnlyList<string> producer, string cwd, GuardContext context)
    {
        var brace = programWord.IndexOf('{', StringComparison.Ordinal);
        if (!s_forEachNames.Contains(ShellTokenizer.ProgramName(brace < 0 ? programWord : programWord[..brace])))
        {
            return null;
        }

        // "%{ri $_}": the block's words with its braces taken off.
        var tokens = (brace < 0 ? args : args.Prepend(programWord[(brace + 1)..]))
            .Select(word => word.Trim('{', '}', ';'))
            .Where(word => word.Length > 0)
            .ToList();
        for (var i = 0; i < tokens.Count; i++)
        {
            GuardDeadline.Check();
            var writer = ShellTokenizer.ProgramName(tokens[i]);
            if (!IsPipelineWriter(writer))
            {
                continue;
            }

            var end = tokens.FindIndex(i + 1, token => IsPipelineWriter(ShellTokenizer.ProgramName(token)));
            var writerArgs = tokens.GetRange(i + 1, (end < 0 ? tokens.Count : end) - i - 1);
            var sources = ShellWriteTargets.PowerShellSources(s_pipelineRemovers.Contains(writer) ? "remove-item" : writer, writerArgs);
            if (sources.Exists(IsPipelineItem)
                && CheckProducer(writer, writerArgs.Where(arg => !IsPipelineItem(arg)).ToList(), producer, cwd, context) is { } decision)
            {
                return decision;
            }
        }

        return null;
    }

    // $_, $_.FullName, $PSItem, "$($_.FullName)": the current pipeline item.
    private static bool IsPipelineItem(string word) =>
        word.Contains("$_", StringComparison.Ordinal) || word.Contains("$PSItem", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Item 7: xargs -I / -i / --replace puts its input into the command it builds; when that command runs a command
    /// string (sh -c, pwsh -Command, eval, cmd /c) the input becomes a command line the guard never sees.
    /// </summary>
    private static void CheckXargsReplacement(List<string> words, int program)
    {
        var xargs = words.FindIndex(word => ShellTokenizer.ProgramName(word).Equals("xargs", StringComparison.OrdinalIgnoreCase));
        var replaces = xargs >= 0 && xargs < program && words
            .GetRange(xargs + 1, program - xargs - 1)
            .Exists(word => word.StartsWith("-I", StringComparison.Ordinal) || word.StartsWith("-i", StringComparison.Ordinal)
                || word.StartsWith("--replace", StringComparison.Ordinal));
        // From xargs on: the wrapper walk reaches eval, which the program index has already stepped past.
        if (replaces && ShellTokenizer.RunsCommandLines(words.GetRange(xargs, words.Count - xargs)))
        {
            throw new ShellUncheckableException("xargs builds a command string from its input, which the guard cannot check");
        }
    }
}
