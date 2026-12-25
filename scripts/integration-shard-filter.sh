#!/usr/bin/env bash
# Prints the --treenode-filter for one Poly.IntegrationTests CI shard, or the shard names with --list.
# Usage: scripts/integration-shard-filter.sh <shard>|--list
#
# The integration suite is bound by its concurrency caps (TestParallelLimit 4, ChildProcessGate 2),
# not by the runner's cores, so a second runner roughly halves its wall time. The shards split the
# namespace under Poly.IntegrationTests by its first letter: D, M and Q (DomainModeling, Mcp,
# Quality) on one, the root namespace and every other letter on the other. Every namespace lands
# on exactly one shard whatever it is called, and Quality's [DependsOn] on DomainModeling.Packs
# stays on one runner. Hosting's child-process tests share NotInParallel keys and run nearly one
# at a time (about 190 s in CI run 51757047678), so they get a runner of their own; Mcp runs at
# full width next to DomainModeling (about 105 s + 65 s).
set -euo pipefail
shards=(domainmodeling-mcp hosting)
case "${1:-}" in
  --list)
    printf '%s\n' "${shards[@]}"
    ;;
  domainmodeling-mcp)
    echo '/*/(Poly.IntegrationTests.D*)|(Poly.IntegrationTests.M*)|(Poly.IntegrationTests.Q*)/*/*'
    ;;
  hosting)
    echo '/*/(Poly.IntegrationTests)|(Poly.IntegrationTests.A*)|(Poly.IntegrationTests.B*)|(Poly.IntegrationTests.C*)|(Poly.IntegrationTests.E*)|(Poly.IntegrationTests.F*)|(Poly.IntegrationTests.G*)|(Poly.IntegrationTests.H*)|(Poly.IntegrationTests.I*)|(Poly.IntegrationTests.J*)|(Poly.IntegrationTests.K*)|(Poly.IntegrationTests.L*)|(Poly.IntegrationTests.N*)|(Poly.IntegrationTests.O*)|(Poly.IntegrationTests.P*)|(Poly.IntegrationTests.R*)|(Poly.IntegrationTests.S*)|(Poly.IntegrationTests.T*)|(Poly.IntegrationTests.U*)|(Poly.IntegrationTests.V*)|(Poly.IntegrationTests.W*)|(Poly.IntegrationTests.X*)|(Poly.IntegrationTests.Y*)|(Poly.IntegrationTests.Z*)/*/*'
    ;;
  *)
    echo "usage: $0 <$(IFS='|'; echo "${shards[*]}")>|--list" >&2
    exit 2
    ;;
esac
