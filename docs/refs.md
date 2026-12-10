# References

External sources consulted for decisions and dependency changes.

- **GHSA-qhrr-8q5h-9q3h** — security advisory for MessagePack-CSharp (the `MessagePack` NuGet
  package); fixed in 3.1.9 (2.5.303 on the 2.x line). The repository pins MessagePack 3.1.9
  (commit 083e85a). <https://github.com/advisories/GHSA-qhrr-8q5h-9q3h>
- **NuGet Trusted Publishing** — nuget.org exchanges a GitHub OIDC token (`id-token: write`,
  `NuGet/login@v1`, input `user`, output `NUGET_API_KEY`) for a single-use API key valid for one
  hour; the policy names the repository owner, repository, workflow file and (optionally) the
  environment. Used by `.github/workflows/release.yml`. Observed on 2026-12-10 (run 48495137629): it
  also covers the first push of a new package ID — `OpenVulScan.Cli` 0.1.0-preview.1 was created
  by the workflow, without a stored API key.
  <https://learn.microsoft.com/nuget/nuget-org/trusted-publishing>, <https://github.com/nuget/login>
- **nuget.org API key lifetime** (2026-08-03) — from 2026-08-17 new API keys last at most 30 days;
  keys created earlier expired on 2026-11-01; Trusted Publishing is the recommended path. Reason
  the release workflow does not store a long-lived key.
  <https://devblogs.microsoft.com/dotnet/strengthening-nuget-supply-chain-security-reducing-api-key-lifetime/>
- **NuGet audit** (2026-12-10) — NU1900–NU1905 meaning; `NuGetAuditMode` is `direct` by default
  before net10.0 (transitive packages are not audited); without `<auditSources>` NuGet uses the
  package sources and suppresses NU1905. Basis of the `dependencyAudit` gaps (ovs-aqr).
  <https://learn.microsoft.com/nuget/concepts/auditing-packages>,
  <https://learn.microsoft.com/nuget/reference/errors-and-warnings/nu1905>,
  <https://learn.microsoft.com/dotnet/core/compatibility/sdk/10.0/nugetaudit-transitive-packages>
- **GitHub code scanning SARIF** (2026-12-10) — results without distinct `partialFingerprints` at the
  same location may be merged into one alert; dependency results carry `ovsDependency/v1`.
  <https://docs.github.com/en/code-security/reference/code-scanning/sarif-files/sarif-support>
