# Vulnerable NuGet dependencies in the analyze report — design

Approved by the owner on 2026-12-10 (bead ovs-aqr, follow-up of ovs-si4).

## Intent

OpenVulScan 0.1.0-preview.2 reported NuGet audit warnings (NU1900–NU1905) as V052 "workspace
failure": MSBuildWorkspace turns every restore-log message the design-time build replays from
`project.assets.json` into a Failure. That made `analyze` exit 1, `baseline create` refuse and the
commit gate exit 2 ("did not run") in every repository with a vulnerable package, and it flagged
packages the project deliberately keeps out of its output (`<PackageReference … ExcludeAssets="all" />`,
e.g. a transitive `SixLabors.ImageSharp` pulled by PdfSharpCore). ovs-si4 stopped restore warnings
from being load failures; the owner wants the vulnerability signal kept, in its own place.

## Goals

- Vulnerable packages that reach a project's output are listed in a separate "Vulnerable
  dependencies" section of every `analyze` format.
- Packages that ship nothing (all runtime and native assets are the `_._` placeholder) are not listed.
- The section never changes exit codes, the baseline commands or the gate.
- Whether an incomplete check matters is configurable: some users do not need the audit, for others
  it is critical.
- V051/V052 mean real load failures only.

## Non-goals

- Blocking commits that add a vulnerable dependency (ovs-90e).
- Non-restore MSBuild warnings that still become V051/V052 (ovs-4qe).
- Running a restore or querying vulnerability feeds: the data is the last `dotnet restore`'s.

## Approaches

1. **Separate section, exit codes unchanged** — chosen by the owner.
2. Keep V052 for vulnerabilities and skip only packages that ship nothing — rejected: the gate would
   answer 2 on every commit until the package is upgraded, and V052 would keep meaning two things.
3. Section plus a gate block for newly added vulnerable dependencies — deferred (ovs-90e): needs its
   own baseline and policy design.

## Design

**Data.** For each analyzed project, its `project.assets.json` (the file the loader already finds
for the NETSDK1004 check):

- `logs` entries NU1901 (low), NU1902 (moderate), NU1903 (high), NU1904 (critical) with
  `libraryId` and `targetGraphs`. The version comes from the `targets` key `<id>/<version>`; the
  advisory URL is the `https://` link at the end of the message.
- A package is shipped when, in any of the entry's target graphs (all graphs when none are listed),
  its `runtime`, `native` or `runtimeTargets` group has an asset other than `_._`.
- The check is incomplete for a project when its log has NU1900 (vulnerability data could not be
  fetched) or NU1905 (an audit source has no vulnerability data), when
  `project.restore.restoreAuditProperties.enableAudit` is `"false"`, or when the assets file cannot
  be read.

**Setting `dependencyAudit`.** `.openvulscan.json` key (gate, baseline) and
`analyze --dependency-audit` (analyze does not read the config file):

| Value | Section | Incomplete check |
|---|---|---|
| `off` | not built | ignored |
| `report` (default) | built | listed in the section as "check incomplete: …"; exit codes unchanged |
| `required` | built | failure **V055** per project: analyze exits 1, the gate exits 2, baseline commands refuse |

Vulnerabilities themselves never fail any mode.

**Output.**

- text: `<project>: [VULNERABLE] <id> <version> (<severity>) <advisory>` and
  `<project>: [AUDIT] <message>` after the failures.
- pretty: a "Vulnerable dependencies" section after "Analysis failures", grouped by project; the
  summary line gains ", N vulnerable dependencies" only when N > 0.
- json: arrays `dependencyVulnerabilities` and `dependencyAuditGaps`, always present.
- SARIF *(my call)*: one result per vulnerability with rule id NU1901–NU1904 at the project file,
  level `note` (low), `warning` (moderate), `error` (high, critical); one `note` result with rule id
  `DependencyAudit` per incomplete check. Like V05x failures, no driver rule descriptors.
- The gate does not print the section *(my call: no noise on every commit)*; it reacts only to V055.

## Left to the builder

Type and member names, the text of the gap messages, where the section types live (shared by the
loader and the emitters).
