#!/usr/bin/env bash
# Prints the --treenode-filter for one Poly.Tests CI shard, or the shard names with --list.
# Usage: scripts/test-shard-filter.sh <shard>|--list
# The filters are written together with scripts/check-test-shards.sh, which proves they are
# mutually exclusive and exhaustive over the whole Poly.Tests discovery list, and that the CI
# matrix names exactly the shards listed here.
#
# The DomainModeling.Lowering namespace carries about two thirds of the old single lowering
# shard's test time, so it is split by the first letter of the test class: every class lands in
# exactly one of lowering-a, lowering-d and lowering-n whatever it is called. The split follows
# the per-class durations of the TRX from CI runs 51718074031 and 51709452828 (summed test time:
# A-C+E-M about 390 s, D about 505 s, N-Z about 370 s, runtime about 535 s; the other shards
# 350-520 s). Hosting and Mcp, about half of the old rest shard, run as mcp-hosting.
set -euo pipefail
shards=(lowering-a lowering-d lowering-n runtime interpretation domainmodeling compilation mcp-hosting rest)
shard=${1:-}
case "$shard" in
  --list)
    printf '%s\n' "${shards[@]}"
    ;;
  lowering-a)
    echo '/*/Poly.Tests.DomainModeling.Lowering*/(A*)|(B*)|(C*)|(E*)|(F*)|(G*)|(H*)|(I*)|(J*)|(K*)|(L*)|(M*)/*'
    ;;
  lowering-d)
    echo '/*/Poly.Tests.DomainModeling.Lowering*/D*/*'
    ;;
  lowering-n)
    echo '/*/Poly.Tests.DomainModeling.Lowering*/(N*)|(O*)|(P*)|(Q*)|(R*)|(S*)|(T*)|(U*)|(V*)|(W*)|(X*)|(Y*)|(Z*)/*'
    ;;
  runtime)
    echo '/*/(Poly.Tests.DomainModeling.Compile*)|(Poly.Tests.DomainModeling.Runtime*)|(Poly.Tests.Runtime*)/*/*'
    ;;
  interpretation)
    echo '/*/Poly.Tests.Interpretation*/*/*'
    ;;
  domainmodeling)
    echo '/*/(Poly.Tests.DomainModeling)|(Poly.Tests.DomainModeling.Analysis*)|(Poly.Tests.DomainModeling.Bootstrap*)|(Poly.Tests.DomainModeling.Evolution*)|(Poly.Tests.DomainModeling.Language*)|(Poly.Tests.DomainModeling.Ontology*)|(Poly.Tests.DomainModeling.Parsing*)|(Poly.Tests.DomainModeling.Queries*)|(Poly.Tests.DomainModeling.Seams*)/*/*'
    ;;
  compilation)
    echo '/*/Poly.Tests.Compilation*/*/*'
    ;;
  mcp-hosting)
    echo '/*/(Poly.Tests.Hosting*)|(Poly.Tests.Mcp*)/*/*'
    ;;
  rest)
    echo '/*/(Poly.Tests)|(Poly.Tests.Analysis*)|(Poly.Tests.Docs*)|(Poly.Tests.DomainModeling.Packs*)|(Poly.Tests.Grammar*)|(Poly.Tests.Ingestion*)|(Poly.Tests.Integration*)|(Poly.Tests.Introspection*)|(Poly.Tests.PlSql*)|(Poly.Tests.Style*)|(Poly.Tests.Syntax*)|(Poly.Tests.TestHelpers*)|(Poly.Tests.X86_64*)/*/*'
    ;;
  *)
    echo "usage: $0 <$(IFS='|'; echo "${shards[*]}")>|--list" >&2
    exit 2
    ;;
esac
