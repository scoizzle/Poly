#!/usr/bin/env bash
# Rebuild poly and kill the running host so opencode relaunches the
# poly-local MCP with the new build. Closes the dogfood loop end-to-end:
# fix -> test -> restart -> verify via MCP (no manual rebuild/restart step).
#
# Usage: scripts/restart-poly-mcp.sh
# After it finishes, the next poly-local MCP tool call reconnects (opencode may
# need a one-time /mcp reload in the TUI if it does not auto-reconnect).
set -euo pipefail

cd "$(dirname "$0")/.."

echo "== Building poly (the only MCP host: poly mcp) =="
dotnet build src/Poly/Poly.csproj -v q

echo "== Killing running MCP host processes =="
# The opencode launcher, `dotnet run --project ... src/Poly/Poly.csproj -- mcp`.
# The literal `-- mcp` suffix keeps a `poly check` dev run out of the match.
pkill -9 -f 'dotnet run --project [^ ]*src/Poly/Poly.csproj -- mcp' 2>/dev/null || true
# The compiled host — a tight pattern so it also catches orphaned instances left
# over from earlier sessions (PPID 1, spinning). The `Poly/bin` anchor plus the
# `$` keeps an installed `poly mcp` tool from a different client out of it.
# The compiled binary path is unchanged since slice 14, so a host started from
# the pre-rename build is still matched.
pkill -9 -f 'Poly/bin.* mcp$' 2>/dev/null || true

sleep 1

if pgrep -f 'Poly/bin.* mcp$' >/dev/null 2>&1; then
    echo "Warning: an MCP host is still running; kill it manually before the next restart." >&2
    exit 1
fi

echo "== Done. Reconnect the poly-local MCP via /mcp in the opencode TUI (opencode does not auto-restart a killed local MCP mid-session). =="
