# Changelog

All notable changes to this project are documented in this file. The format is based on
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [Unreleased]

### Added

- The OpenVulScan repository gates its own commits with the published tool: `ovs` 0.1.0-preview.2
  pinned in `.config/dotnet-tools.json`, gate rule V3004, baseline `.openvulscan/baseline.tsv`.
  Contributors run `dotnet tool restore && dotnet ovs hook install` once after cloning.
- CI job `gate` (`.github/workflows/build.yml`, Ubuntu / Windows / macOS): the pinned
  `dotnet ovs gate --worktree` fails the build on new findings, compile errors or an analysis that did
  not run; on Ubuntu `--policy-range` lists the policy changes of the pushed range (`before..after`)
  or of the PR (merge-base..head) in the job summary for review without failing the job.
- **Vulnerable dependencies.** `analyze` reads NuGet audit results (NU1901–NU1904) from each
  project's `project.assets.json` and lists the vulnerable packages that reach the output in a
  separate section: `Vulnerable dependencies` in `--pretty` (with `, N vulnerable dependencies` in
  the summary), `[VULNERABLE]`/`[AUDIT]` lines in `--format text`, `dependencyVulnerabilities` and
  `dependencyAuditGaps` in JSON, results with NuGet's code as `ruleId` in SARIF. A package kept out of
  the output with `ExcludeAssets` (only `_._` placeholders) is not listed. Vulnerabilities never
  change the exit code.
- **`dependencyAudit`** in `.openvulscan.json` and `analyze --dependency-audit`: `off`, `report`
  (default) or `required`. An incomplete check (NU1900, NU1905, `NuGetAudit=false`,
  `NuGetAuditMode=direct` — the default before net10.0, which skips transitive packages — a restore
  without audit, a `packages.config` project, an unreadable assets file) is a line of the section in
  `report` and analysis failure **V055** in `required` (`analyze` exits 1, the gate exits 2 without a
  retry, `baseline create` refuses). The gate and the `baseline` commands print no section and audit
  only in `required`. In SARIF each vulnerable package carries a `partialFingerprints` entry, so code
  scanning keeps packages of one project apart.
- Claude Code plugin `openvulscan` (`integrations/claude-code/openvulscan`, marketplace
  `.claude-plugin/marketplace.json`, Claude Code 2.1.295+): `PreToolUse` hooks run
  `dotnet ovs guard claude-code` for `Bash`, `PowerShell`, `Edit`, `Write`, `MultiEdit` and
  `NotebookEdit` in repositories with `.openvulscan.json` and fail closed when the tool cannot run;
  the `/openvulscan:fix <class | codes | all>` skill fixes existing findings family by family,
  prunes the baseline and commits through the gate. This repository enables it in
  `.claude/settings.json`; each developer runs
  `claude plugin install openvulscan@openvulscan --scope project` once.

### Fixed

- **V3022 no longer states the opposite constant** (ovs-0td). Constant propagation applies C#
  conversions instead of dropping them: `long x = 5; if (x == 5L)` is always true (was "always
  false"), `double d = 1; if (d / 2 == 0)` is always false (was "always true": the division was
  folded on integers), `char c = 'a'; if (c == 97)` is always true. Explicit, boxing and user-defined
  conversions make the value unknown (`int i = (int)2.7` is no longer taken for 2.7). Equality follows
  C# (`NaN != NaN` is true); user-defined operators, `checked` arithmetic, `nint`/`nuint` and overflowing
  folds (`decimal.MaxValue + 1`, which used to abort the run) are not folded. Writes the constant domain
  did not see are definitions now: `_count++` on an instance field, `out x`/`ref x` arguments
  (`int.TryParse(s, out x)`), deconstruction targets (`(x, _) = (5, 0)`). An equality edge
  (`if (c == 97)`) narrows a variable in its own type (the char `'a'`, not the int 97), or not at all
  when the constant does not convert back exactly.
- **Writes inside lambdas and local functions are no longer ignored** (ovs-huk):
  `int x = 0; Action a = () => x = 1; a(); if (x == 0)` was reported as always true. A local, parameter
  or field of `this` that a lambda or local function writes is now unknown throughout the enclosing
  method, for every data-flow rule (V3022, V3080, ...). This also drops findings on such a variable
  before the lambda is created.
- **Fewer false "always true/false" reports** (ovs-5vh). Nothing is taken as known at the start of a
  `catch`, `when` or `finally`: the `try` block may have stopped anywhere (`bool ok = false; try { Do();
  ok = true; } catch { } if (ok)`). Writes in `finally` are seen. A field of `this` is unknown after
  `await`, `yield return`, a call on another object or delegate, a static call that receives `this` or a
  delegate, a threading primitive (`lock`, `Thread.Sleep`), and a property with a body; `volatile` fields
  and variables with a `ref` alias are never tracked. Writes whose right-hand side branches
  (`x += a ? 1 : 2`, `_ok = s != null && s.Length > 0`) are seen. A parameter or field assigned on some
  paths keeps its unknown entry value on the others. V3022 skips loops with a literal condition
  (`while (true)`, `do { } while (false)`); V3022 and V3063 skip methods whose body contains `#if`.
- The commit gate and the Claude Code guard treat the repo-root `dotnet-tools.json` (the manifest
  `dotnet tool install` creates by default since .NET 10) like `.config/dotnet-tools.json`: the gate
  checks the `openvulscan.cli` pin in each manifest present (exit 2 on a mismatch), and both are
  protected files for the gate policy and the guard. Before, a pin in the root manifest was neither
  checked nor protected.
- Restore warnings are no longer analysis failures. MSBuildWorkspace reports every message the
  design-time build replays from `project.assets.json` as a failure, so NuGet audit warnings
  (NU1900–NU1905: a vulnerable package, even one kept out of the output with `ExcludeAssets="all"`,
  or an unreachable audit source) became V052 and NU1510 became V051. That made `analyze` exit 1,
  `baseline create` refuse, and `ovs gate` exit 2 in any repository with such a package. A failure
  that names a workspace project and whose replayed text is exactly the message of a Warning entry
  in that project's restore log is now a warning; restore errors (for example NU1101), a missing
  SDK and failures that only contain or end with a warning's text are still V051/V052. Vulnerable
  packages that ship and incomplete audits now appear in the new vulnerable-dependency section.

## [0.1.0-preview.2] - 2026-12-10

### Added

- **`ovs analyze --pretty`** — a report for people in the terminal: findings grouped by file (paths
  relative to the current directory when under it), aligned columns, a `(no location)` group, an
  `Analysis failures` section and a summary line. Colour only when writing to a terminal (no
  `--output`, stdout not redirected, `NO_COLOR` unset); control and bidi characters from paths and
  messages are shown as `\uXXXX`. `--pretty` with `--format` is a usage error.

### Changed

- JSON outputs (`analyze --format sarif|json`, `rules list --format json`, `gate --format json`) keep
  non-ASCII text (Cyrillic paths and messages) and `'`, `<`, `>`, `&` as they are instead of
  `\uXXXX`; only the invisible bidi override and isolate controls (Trojan Source) are still written
  as `\uXXXX`.
- SARIF is written indented.

## [0.1.0-preview.1] - 2026-12-10

First release of the `ovs` dotnet tool (`OpenVulScan.Cli`) on nuget.org.

### Added

- **`ovs gate`** — the commit gate for AI coding agents. It analyses exactly what is staged (an
  in-memory overlay makes changed files read as the index; the working tree and the index are never
  modified) with the `gate.rules` of `.openvulscan.json`, and exits 1 when the commit adds findings
  beyond the baseline or compile errors it causes, 3 on a policy violation (added suppressions,
  other silencing routes, protected-file changes, baseline growth), 2 when the analysis cannot be
  trusted (load failure after one retry, unrestored projects, unstaged project files, unknown or
  empty gate rules, an `ovs` version other than the pinned one, compile errors that also exist at
  HEAD, the 9-minute limit) and 0 otherwise, also when nothing gate-relevant is staged or the
  branch has no config; a policy violation stays exit 3 whatever fails after it. Lines the commit
  adds are never suppressed, except lines a merge brings from the other parent. The text report
  goes to stderr; `--format json` writes JSON to stdout or `--output`. `--worktree` analyses the
  checked-out files (CI); `--policy-range <from>..<to>` adds the range's policy changes for review,
  and a range that deletes `.openvulscan.json` (or one that is malformed or has an end git cannot
  resolve, such as an unfetched base in a shallow checkout) is exit 2, never "not adopted". The gate
  always hands the loader an overlay (empty when no C# file differs from HEAD), so a failed MSBuild
  load is exit 2 with the real error, never a silent partial analysis through the
  `compile_commands.json` fallback; `ovs analyze` is unchanged.
- **`ovs guard claude-code`** — a Claude Code `PreToolUse` hook for repositories with `.openvulscan.json`.
  It reads the tool call from stdin and prints a deny decision (UTF-8, no BOM, exit 0 always) for shell
  commands that bypass the gate (`Bash`, `PowerShell`) and for `Edit`/`MultiEdit`/`Write` that touch the
  config, tool pin, baseline, `.git`, hooks, or add silencing markers (`ovs:` directives,
  `[SuppressMessage]`, `auto-generated`, `Compile Remove`) or drop a project from a solution. Input
  it cannot read is denied. Edits are checked against the repository of the edited file (CRLF files,
  newly created files, imports, foreign SDKs and Windows stream or 8.3 names included), and a file
  that lies in the working directory's repository through a link gets that repository's rules too,
  as does the repository the path is written in; a C#/project edit on a network path is judged by
  its silencing markers alone. Where bash and PowerShell read a command differently, both readings
  are checked: a `{` or `}` in argument position, glued script blocks (`%{ … }`,
  `ForEach-Object{ … }`), `a, b` arrays (with and without joining, since a quoted `'x,'` looks the
  same) and Unicode dashes. A PowerShell writer fed by a pipe without a source path of its own
  (`rm -ea 0`, `rm -ErrorAction: x`, `Rename-Item -NewName x`; a Rename-Item or Move-Item piped from
  `Get-ChildItem`/`Get-Item` always) is checked against the items `Get-ChildItem`/`Get-Item` list
  (path arrays, `-Filter`/`-Include` (`-fi` is `-Filter`), `-Recurse` with the leaf as the pattern
  at every depth; more than 64 listings are uncheckable). A writer with `$_` or `${_}`/`${PSItem}`
  in a path, source or destination, in any statement of a `ForEach-Object` block or of any other
  script-block stage (`?`, `where`, `sort`, `group`, `select`, `switch`), is checked against the
  items of every producer on the line (`ForEach-Object` and those stages), and with no producer it
  is uncheckable; more than 64 script-block stages are uncheckable. A `FileSystemInfo` write method
  called on `$_` (`% { $_.Delete() }`, `% Delete`) is uncheckable; read-only members of the
  `Get-ChildItem`/`Get-Item` items (`% { $_.Name }`, `$_.LastWriteTime.ToString()`) are allowed.
  Any other producer, and a writer whose
  path is not a plain word (`Remove-Item ('global.json')`), is denied as uncheckable. `xargs`
  anywhere in the wrapper chain (`sudo xargs rm`) gets the piped words, and `xargs` into
  `sh -c`/`eval` is uncheckable whatever its flags. A brace expansion
  past 64 alternatives is denied unless the word is plain data; `\??\` paths are read as `\\?\`
  (so `\??\UNC\localhost\c$\…` is `c:\…`), and the admin share of any other host, other `??`
  segments and other device paths are denied as uncheckable.
  An existing file is read on the handle in chunks and denied as uncheckable once it passes the 32 MB
  cap (a link, device or growing file has no usable length); a project path that does not sit under
  the repository root as written (a symlinked directory) is judged at the root, so an added escaping
  `Compile`/`Import` is never taken for an in-repo one; the deny reason for a git failure carries
  git's message.
- **`ovs hook install` / `ovs hook uninstall`** — write or remove the git `pre-commit` hook that runs
  `dotnet ovs gate` (it honours `core.hooksPath` and linked worktrees). The hook skips repositories
  without `.openvulscan.json`, exits 2 with `dotnet tool restore` advice when the tool is not
  restored, and a hook it did not write is never overwritten or removed (exit 1).
- **Commit gate documentation** — ADR-005 (`docs/adr/005-agent-commit-gate.md`) records the gate
  decisions, exit-code contract and accepted residual risks; the design spec gains an amendments
  section (A1-A18); the README has a `Commit gate` section (configuration, exit codes, hook setup
  with `ovs hook install` or a Husky.Net/lefthook/pre-commit one-liner, human-only operations).
- **`.openvulscan.json` loader** — `OpenVulScanConfigLoader.Parse` reads the commit-gate config
  (`solution`, `baseline`, `gate.rules`, `exclude`). Comments and trailing commas are allowed;
  unknown properties, wrong types and rooted or `..` paths are rejected with a `ConfigException`
  naming the property; `\` is normalised to `/`.
- **Rule selection** — `analyze` accepts `--rules <codes>` and `--tags <tags>` (comma-separated)
  to run only the listed rules and the rules carrying any listed tag (for example
  `--tags null-safety`). Unknown codes or tags exit 2 before the project is loaded. Rules that
  fail to start are now reported as `V054` ("rule failed to start") instead of being skipped
  silently.
- **Rule titles and tags** — every rule now exposes a human title (read from its diagnostic
  descriptor) and one family tag (`null-safety`, `disposal`, `dead-code`, `always-true-false`,
  `suspicious-expression`, `loops`, `ranges`, `control-flow`, `api-misuse`). `rules list` shows a
  Title column and its JSON output gains `title` and `tags`; both are sorted by rule code. SARIF
  `shortDescription` uses the title.
- **Generated-code skip** — the engine no longer analyzes syntax trees whose header comment (the
  leading trivia of the first token) contains `<auto-generated` or `<autogenerated`, so findings
  are never reported in generated files. The header is the only signal; paths and file names such
  as `obj/` or `.Designer.cs` are not consulted.
- **V3114** — flags an `IDisposable` local created with `new` that is not disposed on all paths
  before the method returns (full leak and partial dispose). Excludes `using` variables and
  resources whose ownership escapes (returned / stored to a field or property / passed as an
  argument / captured by a lambda or local function). CWE-404, Level 2.
- **V3073** — flags `IDisposable` instance fields that a class's `Dispose` method does not dispose
  on all paths (including disposed-on-one-branch-only). CWE-404, Level 0.
- **V3178** — flags invoking a member of, accessing a property/field of, or re-disposing an object
  that is potentially disposed on a reaching path (MAY semantics, "potentially disposed").
  CWE-672, Level 1.
- **ResourceOwnershipLattice** — a three-element chain lattice (`Untracked ⊏ Disposed ⊏ Open`) with
  the leak-dangerous `Open` state as top (⊤), so a partial dispose survives control-flow joins and
  can be reported.
- **`baseline prune`** — removes stale baseline entries (findings that were fixed) of the analysed
  rules and rewrites only entries that follow a renamed file to the finding's new path, line and
  column. Every other row stays byte-identical, so parallel branches still merge. It never adds
  entries; this is the one baseline command an agent may run after fixing findings.
- **Baseline `--rules` / `--tags` and config defaults** — `baseline create|update|prune|diff [path]`
  accept `--rules` and `--tags` (comma-separated) like `analyze`. Without a path they read
  `solution`, `baseline` and `gate.rules` from `.openvulscan.json` (the baseline defaults to
  `.openvulscan/baseline.tsv`, relative to the repository root); `exclude` globs apply too.
  `update` requires `--rules` or `--tags` and appends only new findings of those rules.
  `baseline diff` prints `+ RULE path:line:col` for new findings and `- RULE path:line` for stale
  entries and exits 1 when any finding is new.
- **`ovs` dotnet tool** — the CLI is packaged as the `OpenVulScan.Cli` tool (command `ovs`,
  Apache-2.0, `LICENSE` added), so repositories can pin it in `.config/dotnet-tools.json` and run
  `dotnet ovs gate`; `ovs --version` prints exactly the package version. `eng/smoke-tool.sh` packs,
  installs and runs it, and the `tool-smoke` CI job runs that script.
- **Release workflow** (`.github/workflows/release.yml`) — pushing a `v<semver>` tag that points to
  a commit on `master` builds, tests and runs the tool smoke test with the tag's version in a job
  without credentials, then a `publish` job in the `nuget` environment (required reviewer) pushes
  that package to nuget.org via Trusted Publishing (GitHub OIDC, one-hour key; no stored API key).

### Changed

- **`baseline create --output` renamed `--baseline`** — all baseline commands now share
  `--baseline <file>`; the default comes from `.openvulscan.json`.
- **Baseline v2** — the baseline file now starts with `# OpenVulScan baseline v2`, stores paths
  relative to the git top level with `/`, is sorted ordinally, uses LF line endings, UTF-8 without a
  BOM and carries no timestamp, so it merges cleanly. Legacy files are still read; their paths are
  rebased onto the repository root. A file with merge-conflict markers or a newer version is
  rejected.
- **Multiset baseline matching** — a finding is matched to a baseline entry by rule, path and
  fingerprint at any line distance (the old +-5 line window is gone), each entry covering one
  finding. Entries of a file that no longer exists also cover the same finding in a renamed file.
- **Unrestored projects are a fail** — an SDK-style project loaded without its
  `project.assets.json` (never restored; a design-time build then silently drops package
  references) is reported as V051 `NETSDK1004`, so `ovs analyze` exits 1 and the baseline commands
  exit 2 until `dotnet restore` has run. Standard and artifacts output layouts are recognised.

### Fixed

- **Baseline commands fail safe** — any analysis fail (a missing reference, a rule that failed to
  start) makes `baseline create|update|prune|diff` exit 2 and leave the file untouched. Baseline
  paths must be repo-relative: rooted or `..` rows are rejected in v2 files and dropped in legacy
  files, and findings outside the repository are not written (their number is reported).
  A leading BOM in a baseline file is ignored, and ties between equally distant entries are broken
  by column and fingerprint so results do not depend on row order.
- **Repo-relative include/exclude globs** — `--include` / `--exclude` patterns are matched against
  the path relative to the repository root (the nearest ancestor with `.git`, else the solution
  directory), so `src/**` and `**/*.g.cs` now work. `*` stays inside one path segment, `**` spans
  segments, and a prefix must match whole segments. Findings outside that base match no glob.
  `*` no longer crosses `/` and patterns are anchored at the root: use `**/*.g.cs` (not `*.g.cs`)
  to match at any depth. Duplicate `V054` reports (one per project) collapse into one.
- **Symbol rules own-assembly walk** — symbol rules no longer report referenced projects' symbols
  once per referencing project; `SymbolRuleDispatcher` now visits only the compilation's own
  assembly.
- **Dispose family review fixes** — five false-positive classes closed: the idiomatic null-guarded
  dispose (`if (x != null) x.Dispose();`, early-return guards) is now clean for V3114/V3073 via the
  new `OwnershipNullGuardEdgeRefiner` (a dispose guarded by an unrelated condition still reports);
  V3178 no longer flags a fresh object created in a loop or after reassignment
  (`DisposeStateTransfer` resets to `Live` on declaration/reassignment); the `using (r)` expression
  form over a pre-declared local is excluded from leak tracking; handing a resource to another
  variable (`var s = r;`) counts as an ownership-transfer escape; query expressions count as
  capturing constructs.

### Security

- **MessagePack 3.1.9** — bumped from the vulnerable range (GHSA-qhrr-8q5h-9q3h).

### Notes

- The leak rules count only explicit developer `Dispose()` calls; `using` is treated as disposed by
  construction. Roslyn lowers `using`/`try-finally` into exception (`StructuredExceptionHandling`)
  edges that the forward worklist solver does not traverse, so `DisposeFlow` compensates with a
  finally-dispose pre-filter. Known v1 limitations: a conditional dispose inside a `finally`, the
  virtual `Dispose(bool)`/`base.Dispose()` pattern, factory-created disposables, and `await using`
  are tracked as follow-ups.
