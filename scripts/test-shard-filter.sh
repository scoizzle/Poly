#!/usr/bin/env bash
# Prints the --treenode-filter for one Poly.Tests CI shard.
# Usage: scripts/test-shard-filter.sh <lowering|interpretation|domainmodeling|rest>
# The filters are written together with scripts/check-test-shards.sh, which proves they are
# mutually exclusive and exhaustive over the whole Poly.Tests discovery list.
set -euo pipefail
shard=${1:-}
case "$shard" in
  lowering)
    echo '/*/(Poly.Tests.DomainModeling.Lowering*)|(Poly.Tests.DomainModeling.Compile*)|(Poly.Tests.DomainModeling.Runtime*)|(Poly.Tests.Runtime*)/*/*'
    ;;
  interpretation)
    echo '/*/Poly.Tests.Interpretation*/*/*'
    ;;
  domainmodeling)
    echo '/*/(Poly.Tests.DomainModeling)|(Poly.Tests.DomainModeling.Analysis*)|(Poly.Tests.DomainModeling.Bootstrap*)|(Poly.Tests.DomainModeling.Evolution*)|(Poly.Tests.DomainModeling.Language*)|(Poly.Tests.DomainModeling.Ontology*)|(Poly.Tests.DomainModeling.Parsing*)|(Poly.Tests.DomainModeling.Queries*)|(Poly.Tests.DomainModeling.Seams*)/*/*'
    ;;
  rest)
    echo '/*/(Poly.Tests)|(Poly.Tests.Analysis*)|(Poly.Tests.Docs*)|(Poly.Tests.DomainModeling.Packs*)|(Poly.Tests.Grammar*)|(Poly.Tests.Hosting*)|(Poly.Tests.Ingestion*)|(Poly.Tests.Integration*)|(Poly.Tests.Introspection*)|(Poly.Tests.Mcp*)|(Poly.Tests.PlSql*)|(Poly.Tests.Style*)|(Poly.Tests.Syntax*)|(Poly.Tests.TestHelpers*)/*/*'
    ;;
  *)
    echo "usage: $0 <lowering|interpretation|domainmodeling|rest>" >&2
    exit 2
    ;;
esac
