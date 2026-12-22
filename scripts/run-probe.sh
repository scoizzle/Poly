#!/usr/bin/env bash
# Runs one probe domain through the automated discovery pipeline:
#   parse/analyze -> export C# -> Roslyn compile-check
# Usage: scripts/run-probe.sh docs/probes/<name>.poly
# Exits 0 when the export compiles with 0 errors and 0 warnings: a generated
# warning is an export bug, so it fails the gate. What is built is the project
# `poly build` writes, so the gate checks that project too.
set -euo pipefail
cd "$(dirname "$0")/.."

PROBE="${1:?usage: scripts/run-probe.sh docs/probes/<name>.poly}"
[ -f "$PROBE" ] || { echo "probe not found: $PROBE" >&2; exit 1; }

# On macOS mktemp gives /var/..., a symlink to /private/var; MSBuild wants
# the resolved path.
TMP="$(cd "$(mktemp -d)" && pwd -P)"
trap 'rm -rf "$TMP"' EXIT

# poly seeds only the doors a document lists, so the http branch supplies the
# storage and sqlite doors the old --mode all --dbms sqlite flags seeded.
prepare_http_probe() {
  local src="$1" dst="$2" need_storage=0 need_vendor=0
  grep -Eq '^[[:space:]]*uses[[:space:]]+storage([[:space:]]|$)' "$src" || need_storage=1
  grep -Eq '^[[:space:]]*uses[[:space:]]+(sqlite|sqlserver|mysql)([[:space:]]|$)' "$src" || need_vendor=1
  awk -v storage="$need_storage" -v vendor="$need_vendor" '
    { lines[NR] = $0 }
    END {
      at = 0
      for (i = 1; i <= NR; i++)
        if (lines[i] ~ /^[[:space:]]*uses[[:space:]]+/) at = i
      if (at == 0)
        for (i = 1; i <= NR; i++)
          if (lines[i] ~ /^[[:space:]]*domain[[:space:]]/) { at = i; break }
      if (at == 0) at = 1
      for (i = 1; i <= NR; i++) {
        print lines[i]
        if (i == at) {
          if (storage == 1) print "uses storage"
          if (vendor == 1) print "uses sqlite"
        }
      }
    }' "$src" > "$dst"
}

SOURCE="$PROBE"
if grep -Eq '^[[:space:]]*uses[[:space:]]+http([[:space:]]|$)' "$PROBE"; then
  SOURCE="$TMP/probe.poly"
  prepare_http_probe "$PROBE" "$SOURCE"
fi

echo "== Exporting $PROBE =="
dotnet run --project src/Poly/Poly.csproj -c Release -- build "$SOURCE" --out "$TMP/out"

PROJECT="$(find "$TMP/out" -mindepth 2 -maxdepth 2 -name '*.csproj' -print -quit)"
[ -n "$PROJECT" ] || { echo "no project produced" >&2; exit 1; }

echo "== Compile-check (every emitted file) =="
dotnet build "$PROJECT" --nologo -v q -p:TreatWarningsAsErrors=true -p:NuGetAudit=false
echo "errors: 0, warnings: 0"
