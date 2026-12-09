#!/bin/sh
# Smoke test for the 'ovs' dotnet tool: pack, install into a scratch tool path, run.
# Usage: sh eng/smoke-tool.sh [version]
set -eu

cd "$(dirname "$0")/.."
rm -rf artifacts/pkg artifacts/tool artifacts/smoke-nuget
VERSION=${1:-0.0.0-smoke.$(date +%s)}

dotnet pack src/OpenVulScan.Cli/OpenVulScan.Cli.csproj -c Release -o artifacts/pkg "-p:Version=$VERSION"

NUPKG="artifacts/pkg/OpenVulScan.Cli.$VERSION.nupkg"
[ -f "$NUPKG" ] || { echo "missing $NUPKG" >&2; exit 1; }

list_zip() {
    if command -v unzip >/dev/null 2>&1; then
        unzip -l "$1"
    elif command -v python3 >/dev/null 2>&1; then
        python3 -m zipfile -l "$1"
    else
        bsdtar -tf "$1"
    fi
}
LISTING=$(list_zip "$NUPKG")

for proj in src/OpenVulScan.Rules.*/; do
    name=$(basename "$proj")
    echo "$LISTING" | grep -q "$name.dll" || { echo "package lacks $name.dll" >&2; exit 1; }
done
echo "$LISTING" | grep -q "BuildHost-netcore/" || { echo "package lacks BuildHost-netcore/" >&2; exit 1; }

NUGET_PACKAGES="$PWD/artifacts/smoke-nuget" dotnet tool install OpenVulScan.Cli \
    --tool-path artifacts/tool --add-source artifacts/pkg --version "$VERSION"

OVS=artifacts/tool/ovs
ACTUAL=$("$OVS" --version)
[ "$ACTUAL" = "$VERSION" ] || { echo "version mismatch: '$ACTUAL' != '$VERSION'" >&2; exit 1; }

HELP=$("$OVS" --help)
for command in gate hook guard; do
    echo "$HELP" | grep -q "^  $command " || { echo "ovs --help lacks '$command'" >&2; exit 1; }
done
"$OVS" guard claude-code </dev/null | grep -q '"permissionDecision":"deny"' || { echo "guard claude-code did not deny empty input" >&2; exit 1; }

RULES=$("$OVS" rules list --format json)
echo "$RULES" | grep -q '"V3001"' || { echo "rules list lacks V3001" >&2; exit 1; }
echo "$RULES" | grep -q '"V3080"' || { echo "rules list lacks V3080" >&2; exit 1; }
EXPECTED=$(grep -rh --include='*.cs' '\[Rule(' src/OpenVulScan.Rules.* | wc -l | tr -d ' ')
ACTUAL_COUNT=$(echo "$RULES" | grep -o '"V[0-9][0-9]*"' | sort -u | wc -l | tr -d ' ')
[ "$ACTUAL_COUNT" -eq "$EXPECTED" ] || { echo "rule count $ACTUAL_COUNT != $EXPECTED" >&2; exit 1; }

"$OVS" analyze src/OpenVulScan.Configuration/OpenVulScan.Configuration.csproj --format text

echo "smoke OK ($VERSION)"
