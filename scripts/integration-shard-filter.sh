#!/usr/bin/env bash
# Prints the --treenode-filter for one Poly.IntegrationTests CI shard, or the shard names with --list.
# Usage: scripts/integration-shard-filter.sh <shard>|--list
# scripts/check-test-shards.sh checks that the CI matrix names exactly the shards listed here.
#
# Every test lands on exactly one shard whatever its namespace is called: the namespaces under
# Poly.IntegrationTests starting with H go to the two hosting shards, split by the first letter of the test class
# (every upper-case letter on exactly one), and every other namespace to domainmodeling-mcp. Hosting carries about
# two thirds of the suite's test time (issue #1988): classes starting with P or R (the poly CLI process classes and
# Readiness, about 540 s summed in a local run) run on hosting-p, the rest (the Composition and UiBackend workspace
# builds among them, about 690 s) on hosting-a. domainmodeling-mcp (about 690 s) keeps DomainModeling with Quality,
# whose [DependsOn] on DomainModeling.Packs needs both on one runner, with Mcp and the small root, Ingestion and
# TestHelpers namespaces.
set -euo pipefail
shards=(domainmodeling-mcp hosting-a hosting-p)
others='(Poly.IntegrationTests)|(Poly.IntegrationTests.A*)|(Poly.IntegrationTests.B*)|(Poly.IntegrationTests.C*)|(Poly.IntegrationTests.D*)|(Poly.IntegrationTests.E*)|(Poly.IntegrationTests.F*)|(Poly.IntegrationTests.G*)|(Poly.IntegrationTests.I*)|(Poly.IntegrationTests.J*)|(Poly.IntegrationTests.K*)|(Poly.IntegrationTests.L*)|(Poly.IntegrationTests.M*)|(Poly.IntegrationTests.N*)|(Poly.IntegrationTests.O*)|(Poly.IntegrationTests.P*)|(Poly.IntegrationTests.Q*)|(Poly.IntegrationTests.R*)|(Poly.IntegrationTests.S*)|(Poly.IntegrationTests.T*)|(Poly.IntegrationTests.U*)|(Poly.IntegrationTests.V*)|(Poly.IntegrationTests.W*)|(Poly.IntegrationTests.X*)|(Poly.IntegrationTests.Y*)|(Poly.IntegrationTests.Z*)'
case "${1:-}" in
  --list)
    printf '%s\n' "${shards[@]}"
    ;;
  domainmodeling-mcp)
    echo "/*/$others/*/*"
    ;;
  hosting-a)
    echo '/*/Poly.IntegrationTests.H*/(A*)|(B*)|(C*)|(D*)|(E*)|(F*)|(G*)|(H*)|(I*)|(J*)|(K*)|(L*)|(M*)|(N*)|(O*)|(Q*)|(S*)|(T*)|(U*)|(V*)|(W*)|(X*)|(Y*)|(Z*)/*'
    ;;
  hosting-p)
    echo '/*/Poly.IntegrationTests.H*/(P*)|(R*)/*'
    ;;
  *)
    echo "usage: $0 <$(IFS='|'; echo "${shards[*]}")>|--list" >&2
    exit 2
    ;;
esac
