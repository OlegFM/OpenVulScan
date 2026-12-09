namespace OpenVulScan;

/// <summary>
/// Decides whether a Bash/PowerShell command line may run. Per simple command: assignments (environment tricks) →
/// program → rules for <c>git</c>, the <c>ovs</c> CLI, and file-writing commands. A speed bump for an honest but
/// mistaken agent, not a security boundary: the gate and CI stay authoritative.
/// </summary>
internal static class ShellCommandGuard
{
    private const string Policy =
        "Policy: the pre-commit gate decides what may be committed, and only the human may skip, weaken or reconfigure it. ";

    private const string HookBypassReason =
        "Blocked: this skips or disables the pre-commit hook. " + Policy
        + "Do not bypass the hook. Fix what the gate reports, or stop and tell the human what blocks the commit.";

    private const string EnvironmentReason =
        "Blocked: this sets an environment variable that disables git hooks or injects git configuration. " + Policy
        + "Run the commit without it; if the gate blocks you, stop and tell the human.";

    private const string GateCommandReason =
        "Blocked: this is a human-only gate command (hook uninstall, baseline create/update, changing the pinned tool). "
        + Policy + "Stop and ask the human to run it; the agent may only use 'ovs baseline prune'.";

    private const string ProtectedWriteReason =
        "Blocked: this changes a protected path (gate config, SDK pin, tool manifest, NuGet.config, baseline, git hooks or "
        + ".git internals). " + Policy + "These files are human-owned: restore one with 'git restore -- <path>' if you changed it "
        + "by mistake, otherwise stop and ask the human.";

    private const string PlumbingReason =
        "Blocked: git plumbing that creates commits or moves refs without running the pre-commit hook. " + Policy
        + "Commit with 'git commit' so the gate runs; if that is not possible, stop and ask the human.";

    private static readonly GuardDecision s_hookBypass = new(HookBypassReason);
    private static readonly GuardDecision s_environment = new(EnvironmentReason);
    private static readonly GuardDecision s_gateCommand = new(GateCommandReason);
    private static readonly GuardDecision s_protectedWrite = new(ProtectedWriteReason);
    private static readonly GuardDecision s_plumbing = new(PlumbingReason);

    private static readonly GuardDecision s_uncheckable = new(
        "Blocked: the guard could not check this command. " + Policy + "Ask the human to run it, or split it into simpler commands.");

    private static readonly HashSet<string> s_cdCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "cd", "chdir", "pushd", "set-location", "sl",
    };

    // Every non-option argument is written (removed, moved away, truncated, created).
    private static readonly HashSet<string> s_writeAll = new(StringComparer.OrdinalIgnoreCase)
    {
        "rm", "tee", "chmod", "chown", "truncate", "del", "erase", "ren", "rmdir", "rd",
        "remove-item", "ri", "rename-item", "rni", "set-content", "sc", "add-content", "ac",
        "clear-content", "clc", "out-file", "new-item", "ni",
    };

    // Copy/move/link: the destination is written, and a destination directory receives each source under its own name.
    private static readonly HashSet<string> s_copyMove = new(StringComparer.OrdinalIgnoreCase)
    {
        "cp", "mv", "ln", "copy-item", "move-item", "copy", "move", "cpi", "mi",
    };

    private static readonly HashSet<string> s_envAssigners = new(StringComparer.OrdinalIgnoreCase)
    {
        "export", "set", "declare", "typeset",
    };

    // git config options that only read; the rest (--unset, --add, --edit, ...) may write.
    private static readonly HashSet<string> s_configReadOptions = new(StringComparer.Ordinal)
    {
        "--get", "--get-all", "--get-regexp", "--list", "-l", "--global", "--system", "--local", "--worktree",
        "--show-origin", "--show-scope", "--null", "-z", "--name-only", "--all",
    };

    private static readonly HashSet<string> s_envSetters = new(StringComparer.OrdinalIgnoreCase) { "set-item", "si", "new-item", "ni" };

    private static readonly HashSet<string> s_commitValueOptions = new(StringComparer.Ordinal)
    {
        "--message", "--file", "--author", "--date", "--template", "--reuse-message", "--reedit-message", "--fixup",
        "--squash", "--cleanup",
    };

    private static readonly HashSet<string> s_blockedPlumbing = new(StringComparer.Ordinal)
    {
        "commit-tree", "update-ref", "fast-import", "filter-branch", "filter-repo",
    };

    // PowerShell cmdlets (and aliases) that write their path parameters; their other parameters are data.
    private static readonly HashSet<string> s_powerShellWriters = new(StringComparer.OrdinalIgnoreCase)
    {
        "remove-item", "ri", "del", "erase", "rd", "rename-item", "rni", "ren", "set-content", "sc", "add-content", "ac",
        "clear-content", "clc", "out-file", "new-item", "ni",
    };

    // The guard runs before every agent command: past this much wall time it denies.
    private static readonly TimeSpan s_budget = TimeSpan.FromSeconds(2);

    /// <summary>The deny decision, or null to allow. Fails closed: a command the guard cannot check is denied.</summary>
    public static GuardDecision? Evaluate(string commandLine, GuardContext context) => Evaluate(commandLine, context, s_budget);

    /// <summary>As <see cref="Evaluate(string, GuardContext)"/>, denying once <paramref name="budget"/> of wall time is spent.</summary>
    internal static GuardDecision? Evaluate(string commandLine, GuardContext context, TimeSpan budget)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(context);

        // No program receives a NUL in its arguments, and a path with one is not resolved: fail closed.
        if (commandLine.Contains('\0', StringComparison.Ordinal))
        {
            return s_uncheckable;
        }

        var previous = GuardDeadline.Start(budget);
        try
        {
            return EvaluateCommands(ShellTokenizer.SplitCommands(commandLine), context);
        }
        catch (ShellUncheckableException ex)
        {
            return new GuardDecision($"Blocked: {ex.Message}. {Policy}Ask the human to run it, or split it into simpler commands.");
        }
#pragma warning disable CA1031 // Fail closed: whatever went wrong, a command the guard could not check must not run unchecked.
        catch (Exception)
        {
            return s_uncheckable;
        }
#pragma warning restore CA1031
        finally
        {
            GuardDeadline.Restore(previous);
        }
    }

    private static GuardDecision? EvaluateCommands(IReadOnlyList<IReadOnlyList<string>> commands, GuardContext context)
    {
        var cwd = context.Cwd;
        foreach (var command in commands)
        {
            GuardDeadline.Check();
            var decision = EvaluateCommand(command, ref cwd, context);
            if (decision is not null)
            {
                return decision;
            }
        }

        return null;
    }

    private static GuardDecision? EvaluateCommand(IReadOnlyList<string> tokens, ref string cwd, GuardContext context)
    {
        // Redirection targets are writes (each distinct one checked once); the rest are the command's words.
        var words = new List<string>(tokens.Count);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] is ">" or ">>")
            {
                if (i + 1 < tokens.Count && tokens[i + 1] is not (">" or ">>"))
                {
                    targets.Add(tokens[++i]);
                }
            }
            else
            {
                words.Add(tokens[i]);
            }
        }

        foreach (var target in targets)
        {
            if (GuardedPaths.IsGuardedToken(target, cwd, context))
            {
                return s_protectedWrite;
            }
        }

        // The words are brace-expanded already (the scanner does it, for unquoted braces only). A word past the cap stays
        // as typed; where it may be a path, GuardedPaths fails closed on it.
        var program = ShellTokenizer.FindProgram(words);
        for (var i = 0; i < program; i++)
        {
            if (ShellTokenizer.IsAssignment(words[i]) && IsForbiddenEnvName(words[i][..words[i].IndexOf('=', StringComparison.Ordinal)]))
            {
                return s_environment;
            }
        }

        if (program >= words.Count)
        {
            return null;
        }

        var name = ShellTokenizer.ProgramName(words[program]);
        var args = words.Skip(program + 1).ToList();

        if (words[program].StartsWith("$env:", StringComparison.OrdinalIgnoreCase))
        {
            var assigned = words[program].Contains('=', StringComparison.Ordinal) || (args.Count > 0 && args[0].StartsWith('='));
            var variable = words[program]["$env:".Length..].Split('=')[0];
            return assigned && IsForbiddenEnvName(variable) ? s_environment : null;
        }

        if (s_cdCommands.Contains(name))
        {
            var target = args.Find(a => !a.StartsWith('-'));
            cwd = (target is null ? null : GuardedPaths.Resolve(target, cwd)) ?? cwd;
            return null;
        }

        if (string.Equals(name, "git", StringComparison.OrdinalIgnoreCase))
        {
            return EvaluateGit(args, cwd, context);
        }

        if (IsOvsProgram(words[program], name))
        {
            return EvaluateOvs(name, args);
        }

        return EvaluateOther(name, args, cwd, context);
    }

    // ---- environment ------------------------------------------------------------------------------------------

    private static bool IsForbiddenEnvName(string name) =>
        name.StartsWith("HUSKY", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("GIT_CONFIG_", StringComparison.OrdinalIgnoreCase);

    private static GuardDecision? EvaluateEnvironmentCommand(string name, List<string> args)
    {
        // export NAME=v / set NAME=v (cmd) / declare -x NAME=v
        if (s_envAssigners.Contains(name))
        {
            return args.Any(a => ShellTokenizer.IsAssignment(a) && IsForbiddenEnvName(a[..a.IndexOf('=', StringComparison.Ordinal)]))
                ? s_environment
                : null;
        }

        // setx NAME value
        if (string.Equals(name, "setx", StringComparison.OrdinalIgnoreCase))
        {
            var variable = args.Find(a => !a.StartsWith('-') && !a.StartsWith('/'));
            return variable is not null && IsForbiddenEnvName(variable) ? s_environment : null;
        }

        // Set-Item env:HUSKY 0
        if (s_envSetters.Contains(name))
        {
            return args.Any(a => a.StartsWith("env:", StringComparison.OrdinalIgnoreCase) && IsForbiddenEnvName(a["env:".Length..]))
                ? s_environment
                : null;
        }

        return null;
    }

    // ---- ovs --------------------------------------------------------------------------------------------------

    private static bool IsOvsProgram(string word, string name) =>
        string.Equals(name, "ovs", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "dnx", StringComparison.OrdinalIgnoreCase)
        || word.EndsWith("OpenVulScan.Cli", StringComparison.OrdinalIgnoreCase)
        || word.EndsWith("OpenVulScan.Cli.exe", StringComparison.OrdinalIgnoreCase)
        || word.EndsWith("OpenVulScan.Cli.dll", StringComparison.OrdinalIgnoreCase);

    private static GuardDecision? EvaluateOvs(string name, List<string> args)
    {
        // "baseline {create,a1,...}" past the brace cap: the subcommand cannot be read.
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] is "hook" or "baseline" or "tool" && args[i + 1].Contains('{', StringComparison.Ordinal))
            {
                throw new ShellUncheckableException("the guard could not check a gate subcommand built by brace expansion");
            }
        }

        if (HasSequence(args, "hook", "uninstall")
            || HasSequence(args, "baseline", "create")
            || HasSequence(args, "baseline", "update"))
        {
            return s_gateCommand;
        }

        if (string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase)
            && (HasSequence(args, "tool", "install") || HasSequence(args, "tool", "update") || HasSequence(args, "tool", "uninstall"))
            && args.Any(a => a.Contains("OpenVulScan.Cli", StringComparison.OrdinalIgnoreCase)))
        {
            return s_gateCommand;
        }

        return null;
    }

    private static bool HasSequence(List<string> args, string first, string second)
    {
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (string.Equals(args[i], first, StringComparison.OrdinalIgnoreCase)
                && string.Equals(args[i + 1], second, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    // ---- file-writing commands --------------------------------------------------------------------------------

    private static GuardDecision? EvaluateOther(string name, List<string> args, string cwd, GuardContext context)
    {
        var environment = EvaluateEnvironmentCommand(name, args);
        if (environment is not null)
        {
            return environment;
        }

        if (s_copyMove.Contains(name))
        {
            return ShellWriteTargets.CopyMoveWrites(name, args, cwd, context) ? s_protectedWrite : null;
        }

        IEnumerable<string> written;
        if (s_powerShellWriters.Contains(name))
        {
            written = ShellWriteTargets.PowerShellWritten(name, args);
        }
        else if (s_writeAll.Contains(name))
        {
            // rm is Remove-Item in Windows PowerShell: "rm -Path:global.json" names a path too.
            written = args.Select(a => a.StartsWith('-') ? ShellWriteTargets.PowerShellColonValue(a) : a).OfType<string>();
        }
        else if (ShellWriteTargets.IsInPlaceEditor(name, args))
        {
            written = ShellWriteTargets.FileOperands(args);
        }
        else
        {
            return null;
        }

        return written.Distinct(StringComparer.Ordinal).Any(w => GuardedPaths.IsGuardedToken(w, cwd, context)) ? s_protectedWrite : null;
    }

    // ---- git --------------------------------------------------------------------------------------------------

    private static GuardDecision? EvaluateGit(List<string> args, string cwd, GuardContext context)
    {
        // Global options come before the subcommand; -C changes where relative paths point.
        var i = 0;
        for (; i < args.Count && args[i].StartsWith('-'); i++)
        {
            var option = args[i];
            if (option is "-C" or "-c" or "--config-env" or "--git-dir" or "--work-tree" or "--namespace")
            {
                var value = i + 1 < args.Count ? args[++i] : string.Empty;
                if (option == "-C")
                {
                    cwd = GuardedPaths.Resolve(value, cwd) ?? cwd;
                }
                else if (option is "-c" or "--config-env" && IsHookConfig(value))
                {
                    return s_hookBypass;
                }
            }
            else if (option.StartsWith("--config-env=", StringComparison.Ordinal) && IsHookConfig(option["--config-env=".Length..]))
            {
                return s_hookBypass;
            }
        }

        if (i >= args.Count)
        {
            return null;
        }

        var subcommand = args[i];
        if (subcommand.Contains('{', StringComparison.Ordinal))
        {
            // "git {commit,a1,...} -n" past the brace cap: no git subcommand has a brace.
            throw new ShellUncheckableException("the guard could not check a git subcommand built by brace expansion");
        }

        var rest = args.Skip(i + 1).ToList();
        return subcommand switch
        {
            "commit" => EvaluateCommit(rest, commitCommand: true),
            "merge" or "am" => EvaluateCommit(rest, commitCommand: false),
            "config" => EvaluateConfig(rest),
            "rm" => rest.Contains("--cached", StringComparer.Ordinal) ? null : GuardedPathsAmong(Positionals(rest), cwd, context),
            "mv" => GuardedPathsAmong(Positionals(rest), cwd, context),
            "checkout" => EvaluateCheckout(rest, cwd, context),
            "restore" => EvaluateRestore(rest, cwd, context),
            "replace" => rest.Any(a => a is "-l" or "--list") ? null : s_plumbing,
            "symbolic-ref" => rest.Any(a => a is "-d" or "--delete") || Positionals(rest).Count >= 2 ? s_plumbing : null,
            _ => s_blockedPlumbing.Contains(subcommand) ? s_plumbing : null,
        };
    }

    // "key=value" of -c / --config-env naming a sensitive key.
    private static bool IsHookConfig(string setting) => IsSensitiveConfigKey(setting.Split('=')[0]);

    // The hooks path, aliases, and includes (an included file can set either).
    private static bool IsSensitiveConfigKey(string key) =>
        key.Equals("core.hookspath", StringComparison.OrdinalIgnoreCase)
        || key.Equals("include.path", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("alias.", StringComparison.OrdinalIgnoreCase)
        || key.StartsWith("includeif.", StringComparison.OrdinalIgnoreCase);

    private static GuardDecision? EvaluateCommit(List<string> args, bool commitCommand)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                break;
            }

            if (arg.StartsWith("--", StringComparison.Ordinal))
            {
                // --no-ve is the shortest unambiguous prefix of --no-verify (--no-vi... does not exist).
                if (arg.Length >= "--no-ve".Length && "--no-verify".StartsWith(arg, StringComparison.Ordinal))
                {
                    return s_hookBypass;
                }

                i += s_commitValueOptions.Contains(arg) ? 1 : 0;
            }
            else if (commitCommand && arg.StartsWith('-') && arg.Length > 1)
            {
                // A short-option cluster: 'n' before a value-taking letter is --no-verify; the value ends the cluster.
                for (var k = 1; k < arg.Length; k++)
                {
                    if (arg[k] == 'n')
                    {
                        return s_hookBypass;
                    }

                    // u and S take an optional value glued to the option: the rest of the cluster.
                    if ("uS".Contains(arg[k], StringComparison.Ordinal))
                    {
                        break;
                    }

                    if ("mFcCt".Contains(arg[k], StringComparison.Ordinal))
                    {
                        i += k == arg.Length - 1 ? 1 : 0;
                        break;
                    }
                }
            }
            else if (!commitCommand && arg is "-m" or "-F")
            {
                i++;
            }
        }

        return null;
    }

    // A config command naming a sensitive key is allowed only as a read: the key is the LAST argument and everything
    // before it is a known read option (--file/-f with its value, --file=/--type=/--default= glued, --all of "get") or
    // one leading "get"/"list" subcommand. Anything else (a value, "--", --unset, --add, ...) may write.
    private static GuardDecision? EvaluateConfig(List<string> args)
    {
        if (!args.Any(IsSensitiveConfigKey))
        {
            return null;
        }

        return IsConfigRead(args) ? null : s_hookBypass;
    }

    private static bool IsConfigRead(List<string> args)
    {
        var subcommandSeen = false;
        for (var i = 0; i < args.Count - 1; i++)
        {
            var arg = args[i];
            if (arg is "--file" or "-f")
            {
                i++;
            }
            else if (!subcommandSeen && arg is "get" or "list")
            {
                subcommandSeen = true;
            }
            else if (!s_configReadOptions.Contains(arg)
                && !arg.StartsWith("--file=", StringComparison.Ordinal)
                && !arg.StartsWith("--type=", StringComparison.Ordinal)
                && !arg.StartsWith("--default=", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return args.Count > 0 && IsSensitiveConfigKey(args[^1]);
    }

    // git checkout <tree-ish> [--] <path>: writes the working tree from a rev. HEAD or the index is the allowed restore.
    private static GuardDecision? EvaluateCheckout(List<string> args, string cwd, GuardContext context)
    {
        var separator = args.IndexOf("--");
        string? treeIsh;
        List<string> paths;
        if (separator >= 0)
        {
            treeIsh = args.Take(separator).LastOrDefault(a => !a.StartsWith('-'));
            paths = args.Skip(separator + 1).ToList();
        }
        else
        {
            var positional = args.Where(a => !a.StartsWith('-')).ToList();
            treeIsh = positional.Count >= 2 ? positional[0] : null;
            paths = positional.Skip(1).ToList();
        }

        return treeIsh is not null && !IsHead(treeIsh) ? GuardedPathsAmong(paths, cwd, context) : null;
    }

    // git restore --source=<rev> | -s <rev>: only a rev other than HEAD is a way to rewrite a protected file.
    private static GuardDecision? EvaluateRestore(List<string> args, string cwd, GuardContext context)
    {
        string? source = null;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i].StartsWith("--source=", StringComparison.Ordinal))
            {
                source = args[i]["--source=".Length..];
            }
            else if (args[i] is "--source" or "-s" && i + 1 < args.Count)
            {
                source = args[++i];
            }
            else if (args[i].StartsWith("-s", StringComparison.Ordinal) && args[i].Length > 2 && args[i][1] == 's')
            {
                source = args[i][2..];
            }
        }

        return source is not null && !IsHead(source) ? GuardedPathsAmong(Positionals(args), cwd, context) : null;
    }

    private static bool IsHead(string revision) => revision.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

    private static List<string> Positionals(List<string> args)
    {
        var separator = args.IndexOf("--");
        return args.Where((a, index) => separator >= 0 ? index != separator && (index > separator || !a.StartsWith('-')) : !a.StartsWith('-')).ToList();
    }

    private static GuardDecision? GuardedPathsAmong(IEnumerable<string> paths, string cwd, GuardContext context) =>
        paths.Any(p => GuardedPaths.IsGuardedToken(p, cwd, context)) ? s_protectedWrite : null;
}
