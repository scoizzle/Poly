#!/usr/bin/env bash
# Compile a .poly to a runnable Minimal API host and start it.
# Usage:
#   scripts/serve-poly.sh <domain.poly> [--port 5201] [--out DIR]
# Foreground: Ctrl-C stops the host.
set -euo pipefail
cd "$(dirname "$0")/.."

POLY=""
PORT="${PORT:-5201}"
OUT=""

while [[ $# -gt 0 ]]; do
  case "$1" in
    --port) PORT="$2"; shift 2 ;;
    --out) OUT="$2"; shift 2 ;;
    -*) echo "unknown flag: $1" >&2; exit 1 ;;
    *) POLY="$1"; shift ;;
  esac
done

[ -n "$POLY" ] && [ -f "$POLY" ] || { echo "usage: scripts/serve-poly.sh <domain.poly> [--port 5201] [--out DIR]" >&2; exit 1; }

OUT="${OUT:-${TMPDIR:-/tmp}/poly-serve}"
rm -rf "$OUT"
mkdir -p "$OUT"

echo "== compile $POLY → $OUT =="
dotnet run --project src/Poly/Poly.csproj -c Release -- build "$POLY" --out "$OUT"

# A host is written only when the document declares 'uses http' and 'uses sqlite'.
PROGRAM="$(find "$OUT" -name Program.cs -print -quit)"
[ -n "$PROGRAM" ] || { echo "no host written: $POLY must declare 'uses http' and 'uses sqlite'" >&2; exit 1; }
HOST="$(dirname "$PROGRAM")"

cat > "$HOST/Demo.csproj" <<'EOF'
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
    <NoWarn>$(NoWarn);CS8618</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="11.0.0" />
    <!-- NU1903 GHSA-2m69-gcr7-jv3q: transitive 2.1.11 is vulnerable; pin past audit. -->
    <PackageReference Include="SQLitePCLRaw.lib.e_sqlite3" Version="2.1.13" />
  </ItemGroup>
</Project>
EOF

echo "== build =="
dotnet build "$HOST/Demo.csproj" --nologo -v q

URL="http://127.0.0.1:${PORT}"
echo "== listen $URL =="
echo "    generated: $HOST"
echo "    demo.http: $HOST/demo.http  (sample bodies may violate constraints — use valid values)"
exec dotnet run --project "$HOST/Demo.csproj" --no-build --urls "$URL"
