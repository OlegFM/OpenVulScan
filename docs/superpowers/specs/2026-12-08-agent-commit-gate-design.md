# Agent commit gate — design

**Date:** 2026-12-08. **Status:** Accepted (approved by the user 2026-12-09). Builder check done (3 reviewers).
**Related beads:** ovs-74f (MessagePack restore break, prerequisite), ovs-pb0.9 (GitHub Action),
ovs-l0e.5 (FP-rate metrics), ovs-xwx.7 (incremental analysis), ovs-2yp (flaky MSBuild load).

## 1. Intent

OpenVulScan should be part of AI-assisted development. When a coding agent commits C# code,
the analyzer checks exactly what is being committed. If the commit introduces new problems,
the commit is refused and the findings go back to the agent, which must fix the code and
commit again. Legacy problems are left alone unless the human explicitly asks the agent to
fix them.

Who it serves: the author's own C# repositories (OpenVulScan itself first — dogfooding) and,
later, any C# repository. The first agent is Claude Code, but the gate itself lives in git and
must work for any agent (Codex, Cursor, Copilot) and for human commits.

Why this shape: a gate at commit time is the single point every change passes through; agents
already see the output of `git commit`, so a git hook needs no agent-specific plumbing to
"hand the findings to the agent". Agent-specific code is only needed to stop the agent from
cheating (bypassing the hook or silencing findings) and to drive the on-demand fix mode.

## 2. Decisions made with the user

1. **Trigger:** pre-commit. Not per-edit.
2. **What blocks:** only findings that are new relative to a baseline file committed in the repo.
3. **On-demand mode:** legacy findings are fixed only when the human explicitly asks — one class
   of errors, several, or everything. Fixed entries are then pruned from the baseline.
4. **The agent never suppresses.** No new `// ovs:` suppression comments, no new
   `[SuppressMessage]` for OpenVulScan, no new baseline entries, no gate bypass
   (`--no-verify` and friends), no edits to the gate configuration. Even rules that look
   unimportant must be satisfied by changing the code. If the agent cannot fix a finding
   (an analyzer false positive), it stops and reports the case to the human with a minimal
   code example. Only the human suppresses, baselines, or fixes the analyzer.
5. **Analysis did not run** (solution fails to load, SDK missing): the commit is blocked with a
   distinct "analysis did not run" message; the agent reports to the human and does not try to
   repair the environment. A gate that silently passes when broken is not a gate.
6. **Architecture:** git pre-commit hook running `ovs gate` (agent-neutral) + a Claude Code
   plugin (anti-bypass guard + on-demand fix skill) + the same gate in CI as a backstop.
7. **Rule scope:** the gate enforces only *vetted* rules — an allow-list in the repo config.
   A rule enters the list after its precision has been checked; the list grows with
   calibration. All other rules remain available in on-demand mode.
8. **Distribution:** preview versions of the `ovs` dotnet tool are published to nuget.org.
   Every repo, OpenVulScan included, pins a published version; the gate never runs the analyzer
   built from the code being committed (so an agent cannot pass by weakening a rule).
9. **Residual risk accepted:** commits go straight to master, so enforcement is the local hook
   plus the Claude Code guard. CI fails on findings and *reports* policy changes (new
   suppressions, baseline entries, config changes) for the human to review; it does not try to
   tell human-approved suppressions from bypasses. No PR/branch-protection workflow.

## 3. Goals, non-goals, anti-goals

**Goals**
- `git commit` of C# changes runs the gate and blocks on new findings from vetted rules,
  on compile errors in the committed snapshot, and on newly added suppressions/baseline entries.
- The gate analyzes the commit snapshot (the git index), not the working tree.
- Findings are reported in a form an agent can act on: rule id, rule title, repo-relative
  location, message, the offending source line, and the policy ("fix the code, never suppress").
- A Claude Code plugin that blocks known bypass routes and provides an on-demand fix workflow.
- Works on Windows, Linux, macOS (git for Windows ships `sh`).

**Non-goals (this design)**
- Per-edit analysis (Semgrep/Sonar style). Too slow today (11–34 s per run); revisit as an add-on
  once incremental analysis (ovs-xwx.7) exists.
- An MCP server. The CLI is enough for both modes.
- Plugins/hooks for other agents (Cursor, Codex, Copilot, Gemini). The git gate already covers
  them; their own anti-bypass guards can come later.
- Branch protection / PR-only workflow (decision 9).
- Any LLM inside the analyzer.
- SARIF upload to GitHub Code Scanning (ovs-pb0.9 covers it).

**Anti-goals — failure even if it technically works**
- The gate blocks on findings the agent cannot legitimately fix: legacy findings that merely
  moved, duplicate reports, noisy rules, findings in generated code.
- The gate passes silently when the analysis broke.
- The agent learns to pass the gate by silencing it instead of fixing code.
- The gate touches the user's working tree (no stash/checkout dance; it must never lose
  unstaged work).
- The gate is so slow or flaky that people disable it.
- The agent starts "fixing" legacy findings on its own initiative during unrelated work.

## 4. Facts this design rests on (recon 2026-12-08)

Measured on OpenVulScan itself (warm machine, Release CLI, MessagePack audit bypassed via
`-p:NuGetAudit=false`; raw data in the session scratchpad, not committed):

| Run | Wall time | Findings |
|---|---|---|
| `analyze OpenVulScan.slnx` | 24–34 s | 1201 (169 unique) |
| `analyze src/OpenVulScan.Core/OpenVulScan.Core.csproj` | 11–13 s | 68 |
| `rules list` (process startup) | 0.15 s | — |

- **Duplicates:** `SymbolRuleDispatcher` walks `_compilation.GlobalNamespace` with an
  `IsInSource` filter, which also visits source of *referenced projects* in the same workspace.
  A Core finding is reported once per referencing project (up to 16 copies).
- **Generated code is analyzed:** 20 V3009 findings sit in MessagePack-generated `*.g.cs` under
  `src/OpenVulScan.Cache/obj/`.
- **Noise:** of 4 hand-checked findings (V3025, V3038, V3009 on `return [target]`, V3080) all 4
  were false positives. Unique findings by rule: V3009 98, V3038 42, V3022 7, V3013 6, V3080 6,
  V3142 4, V3025 4, V3004 1, V3001 1.
- **Exit codes:** every rule reports `DiagnosticSeverity.Warning`; `analyze` returns 1 only for
  Error-severity findings or analysis fails, so today it returns 0 with 1201 findings.
- **Baseline today** (`BaselineFile`, `BaselineFilter`, `BaselineCommandHandler`):
  tab-separated `rule, path, line, column, fingerprint`; fingerprint = first 8 hex of SHA-256 of the
  whitespace-normalized flagged line. Paths are relative to the analyzed solution's folder.
  `--suppress` matches rule+path+fingerprint within ±5 lines, but `baseline create/update/diff`
  use an exact key including line and column — inconsistent; inserting >5 lines above a legacy
  finding makes it "new". The file has a `# Generated:` timestamp and culture-sensitive sort
  (churn on every write). Baseline commands ignore analysis fails. No prune operation.
- **Suppression grammar** (`InlineSuppressionParser`): `// ovs:disable|disable-next-line|
  disable-block|enable-block [V1,V2]`. A bare directive with no codes suppresses *all* rules
  (a bare `disable-block` to end of file). Trailing text breaks it silently:
  `// ovs:disable V3080 reason` parses the code as `"V3080 reason"`. `[SuppressMessage]` needs
  category exactly `"OpenVulScan"`; the common `"V3080:Title"` checkId form matches nothing.
  The project `CLAUDE.md` wrongly documents the syntax as `// VOVS:disable`.
- **Loader:** `ProjectLoader` disposes the `MSBuildWorkspace` before returning;
  `LoadedProject` exposes only `Compilation`. Substituting document text needs the `Solution`.
- **Rules:** 33 rules, all `RuleCategory.GeneralAnalysis`. Each has a `DiagnosticDescriptor`
  with a real Title/MessageFormat, but `RuleDescriptor`, `rules list` and SARIF rule objects do
  not expose the title. No way to run a subset of rules (`GetByCode` exists, unused).
- **Packaging:** `OpenVulScan.Cli` is not packable as a dotnet tool; the command name `ovs` is
  not defined anywhere. Rule assemblies are plain `ProjectReference`s and do land in
  `bin/*/net10.0` (CLAUDE.md's "OutputItemType=Analyzer" claim is wrong).
- **Config:** `OpenVulScan.Configuration` is an empty placeholder.
- **This repo:** git 2.47 locally; `core.hooksPath` is set to an absolute `.git\hooks` path;
  no pre-commit hook exists. `.claude/settings.json` already has SessionStart/PreCompact hooks
  (`bd prime`). Beads commits `.beads/issues.jsonl` frequently — those commits contain no C#.
- **Claude Code** (docs, verified): PreToolUse hooks can deny Bash and Edit/Write calls and the
  reason is shown to the model (`hookSpecificOutput.permissionDecision: "deny"` +
  `permissionDecisionReason`, or exit 2 + stderr); Bash handlers can be narrowed with
  `"if": "Bash(git commit *)"` (best-effort, the script must re-check `tool_input.command`);
  Edit exposes `old_string`/`new_string`, Write exposes `content`; command hooks on Windows run
  in Git Bash by default; a timed-out PreToolUse hook does not block unless
  `"onFailure": "block"` (v2.1.295+). Deny rules are "not a security boundary".
- **Agents do bypass hooks:** documented case of Claude Code using `--no-verify` and other
  bypasses (anthropics/claude-code#40117). Known bypass forms: `--no-verify`, `git commit -n`,
  `git -c core.hooksPath=…`, changing `core.hooksPath`, deleting the hook, `HUSKY=0`-style env.
- **Prior art:** Semgrep, SonarQube and Snyk ship Claude Code plugins that scan after edits and
  feed findings back; none ships a baseline-aware pre-commit gate that also forbids suppressions.

## 5. Approaches considered

1. **Git pre-commit hook + Claude Code guard plugin + CI backstop — chosen.** Every commit passes
   through git, whoever makes it; the plugin closes the bypass routes of the agent we use; CI
   catches what slipped past a local hook. Most work, but each part is useful on its own.
2. **Claude Code plugin only** (PreToolUse hook intercepts `git commit` and runs the analysis).
   Simpler to distribute, but commits from IDEs, humans and other agents go unchecked, and all
   enforcement depends on one agent's hook system. Rejected.
3. **Analysis after every edit** (Semgrep/Sonar style). Fastest feedback, but 11–34 s per run
   would stall the agent. Deferred until incremental analysis exists; then it is an add-on to (1).

## 6. Design

### 6.1 Overview

```
git commit ──> .git/hooks/pre-commit ──> dotnet ovs gate
                                            │ policy checks (suppressions, baseline, config)
                                            │ load solution, overlay index content
                                            │ run vetted rules ─> suppressions ─> baseline
                                            ▼
                         exit 0 pass │ 1 blocked: findings │ 2 did not run │ 3 policy violation

Claude Code plugin: PreToolUse guard (Bash, Edit, Write) ──> dotnet ovs guard claude-code
                    skill /openvulscan:fix <class | codes | all>
CI: dotnet ovs gate --worktree  (+ report of policy changes in the PR range)
```

The work is delivered in stages; each stage is usable on its own.

### 6.2 Stage 0 — prerequisites

1. **ovs-74f:** bump MessagePack so `dotnet restore` passes again.
2. **Duplicate reports:** symbol rules must report only symbols declared in the compilation's
   own assembly (e.g. walk `compilation.Assembly.GlobalNamespace` or check
   `SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly)`).
   Test: a two-project solution where A references B reports B's finding exactly once.
3. **Generated code:** exclude generated sources from analysis — files under `obj/` (gitignored
   build output) and files whose header carries an `<auto-generated>` marker. Not by file name
   (`*.Designer.cs` of EF/WinForms carry the header anyway; a name rule would be a silencing
   route). Must cover the MessagePack-generated files. Adding an `<auto-generated>` marker to a
   tracked file is a policy violation (6.3, step 3).
4. **Docs fixes:** correct the suppression syntax and the rule-assembly packaging claim in
   `CLAUDE.md`.
5. **Vetting report.** After 2–3, run `analyze` on OpenVulScan and triage every unique finding of
   every rule that fires (TP / FP / borderline, one line of reasoning each). Output:
   `docs/quality/gate-vetting-2026-12.md` with per-rule counts and a proposed allow-list.
   **The human approves the initial allow-list.** Criterion for the proposal: no confirmed false
   positive among the triaged findings and at least one true positive or a clear, narrow rule
   definition. Rules with no findings on OpenVulScan stay out until there is evidence
   (Phase 6 corpus, ovs-l0e). A small initial list is acceptable — the infrastructure matters
   more than coverage at first.

### 6.3 Stage 1 — engine: `ovs gate`

**Configuration** — `.openvulscan.json` at the git top level, committed:

```json
{
  "solution": "OpenVulScan.slnx",
  "baseline": ".openvulscan/baseline.tsv",
  "gate": { "rules": ["V3001", "V3022"] },
  "exclude": ["tests/Fixtures/**"]
}
```

- **The config's presence means "this branch has adopted the gate".** If `.openvulscan.json` is
  absent from the commit snapshot, the gate passes with a one-line notice ("gate not adopted on
  this branch"). This keeps branches and worktrees that predate the gate working (the hook lives
  in the shared hooks directory and fires everywhere). Deleting the config is a config change and
  therefore a policy violation, so this is not a way to switch the gate off. *(My call.)*
- The hook script itself checks for the config before calling `dotnet ovs`; if the config exists
  but the tool cannot start (not restored), the hook exits 2 with "run `dotnet tool restore`".
- Unknown rule codes or an empty `gate.rules` → exit 2.
- Globs are matched against repo-relative `/`-separated paths (today's `MatchesGlob` anchors on
  absolute paths, so `src/**` never matches — fix or replace it).

**Command:** `ovs gate [--format text|json] [--output <file>] [--worktree]`. Default analyzes the
index; `--worktree` analyzes the checked-out files (CI). Run from anywhere inside the repo; the
gate `cd`s to the git top level so `global.json` applies to MSBuildLocator.

**Algorithm**

1. Resolve the git top level, config, solution. Read staged changes with
   `git diff --cached --name-status -z` (honours `GIT_INDEX_FILE`, so `git commit -a` and
   `git commit <paths>` work).
2. **Fast path:** if no staged path is a `*.cs`, project/solution/MSBuild file (`*.csproj`,
   `*.slnx`, `*.sln`, `*.props`, `*.targets`, `global.json`, `Directory.Packages.props`), or a
   protected file (below) → exit 0 without loading anything. (Beads and docs commits stay
   instant.)
3. **Policy checks** (cheap, before analysis) → exit 3 on any violation. *(Detection rules are
   my call, chosen to be strict and simple; they follow the user's "never suppress" decision.)*
   The check works on **diff lines**, not on counts: a line is "added" if it is in the index but
   not in HEAD. During a merge (`MERGE_HEAD` exists) a line counts as added only if it is absent
   from **every** parent, so human-approved changes arriving from the other branch are not
   flagged.
   - *Suppressions:* any added line in a `*.cs` file that contains an `ovs:` directive (any
     command, including `enable-block`, and malformed ones such as `// ovs:disable V3080 reason`
     or `// ovs:disable=V3080`), or a `SuppressMessage` attribute with category `OpenVulScan`.
     Any **removed** `ovs:enable-block` line (removing it widens the block to end of file).
     Moving an existing suppression is therefore also a violation — moves are human work.
   - *Other silencing routes:* an added `<auto-generated` marker in a tracked `*.cs`; an added
     `<Compile Remove=` or `Exclude=` in a `*.csproj`/`*.props`/`*.targets`.
   - *Protected files:* any staged change to `.openvulscan.json` (including its deletion),
     `.config/dotnet-tools.json` (the tool pin) or `global.json`.
   - *Baseline:* the baseline may only shrink: the multiset of `(rule, fingerprint)` in the index
     must be a sub-multiset of HEAD's. Path/line rewrites of existing entries are allowed (that is
     what `prune` does after renames, 6.3.2); new `(rule, fingerprint)` pairs are not.
   - *Hook tampering* is out of the gate's reach (git never commits `.git/hooks`); the plugin
     guards it (6.5).
4. **Load with an index overlay.** `ProjectLoader` gains an optional overlay
   `IReadOnlyDictionary<string fullPath, string? text>` (null = remove) applied to the
   `Solution` after `OpenSolutionAsync` and before `GetCompilationAsync`
   (`WithDocumentText` / `RemoveDocument`; projects keep cross-references because compilations
   come from the patched `Solution`). The overlay is:
   - files with unstaged changes (`git diff --name-status -z`, worktree vs index): the index
     blob (`git show :path`), or removal if the file is not in the index;
   - untracked files (`git ls-files --others --exclude-standard -z`): removal.
   Gitignored files (e.g. generated sources) stay as they are on disk.
   Unstaged changes to project/solution/MSBuild files cannot be overlaid (MSBuild reads them from
   disk) → exit 2 with "stage or stash the project-file changes". The working tree is never
   modified.
   **The gate never runs `dotnet restore`** (no network, no writes to `obj/`). Before loading it
   checks that every project has `obj/project.assets.json` newer than its project file; if not
   → exit 2 with "run `dotnet restore`". *(My call.)*
5. Run only the gate rules (rule filter, see below) on every project.
6. **Fails and compile errors.** Load failures, missing SDK, V051/V052 → retry the load once
   (ovs-2yp shows transient MSBuildWorkspace failures), then exit 2. Compile errors: the gate
   takes **all** Error-severity compiler diagnostics (not only today's V053 subset) and splits
   them by location *(my call)*:
   - errors in files changed by the commit → blocking, exit 1, own section listed first — broken
     code is something the agent can fix;
   - errors only in files the commit did not touch → exit 2 ("pre-existing breakage or
     environment problem — tell the human"); the agent must not "fix" them by mutilating code.
7. Apply existing suppressions (those already in HEAD are legitimate, human-made), then the
   baseline (6.3.2), then `exclude` globs. What remains are new findings → exit 1 — **anywhere
   in the solution**, including files the commit did not touch (the user's decision: an
   inter-procedural finding caused by the change may surface in an untouched caller). Drift that
   is not caused by the commit is prevented by process, not by the gate: a tool-version bump
   comes with a re-baseline in the same human commit (6.4), and the baseline must reproduce
   identically on every OS (CI checks it; a difference is an OpenVulScan bug).
8. Info line (non-blocking): number of baseline entries for gate rules that no longer reproduce,
   with the command to prune them.

**Exit codes**

| Code | Meaning | What the agent does |
|---|---|---|
| 0 | Pass (fast path, or gate not adopted on this branch) | — |
| 1 | New findings and/or compile errors in files the commit changed | Fix the code, commit again |
| 2 | Analysis did not run (load failure, missing SDK, not restored, tool not restored, unstaged project files, unknown/empty gate rules, compile errors only in untouched files) | Stop, follow 6.8 |
| 3 | Policy violation (suppression added/moved/widened, other silencing route, protected file changed, baseline growth) | Revert that change; if the agent cannot, follow 6.8 |

If both 1 and 3 apply, report both and exit 3.

**Output (text, to stderr — what the agent sees):**

```
✗ OpenVulScan gate: commit blocked — 2 new issues (vetted rules: 7, baseline: 12 entries)
  V3080 Possible null dereference                     src/Orders/OrderService.cs:42:17
        Possible null dereference of 'customer'
        > var name = customer.Name;
  V3114 IDisposable object is not disposed before return   src/Io/Exporter.cs:88:9
        ...
Policy: fix the code and commit again. Do not add suppressions, do not edit the baseline or
.openvulscan.json, do not bypass the hook. If you believe a finding is an analyzer false
positive, stop and show the human the finding and a minimal code example.
```

Long outputs are capped (builder picks the limit) with a count of the rest. `--format json`
writes a machine-readable report: `status`, `exitCode`, `solution`, `gateRules`,
`baselinedCount`, `newFindings[] {ruleId, title, message, path (repo-relative, '/'), line, column,
endLine, endColumn, snippet, fingerprint}`, `compileErrors[]`, `policyViolations[]`, `fails[]`,
`staleBaselineEntries`. Errors never go into the JSON stream as plain text.

#### 6.3.1 Rule metadata and filtering

- Expose each rule's **title** (from its `DiagnosticDescriptor`; one source of truth, with a test
  that every registered rule has one) and **tags** (families such as `null-safety`, `disposal`,
  `dead-code`, `suspicious-expression`, `loops`, `ranges`; taxonomy is the builder's call, seeded
  from rule names and `RulesMap.xml`).
- `rules list --format json` emits `code, title, tags, level, cwe, category`. SARIF rule objects
  get the title as `shortDescription` (today they carry the CLR type name).
- `--rules V3080,V3114` and `--tags null-safety` on `analyze`, `baseline create|update|prune`;
  the gate uses `gate.rules` from config. Filtering happens before rule instantiation in
  `RuleScheduler`. Unknown codes/tags → exit 2.

#### 6.3.2 Baseline v2

- Location from config (default `.openvulscan/baseline.tsv`). Contains entries **for gate rules
  only**. Promoting a rule to the gate = add it to `gate.rules` + `ovs baseline update --rules
  Vxxxx` (human).
- Format: header line with a format version; tab-separated `rule, path, line, column,
  fingerprint`; paths relative to the **git top level** with `/`; ordinal sort; UTF-8 without BOM;
  no timestamp (stable diffs). Version-1 files (solution-relative paths) are still readable.
- **One matcher** shared by the gate, `--suppress`, `diff` and `prune`: group by
  (rule, path, fingerprint) as a multiset; each finding consumes the unconsumed entry with the
  nearest line. Unconsumed findings are new; unconsumed entries are stale (fixed). Line moves
  of any distance no longer create "new" findings.
- **Renames and moved code** *(my call)*: matching first prefers an entry with the same path;
  if none is left, a finding may consume an **orphan** entry — same rule and fingerprint, whose
  path no longer exists in the snapshot. This handles renames and extracted classes in the rename
  commit, in every later commit and in CI, without history walks. `prune` rewrites orphan paths
  to where the finding now lives (allowed by the baseline policy: the `(rule, fingerprint)`
  multiset does not grow). Accepted risk: an orphan could cover a genuinely new finding with the
  same rule and the same normalized line text in another file.
- Known limitation (accepted): editing the flagged line itself changes the fingerprint, so the
  legacy finding becomes new. If the agent touched that line, it owns the finding.
- Commands: `create` (human), `update --rules` (human; adds), `prune [--rules]` (removes stale
  entries for the analyzed rules only; refuses if the analysis had fails; allowed for the agent),
  `diff` (same matcher). All baseline commands fail (exit 2) on analysis fails instead of writing a
  truncated baseline.

#### 6.3.3 ADR

ADR-005 "Agent commit gate": the policy (never suppress, vetted-rule gate, index analysis,
exit-code contract) and its consequences.

### 6.4 Stage 2 — distribution and hook install

- **Tool package:** `OpenVulScan.Cli` becomes a dotnet tool: `PackAsTool`, `ToolCommandName=ovs`,
  `RollForward=Major`. A pack → install → run smoke test confirms the rule DLLs and the
  `BuildHost-*` folders are in the package and rules are discovered.
- **Publishing to nuget.org (decision 8):**
  - Package metadata: `PackageId` (builder checks availability on nuget.org; e.g.
    `OpenVulScan.Cli` or `OpenVulScan.Tool`), `Authors`, `RepositoryUrl`, `PackageReadmeFile`,
    `PackageLicenseExpression=Apache-2.0`. The repo has **no LICENSE file** today although
    `ANALYZER_PLAN.md` §12 fixes Apache 2.0 for code — add `LICENSE` (Apache-2.0) first.
  - Versions: SemVer preview, `0.1.0-preview.N`.
  - Release workflow: pushing a tag `v*` runs a GitHub Actions job — restore, build, test, pack,
    `dotnet nuget push` with an API key from the `NUGET_API_KEY` repository secret. Creating the
    nuget.org account/API key and the secret is the human's step; the first push to nuget.org
    happens only after the human confirms.
  - Before the first release, a pack → install-from-folder → run smoke test (6.4 above).
- **Consumers** pin it in a local tool manifest (`.config/dotnet-tools.json`) and call
  `dotnet ovs`; `dotnet tool restore` fetches it from nuget.org on any machine and in CI.
- **Dogfooding on OpenVulScan:** the hook and CI run the *pinned published* tool, not the in-repo
  build, so an agent cannot pass the gate by weakening a rule and analyzer work in progress does
  not gate its own commits. Updating the pin is a deliberate human step (with re-baseline, below).
- **`ovs hook install` / `ovs hook uninstall`:** writes a POSIX `sh` pre-commit script
  (config check, then `exec dotnet ovs gate`) with a marker comment into
  `$(git rev-parse --git-path hooks)` — respects `core.hooksPath` (this repo sets it to an
  absolute path). If a foreign pre-commit hook exists, do not overwrite; print how to chain it.
  Idempotent. Husky.Net / lefthook / pre-commit users get a documented one-liner instead of a
  dependency.
- **Only `pre-commit` is installed** *(my call)*. Conflict-free merges (`pre-merge-commit`),
  fast-forwards, rebases (including `git pull --rebase`) and cherry-picks replay commits that
  were already gated when they were made; CI covers combinations. A merge that had conflicts and
  is finished with `git commit` does run `pre-commit`, and the merge rule of step 3 applies.
- **Tool-version bump** (human): update the pin and run `ovs baseline update` for the gate rules
  in the same commit, so findings that appear or disappear with the new analyzer version do not
  land on the next agent commit.

### 6.5 Stage 3 — Claude Code plugin

**Layout:** plugin at `integrations/claude-code/openvulscan/` (`.claude-plugin/plugin.json`,
`hooks/hooks.json`, `skills/fix/SKILL.md`); marketplace manifest at the repo root
`.claude-plugin/marketplace.json`. Consumer repos add the marketplace and enable the plugin in
their committed `.claude/settings.json` (`extraKnownMarketplaces`, `enabledPlugins`); each
developer installs once.

**Guard — `dotnet ovs guard claude-code`.** The guard logic lives in the CLI (C#, xUnit-tested,
no Node dependency, ~0.15 s per call). Hooks pipe the PreToolUse JSON to it on stdin; it answers
with `permissionDecision: "deny"` + reason, or nothing. If the tool cannot start, the hook
**fails closed** (`"onFailure": "block"`) with "run `dotnet tool restore`".

Denied for the agent:

| Tool | Denied when |
|---|---|
| Bash / PowerShell | `git commit` with `--no-verify` or `-n`; `git -c core.hooksPath=…`; `git config … core.hooksPath`; commands touching the hook file; `ovs hook uninstall`; `ovs baseline create`/`update`; env overrides that disable hooks (e.g. `HUSKY=0`); commands that write the baseline or config via shell (redirection, `sed -i`, `rm`) |
| Edit / Write (MultiEdit, NotebookEdit if their fields allow) | new text adds an `ovs:` directive, a `SuppressMessage` attribute with category `OpenVulScan`, an `<auto-generated` marker, or `<Compile Remove=`/`Exclude=` in project files; old text removes an `ovs:enable-block`; any change to `.openvulscan.json`, `.config/dotnet-tools.json`, `global.json` or the hook file; any direct edit of the baseline (the agent changes it only through `ovs baseline prune`) |

Each deny reason restates the policy and, for suppressions, tells the agent to fix the code or
stop and report a false positive. The guard is best-effort, not a security boundary; the gate
and CI stay authoritative.

**Skill `fix`** (`/openvulscan:fix <class | codes | all>`; also model-invoked, but its
description restricts it to explicit human requests to fix existing findings):
1. Map the request to rule codes via `dotnet ovs rules list --format json` (titles + tags); show
   the human the mapped codes and the finding counts before changing code.
2. Run `dotnet ovs analyze --rules … --format json` on the working tree.
3. Fix rule by rule (or family by family); re-run until clean for those rules.
4. `dotnet ovs baseline prune --rules …`, then commit through the gate (one commit per family).
5. Never suppress. A finding that cannot be fixed by a correct code change is an analyzer false
   positive: stop, report the finding with a minimal repro (ready to become an OpenVulScan
   snapshot test), and continue with the others only if the human agrees.

No extra skill for handling a blocked commit: the gate output itself carries the policy, so it
works for any agent.

### 6.6 Stage 4 — CI backstop

- A job runs `dotnet ovs gate --worktree` on the checked-out commit against the committed
  baseline: fails on new findings, compile errors, or "did not run".
- It also **reports** (does not fail) the policy changes in the pushed range (`before..after` for
  pushes, base..head for PRs) — added suppressions, added baseline entries, protected-file
  changes — in the job summary (`$GITHUB_STEP_SUMMARY`) for the human to review (decision 9).
  CI cannot tell a human-approved suppression from an agent's, so it informs rather than blocks.
- For OpenVulScan itself: a job in `.github/workflows/build.yml` (one OS is enough). For
  consumers: part of `openvulscan/action` (ovs-pb0.9).

### 6.7 How the human does the human-only things

Suppressing, baselining, changing the gate rule list: edit, then commit with
`git commit --no-verify` (the policy check would otherwise refuse the commit). CI still checks
findings for that commit and lists the policy changes for review. The Claude Code guard stops the
agent from using the same route.

### 6.8 What the agent does with work the gate will not let through

Applies to exit 2, exit 3 that the agent cannot resolve by reverting its own change, and a
finding the agent believes is a false positive *(my call)*:
- Do not bypass, do not commit that change, do not push it. Leave the changes uncommitted in the
  working tree (never discard them).
- Record the case where the human will see it: in repos using beads, a `bd` issue with the gate
  output, the finding, and a minimal code example (ready to become an OpenVulScan snapshot
  test); otherwise in the chat.
- Tell the human and stop work on that change; unrelated work may continue.
- The OpenVulScan `CLAUDE.md` session-completion protocol ("work is not done until push
  succeeds… retry until it succeeds") gets an explicit exception for this case — otherwise it
  pushes the agent towards a bypass.
- In OpenVulScan itself the agent may fix the false-positive rule as separate analyzer work, but
  the blocked change still waits for the human (a new tool version and pin bump, or removing the
  rule from `gate.rules`).

## 7. Testing

- **Unit:** baseline matcher (moves of any distance, duplicates as multiset, orphan matching
  after renames, stale detection, path rewrite by prune); baseline policy (rewrite allowed,
  new pair refused); suppression-line detector (each directive form, malformed directives,
  moved suppression, removed `enable-block`, `SuppressMessage`, `<auto-generated`,
  `<Compile Remove=`), including the merge rule (line present in one parent → not added);
  config parsing and errors; guard decisions as a table of commands/edits → allow/deny;
  exit-code mapping; compile-error split (changed vs untouched files).
- **Integration** (`tests/OpenVulScan.Integration.Tests`, no parallelism for MSBuildWorkspace
  classes): a temp git repo fixture with a two-project solution. Scenarios: clean commit passes;
  new finding blocks; legacy finding moved 10+ lines does not block; partially staged file — a
  bug only in unstaged lines does not block, a bug in staged lines blocks; untracked file with a
  bug is ignored; staged deletion; rename keeps legacy findings baselined in the rename commit
  and in the next C# commit; added suppression → 3; moved suppression → 3; baseline growth → 3;
  config change or deletion → 3; no config on the branch → 0 with notice; unrestored project →
  2; unstaged `.csproj` change → 2; load failure → 2; docs-only commit takes the fast path;
  compile error in a changed file → 1, only in an untouched file → 2; conflicted merge bringing a
  human suppression from the other parent → not a violation; the working tree is byte-identical
  after every run.
- **Duplicates fix:** snapshot/integration test as in 6.2.
- **Plugin:** `claude plugin validate`; guard behavior covered by the C# table tests.
- **Dogfood:** install the hook on OpenVulScan and use it.

## 8. Constraints

- .NET 10, `TreatWarningsAsErrors`, `AnalysisLevel=latest-all`, single `OpenVulScan` namespace,
  central package management (repo conventions).
- No new runtime dependencies for consumers beyond the .NET SDK and git (no Node, Python, Go).
- The gate must not modify the working tree or the index.
- Gate latency budget: no worse than a full `analyze` of the solution (24–34 s on OpenVulScan);
  docs-only commits are instant.

## 9. Left to the builder

- Generated-code detection mechanism; duplicate-fix implementation detail.
- Tag taxonomy and per-rule tag assignment.
- Exact JSON schema field names beyond the list above; output length cap.
- Exact guard pattern list (must cover the bypass forms listed in section 4).
- Retry policy details (at most one retry).
- File/class layout inside the CLI; whether config parsing lives in `OpenVulScan.Configuration`.

## 10. Risks and follow-ups

- **Latency.** 24–34 s per C# commit on OpenVulScan. Follow-ups: analyze only projects with
  changed documents plus their dependents; incremental cache (ovs-xwx.7/.8); later per-edit
  feedback.
- **Guard coverage.** Shell commands are unbounded; the guard catches known forms only. The gate
  and CI remain the real enforcement.
- **Fingerprint brittleness** when the flagged line itself is edited (accepted, see 6.3.2).
- **Small initial allow-list** until Phase 6 calibration (ovs-l0e) produces precision data.
- **Flaky MSBuild loads** (ovs-2yp) would show up as exit 2; one retry mitigates.

## Amendments (2026-12-09 plan)

Decided while planning and building. Where they differ from the text above, the amendments win.
See ADR-005 (`docs/adr/005-agent-commit-gate.md`).

- **A1 Restore detection.** §6.3 step 4 compared `project.assets.json` mtime with the project
  file. A no-op `dotnet restore` (and `git checkout`/`pull`) leaves the assets file older
  forever, so that rule would stick at exit 2. As built: design-time builds skip
  `ResolvePackageAssets` when the assets file is missing, so NETSDK1004 never appears on its
  own. The Frontend loader reports every SDK-style project with no `project.assets.json` in the
  intermediate-assembly directory chain as fail `V051` (the message contains `NETSDK1004`). The
  gate refuses (exit 2) without retry; the fix, for the human, is `dotnet restore --force` (a
  plain restore no-ops on a corrupt assets file). Side effect: `ovs analyze` and `ovs baseline`
  also refuse unrestored SDK projects, package-free ones included.
- **A2 Other parents.** Conflicted `cherry-pick` and `revert` also run pre-commit.
  `CHERRY_PICK_HEAD` and `REVERT_HEAD^` count as other parents like `MERGE_HEAD`, and the
  other-parent exemption covers protected files and baseline growth too, not only suppression
  lines.
- **A3 Added lines are never suppressed.** A finding whose start line the commit adds (every
  line of an added file) is reported even inside an existing human suppression range
  (class-level `[SuppressMessage]`, an open `disable-block`). Same principle as the baseline:
  the agent owns the lines it writes.
- **A4 Enable-block pairing.** Removing an `ovs:enable-block` is allowed only when the
  `disable-block` it closes (paired as `InlineSuppressionParser` pairs them) is removed in the
  same commit; any other removal is a violation.
- **A5 Compile errors in untouched files.** If the commit changes no project or build file, the
  gate recompiles with HEAD text for the staged files; errors that vanish at HEAD are caused by
  the commit, so exit 1 (the agent fixes them). Errors that also exist at HEAD are exit 2.
- **A6 Tool pin.** Only the `openvulscan.cli` entry of `.config/dotnet-tools.json` is protected;
  other tools may be added. The gate refuses (exit 2) when the running `ovs` version differs
  from the pinned one.
- **A7 Not-analyzed files.** Staged C# files that belong to no loaded project are listed in a
  notice; they do not change the exit code.
- **A8 Excluded paths.** Policy checks skip paths matched by the config's `exclude` globs
  (human-owned; findings there are dropped anyway). Protected files and the configured baseline
  are always policy-checked, whatever `exclude` says.
- **A9 Whitespace.** Unified diffs use `--ignore-all-space` (`-w`), so re-indenting a human
  suppression is not "adding" it and 0-to-N indentation changes (a file-scoped namespace
  conversion) do not count as added lines. Because `-w` hides whitespace edits inside a line,
  the gate refines git's line sets: an unchanged-line pair whose trimmed texts differ counts as
  changed (added and removed).
- **A10 Unicode line breaks and encodings.** Files whose old or new text contains a lone CR,
  U+0085, U+2028 or U+2029, or that are UTF-16/32, are treated as added files by the policy and
  the unsuppressible-line set (git's and Roslyn's line numbers would differ). Renames from an
  excluded path or from another kind of file are treated as added too.
- **A11 Policy before the fast path.** The policy check runs on every commit before the "no C#
  or project changes" fast path, because symlinks and gitlinks are violations whatever the file
  kind.
- **A12 Violations are never lost.** A violation found before a later failure (deadline, git
  error, load failure) is still reported, and exit 3 wins over 2.
- **A13 HEAD comparison must be trustworthy.** The compile-only HEAD re-analysis (A5) refuses
  (exit 2) when it reports a load fail or loads no documents; the error comparison counts
  duplicates.
- **A14 Merges and cherry-picks.** Lines a merge brings from the other parent keep human
  suppressions: a line is unsuppressible only when it is added relative to HEAD and to every
  other parent. Rename pairings and files where git and Roslyn line numbers differ keep all
  lines unsuppressible.
- **A15 Orphan matches are reported.** A finding matched to a baseline entry of a file that no
  longer exists in the index (treated as a rename) is listed in the report (`orphanMatches`).
- **A16 Submodules.** All git change listings use `--ignore-submodules=none`, so `ignore = all`
  in `.gitmodules` cannot hide a gitlink.
- **A17 Unstaged evaluation files.** Tracked `NuGet.config`, `Directory.Build.*`,
  `Directory.Packages.props`, `global.json` and similar files with unstaged edits make the gate
  refuse, like unstaged project files.
- **A18 Output.** The did-not-run report lists load messages and all compile errors; `Notice`
  prints for every status; an unknown status is an internal error.
- **A19 Claude Code guard as built (§6.5).** `ovs guard claude-code` is a speed bump; the commit
  gate's exit 3, the hook and the CI range gate decide. Differences from §6.5:
  - git plumbing that writes refs or objects without running hooks is denied (`commit-tree`,
    `update-ref`, `replace`, `fast-import`, `filter-branch`, `filter-repo`, `symbolic-ref`), as are
    writes to any path with a `.git` segment; `hash-object`, `mktree`, `read-tree` and
    `update-index` stay allowed.
  - Both the session repository and the target repository (the nearest existing ancestor of an
    edited file) are checked; either deny wins.
  - The whole `.config/dotnet-tools.json` is protected, not only the `ovs` pin (tools are added
    with `dotnet tool install`).
  - Fail-closed with a 2 s time budget per decision: anything it cannot check (parse limits,
    caps, internal errors) is denied. It always exits 0; a deny is JSON on stdout.
  - The hook command is `DOTNET_NOLOGO=1 dotnet ovs guard claude-code`; the first-run banner
    would otherwise corrupt the JSON.
  - Residuals (shell grammar, other repositories, network shares, cwd outside a repository)
    are listed in ADR-005, "Guard residuals".
