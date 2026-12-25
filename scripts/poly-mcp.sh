#!/usr/bin/env bash
# Start `poly mcp` from this checkout: the launcher opencode.jsonc names for poly-local.
#
# `dotnet run --project src/Poly/Poly.csproj -- mcp` pays a full MSBuild up-to-date check
# (~10 s to the first MCP response) on every launch and leaves a `dotnet run` parent
# resident beside the host. This script builds only when a build input is newer than the
# last build it (or restart-poly-mcp.sh) made, then runs the built host directly.
#
# stdout is the MCP channel: build output goes to stderr.
set -euo pipefail

cd "$(dirname "$0")/.."

out=src/Poly/bin/Debug/net11.0
stamp="$out/.poly-mcp-built"

stale() {
    [ -f "$stamp" ] && [ -f "$out/Poly.dll" ] || return 0
    [ -n "$(find src Directory.Packages.props global.json \
        \( -name bin -o -name obj \) -prune -o -newer "$stamp" -type f -print -quit)" ]
}

if stale; then
    # Stamp the start of the build, so an edit made while it runs is still newer next time.
    mkdir -p "$out"
    started=$(mktemp "$out/.poly-mcp-building.XXXXXX")
    trap 'rm -f "$started"' EXIT
    dotnet build src/Poly/Poly.csproj -v q -nologo >&2
    mv "$started" "$stamp"
fi

exec dotnet "$out/Poly.dll" mcp "$@"
