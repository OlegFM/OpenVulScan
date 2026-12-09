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

    private static readonly HashSet<string> s_cdCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "cd", "chdir", "pushd", "set-location", "sl",
    };

    // Every non-option argument is written (removed, moved away, truncated, created).
    private static readonly HashSet<string> s_writeAll = new(StringComparer.OrdinalIgnoreCase)
    {
        "rm", "mv", "tee", "chmod", "chown", "truncate", "del", "erase", "ren", "rmdir", "rd",
        "remove-item", "ri", "move-item", "move", "mi", "rename-item", "rni", "set-content", "sc", "add-content", "ac",
        "clear-content", "clc", "out-file", "new-item", "ni",
    };

    // Only the destination (the last argument) is written.
    private static readonly HashSet<string> s_writeLast = new(StringComparer.OrdinalIgnoreCase)
    {
        "cp", "ln", "copy-item", "copy", "cpi",
    };

    private static readonly HashSet<string> s_destinationOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "-t", "--target-directory", "-destination",
    };

    private static readonly HashSet<string> s_envAssigners = new(StringComparer.OrdinalIgnoreCase)
    {
        "export", "set", "declare", "typeset",
    };

    // Copy/move: a destination that is a directory receives each source under its own name.
    private static readonly HashSet<string> s_copyMove = new(StringComparer.OrdinalIgnoreCase)
    {
        "cp", "mv", "copy-item", "move-item", "copy", "move", "cpi", "mi",
    };

    private static readonly HashSet<string> s_configWriteOptions = new(StringComparer.Ordinal)
    {
        "--unset", "--unset-all", "--add", "--replace-all", "--rename-section", "--remove-section", "-e", "--edit",
    };

    private static readonly HashSet<string> s_configWriteCommands = new(StringComparer.Ordinal)
    {
        "set", "unset", "edit", "rename-section", "remove-section",
    };

    private static readonly HashSet<string> s_envSetters =new(StringComparer.OrdinalIgnoreCase) { "set-item", "si", "new-item", "ni" };

    private static readonly HashSet<string> s_commitValueOptions = new(StringComparer.Ordinal)
    {
        "--message", "--file", "--author", "--date", "--template", "--reuse-message", "--reedit-message", "--fixup",
        "--squash", "--cleanup",
    };

    private static readonly HashSet<string> s_blockedPlumbing = new(StringComparer.Ordinal)
    {
        "commit-tree", "update-ref", "fast-import", "filter-branch", "filter-repo",
    };

    public static GuardDecision? Evaluate(string commandLine, GuardContext context)
    {
        ArgumentNullException.ThrowIfNull(commandLine);
        ArgumentNullException.ThrowIfNull(context);

        var cwd = context.Cwd;
        foreach (var command in ShellTokenizer.SplitCommands(commandLine))
        {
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
        // Redirection targets are writes; the rest are the command's words.
        var words = new List<string>(tokens.Count);
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i] is ">" or ">>")
            {
                if (i + 1 < tokens.Count && IsGuardedPath(tokens[++i], cwd, context))
                {
                    return s_protectedWrite;
                }
            }
            else
            {
                words.Add(tokens[i]);
            }
        }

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

        var positional = args.Where(a => !a.StartsWith('-')).ToList();
        IEnumerable<string> written;
        if (s_writeAll.Contains(name))
        {
            written = positional;
        }
        else if (s_writeLast.Contains(name))
        {
            // The destination is the last word, or the word after -t / --target-directory / -Destination.
            written = positional.Count == 0 ? [] : [positional[^1]];
            var option = args.FindIndex(a => s_destinationOptions.Contains(a));
            if (option >= 0 && option + 1 < args.Count)
            {
                written = written.Append(args[option + 1]);
            }
        }
        else if (IsInPlaceEditor(name, args))
        {
            written = FileOperands(args);
        }
        else
        {
            return null;
        }

        if (written.Any(w => IsGuardedPath(w, cwd, context)))
        {
            return s_protectedWrite;
        }

        return s_copyMove.Contains(name) && CopiesIntoGuardedPath(positional, cwd, context) ? s_protectedWrite : null;
    }

    // "cp ../tpl/global.json ." writes ./global.json: when the destination is a directory, each source lands in it.
    private static bool CopiesIntoGuardedPath(List<string> positional, string cwd, GuardContext context)
    {
        if (positional.Count < 2)
        {
            return false;
        }

        var destination = positional[^1];
        var destinationPath = GuardedPaths.Resolve(destination, cwd);
        var isDirectory = destination.EndsWith('/') || destination.EndsWith('\\') || destination is "." or ".."
            || (destinationPath is not null && Directory.Exists(destinationPath));
        if (!isDirectory || destinationPath is null)
        {
            return false;
        }

        return positional.Take(positional.Count - 1).Any(source =>
        {
            var fileName = source.TrimEnd('/', '\\')[(source.TrimEnd('/', '\\').LastIndexOfAny(['/', '\\']) + 1)..];
            return fileName.Length > 0 && GuardedPaths.IsGuarded(Path.Combine(destinationPath, fileName), context);
        });
    }

    // The files an in-place editor changes: positionals minus the script (the values of -e / -f, else the first one).
    private static List<string> FileOperands(List<string> args)
    {
        var files = new List<string>();
        var hasScriptOption = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg.StartsWith("--expression=", StringComparison.Ordinal) || arg.StartsWith("--file=", StringComparison.Ordinal))
            {
                hasScriptOption = true;
            }
            else if (arg is "--expression" or "--file" || IsScriptCluster(arg))
            {
                hasScriptOption = true;
                i++;
            }
            else if (!arg.StartsWith('-'))
            {
                files.Add(arg);
            }
        }

        if (!hasScriptOption && files.Count > 0)
        {
            files.RemoveAt(0);
        }

        return files;
    }

    // "-e", "-f", "-ne", "-pe": letters only, ending in the option that takes the script as its next word.
    private static bool IsScriptCluster(string arg) =>
        arg.Length > 1 && arg[0] == '-' && arg[1] != '-' && arg.Skip(1).All(char.IsAsciiLetter) && arg[^1] is 'e' or 'f';

    private static bool IsInPlaceEditor(string name, List<string> args) =>
        (string.Equals(name, "sed", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "perl", StringComparison.OrdinalIgnoreCase))
        && args.Any(a => a.StartsWith("--in-place", StringComparison.Ordinal) || IsInPlaceCluster(a));

    // "-i", "-i.bak", "-pi", "-ni.bak": a short-option cluster (letters before any '.') containing 'i'.
    private static bool IsInPlaceCluster(string arg) =>
        arg.Length > 1 && arg[0] == '-' && arg[1] != '-' && arg.Skip(1).TakeWhile(char.IsAsciiLetter).Contains('i');

    private static bool IsGuardedPath(string token, string cwd, GuardContext context)
    {
        var full = GuardedPaths.Resolve(token, cwd);
        return full is not null && GuardedPaths.IsGuarded(full, context);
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

    // A config command naming a sensitive key is allowed only as a read: the key is the single positional (after an
    // optional "get"/"list" subcommand) and there is no write option or write subcommand.
    private static GuardDecision? EvaluateConfig(List<string> args)
    {
        if (!args.Any(IsSensitiveConfigKey))
        {
            return null;
        }

        var positionals = args.Where(a => !a.StartsWith('-')).ToList();
        if (positionals.Count > 0 && positionals[0] is "get" or "list")
        {
            positionals.RemoveAt(0);
        }

        var isRead = positionals.Count == 1
            && !args.Any(a => s_configWriteOptions.Contains(a) || s_configWriteCommands.Contains(a));
        return isRead ? null : s_hookBypass;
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
        paths.Any(p => IsGuardedPath(p, cwd, context)) ? s_protectedWrite : null;
}
