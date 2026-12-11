# ADR-005: Agent Commit Gate — a Pre-Commit Hook That Agents Cannot Talk Their Way Past

**Status:** Accepted

**Date:** 2026-12-09

**Deciders:** OpenVulScan Core Team

**References:**
- `docs/superpowers/specs/2026-12-08-agent-commit-gate-design.md` — design spec (decisions, `ovs gate`, hook, guard, CI), including its `Amendments (2026-12-09 plan)` section
- `docs/superpowers/plans/2026-12-09-agent-commit-gate.md` — implementation plan
- `src/OpenVulScan.Cli/Gate/GateCommand.cs` — the `ovs gate` command
- ADR-001 (architecture overview), ADR-002 (own SARIF emitter)

---

## Context

AI coding agents commit straight to `master` in the repositories we care about. A static
analyzer is only useful there if it runs before the commit, not after a review that never
happens. Three problems make the obvious solution ("run the analyzer in a pre-commit hook and
fail on findings") unworkable:

1. **False-positive noise.** OpenVulScan rules are still being calibrated. A gate that blocks on
   every finding of every rule would block on analyzer mistakes, and legacy code already has
   hundreds of findings.
2. **Bypasses.** An agent that is blocked will try the cheapest way out: a `// ovs:disable`
   comment, a `[SuppressMessage]`, a new baseline entry, an edit to the gate config, a
   different tool version, `git commit --no-verify`. A gate the agent can switch off is not a
   gate.
3. **Silent failure.** If the solution does not load or the SDK is missing, "no findings" means
   "nothing was analyzed". A gate that passes in that state is worse than no gate.

## Decision

`ovs gate` is a command run by a git `pre-commit` hook (agent-neutral), backed by a Claude Code
guard and the same gate in CI. The following decisions shape it.

**1. The agent never suppresses.** Adding an inline suppression, a `[SuppressMessage]` for
OpenVulScan, a baseline entry, or an edit to the gate configuration is a *policy violation*
(exit 3), whatever the agent's reason. If the agent believes a finding is a false positive it
stops and reports; only the human suppresses, baselines or fixes the analyzer. The policy also
covers the quieter routes (disabling files through project items, other protected
configuration), and lines the commit adds are never suppressed, even inside an existing human
suppression range.

**2. A vetted allow-list.** The gate runs only the rules listed in `gate.rules` of
`.openvulscan.json`. A rule enters the list after its precision has been checked. Unknown codes
or an empty list refuse the run (exit 2). Every other rule stays available for on-demand work.

**3. Analyse the index, with an overlay.** The gate analyses what is staged, not the working
tree: changed files are overlaid in memory so the compilation reads the index content. The
working tree and the index are never modified; nothing is stashed and `dotnet restore` is never
run. A commit with no C# or project changes takes a fast path (exit 0), but the policy check
runs first.

**4. Baseline v2 with orphan matching.** Only findings new relative to a committed baseline
block. The baseline (`.openvulscan/baseline.tsv`) is sorted, line-ending and BOM normalised,
free of timestamps, and stores repo-relative paths so it merges cleanly. A finding is matched to
an entry by rule, path and fingerprint at any line distance, each entry covering one finding;
entries of a file that no longer exists also cover the same finding in a renamed file, and such
matches are listed in the report.

**5. Exit-code contract and precedence.**

| Exit | Meaning |
|---|---|
| 0 | pass; also the fast path and "gate not adopted on this branch" (no config) |
| 1 | new findings, or compile errors the commit itself causes |
| 2 | analysis did not run or cannot be trusted |
| 3 | policy violation |

Precedence is 3 over 2 over 1 over 0; findings and violations are always reported together, and
a violation found before a later failure is still reported. Any infrastructure problem (git
failure, load failure after one retry, unrestored projects, unstaged project or evaluation
files, the 9-minute limit, any unexpected exception) is exit 2, never 1. With
`"dependencyAudit": "required"` an incomplete NuGet vulnerability check (V055: NU1900, NU1905,
`NuGetAudit=false`, `NuGetAuditMode=direct`, no audit, `packages.config`, an unreadable assets file)
is also exit 2, without the load retry (the same restore log gives the same result); vulnerable
packages themselves never change the gate's result (blocking new ones is ovs-90e).

**6. Remedies are for the human.** Every remedy the gate prints (restore, bump the pin, edit the
config) is an instruction to the human. The agent does not repair the environment, does not
bypass, and does not commit that change: it leaves the work uncommitted, records the case where
the human will see it, and stops.

**7. A pinned, published tool.** Every repository, OpenVulScan included, pins a published
version of the `ovs` dotnet tool in a repo-root tool manifest: `.config/dotnet-tools.json` or
`dotnet-tools.json`, which `dotnet tool install` creates by default since .NET 10 (both added
2026-12-10, ovs-tri.31). The gate refuses (exit 2) when the running version differs from the pin
in either manifest, and never runs an analyzer built from the code being
committed, so an agent cannot pass by weakening a rule. Changing the pin is a protected-file
change and a human step. In the same commit the human runs
`ovs baseline update --rules <gate.rules>` (plain `update` exits 2: it requires `--rules` or
`--tags`) and then `ovs baseline prune` for entries that disappeared with the new analyzer version.

**8. Amendments.** Details decided while planning and building (restore detection, merges and
cherry-picks, whitespace handling, encodings, submodules, output) are recorded as A1-A18 in the
spec's `Amendments (2026-12-09 plan)` section. They override the spec text where they differ.

**9. Claude Code guard (`ovs guard claude-code`).** A `PreToolUse` hook for the `Bash`,
`PowerShell`, `Edit`, `Write`, `MultiEdit` and `NotebookEdit` tools. It is a speed bump for an
honest-but-mistaken agent, not the authority: the commit gate (exit 3 on protected files), the
`pre-commit` hook and the CI range gate decide. It denies commands and edits that would switch
the gate off or hide findings (`--no-verify`, hook and config edits, git plumbing that writes
commits or refs without hooks, new suppressions, the whole `.config/dotnet-tools.json` and `dotnet-tools.json`).
- *Fail-closed.* Anything the guard cannot check is denied: parse limits, the 2 s time budget per
  shell command (edit decisions are bounded by the caps only), the caps below, unreadable input, any internal error. Caps: input 8 MB, edited text
  32 MB, brace alternatives 64, nesting depth 16, listings, operands and script-block producers
  64 each, link segments 256.
- *Protocol.* It always exits 0. A deny is the `hookSpecificOutput` JSON
  (`permissionDecision: "deny"`) on stdout; an allow prints nothing. No `.openvulscan.json`
  in the repository means allow everything.
- *Hook wiring.* Claude Code treats a hook that exits non-zero or times out as non-blocking
  unless the hook is configured with `onFailure: "block"`, so the hook process itself fails open
  by default. A .NET first-run banner on stdout corrupts the JSON, so the command is
  `DOTNET_NOLOGO=1 dotnet ovs guard claude-code`.

### Alternatives considered

- **Gate on all findings of all rules.** Rejected: blocks on analyzer false positives and
  legacy debt, which pushes agents (and humans) towards bypasses.
- **Allow agents to suppress with a justification.** Rejected: an agent produces a plausible
  justification every time; the gate cannot tell a good one from a bad one.
- **Analyse the working tree.** Rejected: it analyses files that are not part of the commit and
  misses the case where the index differs from the working tree.
- **Run the analyzer built from the repository.** Rejected: a change that weakens a rule would
  gate itself.

## Consequences

**Positive**
- An agent cannot make a commit pass by silencing the analyzer; the only way through is to fix
  the code or to ask the human.
- A broken environment is a loud refusal, not a silent pass.
- Adopting the gate on a legacy repository is cheap: baseline the existing findings, list the
  vetted rules.

**Negative / costs**
- **Latency.** The gate loads the solution on every commit (up to 9 minutes); agents should run
  `git commit` with a 10-minute tool timeout.
- **Human-only operations skip everything.** Suppressing, baselining and changing the rule
  list are done by the human with `git commit --no-verify`, which also skips the findings check
  for that commit. CI re-checks the findings and lists the policy changes for review.
- **Adoption commit.** The commit that adds config, baseline and pin is itself a policy
  violation (exit 3); the human commits it with `--no-verify`, or installs the hook afterwards.

**Accepted residual risks.** The local gate's threat model is an honest-but-mistaken agent, not
an adversary. The CI gate in range mode (`--worktree --policy-range`) is the authority.

- The gate analyses the default (Debug, `net10.0`) configuration only: code and suppressions
  that are active in other configurations (for example `#if !DEBUG`) are not gated.
- A locally packed package carrying the pinned version number would be trusted; CI with a fresh
  package cache is the backstop.
- Files outside the solution are listed in a notice, not analysed.
- User-defined git aliases that skip hooks are not detected.
- Dormant human-written suppressions can be activated by changes that are not suppressions
  themselves: a property that turns on an existing `#if` or conditioned import, `#if NEVER`
  changed to `#if NET`, an added property enabling an unchanged conditioned `<Import Sdk>`.
- Writing a commit id into `MERGE_HEAD` or `CHERRY_PICK_HEAD` (for example after a commit made
  with `git commit-tree`, which runs no hook) makes its lines count as brought by the other
  parent. The Claude Code guard blocks git plumbing; the CI range gate is the backstop.
- Build logic injected by a `PackageReference` (a package's `build/*.targets`) is not inspected,
  and neither are MSBuild inputs such as `Directory.Build.rsp`. Imports and items with
  extensions other than `.props`, `.targets` and `.projitems` are policy violations (an
  imported project file is one too; ruling R49).
- A pre-existing human import of a project file: an escaping `<Compile Include>` that an agent adds
  inside the imported `.csproj` is measured from its own directory, not from the importing project.
- EF migration `*.Designer.cs` files carry an auto-generated header, so an agent commit of a
  migration is a policy violation; the human commits migrations.
- The suppression-marker scanner of the policy is a superset of the engine's parser: an odd
  human-written marker can cause a false block, never a miss.
- `git diff` may refresh stat data of the index (no content, object id or mode change); inside
  the pre-commit hook git already holds `index.lock`.
- In range mode the restore commands name HEAD, and a force-pushed range base becomes a notice,
  not a failure.
- Unrestored-project detection walks the intermediate-assembly directory chain; a repository
  whose `MSBuildProjectExtensionsPath` lies outside it is refused every time (exit 2).
- UTF-16 `0x0A` byte shifts in `--text` diffs are avoided by treating UTF-16/32 files as added
  (amendment A10).
- Design-time builds rewrite `obj/` intermediates on every analysis, as in any IDE; sources and
  the index are never modified.
- Reverting a root commit under the gate exits 2 (there is no `REVERT_HEAD^`).
- Path comparison between git and MSBuild is case-sensitive outside Windows (macOS case and NFD
  differences, a `.slnx` naming a project with different case, directory symlinks): staged text
  may not be overlaid and the lookup of unsuppressible lines may miss (follow-up ovs-tri.30).
- Gitignored MSBuild inputs such as `*.csproj.user` are invisible to the local gate; CI with a
  fresh checkout sees none of them (ovs-tri.30).
- CI range mode does not apply the "added lines are never suppressible" rule to existing human
  suppressions (ovs-tri.30).
- A CI push run without a usable `before` (force push, all-zero SHA) has no policy range, so a
  deleted `.openvulscan.json` there exits 0 as "not adopted"; the pull-request range check
  (`--policy-range <base>..<head>`) catches it.

**Guard residuals** (decision 9; follow-up bead ovs-tri.29). The guard is deliberately not a
full shell parser; a determined agent can pass it, and the commit gate and CI catch the result.
- *Shell grammar not fully modelled:* stdin piped into `{ }` or compound bodies
  (`| { read x; bash; }`); shells reached through variables or `eval` (`bash -c "$l"`, `$SHELL`);
  process substitution, aliases or functions defined on the same line, `source file`; PowerShell
  backtick escapes, and `-EncodedCommand`, which is never decoded; computed paths
  (`Join-Path`, `"$(...)"`); .NET calls and member calls on pipeline items outside the modelled
  set; pipeline producers other than `Get-ChildItem` / `Get-Item`; recursive listings whose
  names are only sampled; globs or braces in directory segments (`rm .open*/baseline.tsv`).
- *Writers outside the listed families:* `dd`, `install`, `rsync`, `awk -i inplace`,
  `python -c`, `node -e`, `find -delete`, `[IO.File]`; working-tree writers fed from git
  objects (`apply`, `checkout-index`, `read-tree -u`, `reset --hard`, `stash`, `cherry-pick`,
  `checkout <rev> -- .`); targets that are a parent directory (`rm -rf .config`); aliases
  already in `.git/config`; `popd` and `cmd /c cd /d` tracking. Content changes to protected
  files still end in exit 3 at commit.
- *Shell writes into another repository* are not tracked; edit tools check both the target
  file's repository and the session repository.
- *A session cwd outside any repository* allows everything for shell tools.
- *Repositories on network shares* (`\\wsl.localhost\...`) are not probed: edits get only the
  path and marker check.
- *`NotebookEdit`* is allowed (not C#).
- *Nested repositories* that did not adopt the gate, and other names of the same machine or
  user share, are not recognised.
- *A FIFO (named pipe) at an edited path* blocks the guard's read; the hook then times out and
  the tool call is allowed (the hook process fails open, decision 9).
- *Known false denies:* literal array producers, `xargs -0 sh -c` loops, `Join-Path`
  destinations. The agent stops and reports; the human decides.
