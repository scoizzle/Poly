#!/usr/bin/env bash
# Verifies that the Poly.Tests CI shard filters are collectively exhaustive and mutually
# exclusive: every discovered test matches exactly one shard, and the shard counts sum to the
# unfiltered --list-tests count. Also checks that the unit and integration jobs' matrices in
# .github/workflows/ci.yml name exactly the shards scripts/test-shard-filter.sh --list and
# scripts/integration-shard-filter.sh --list print, so a shard added to a script cannot be
# left out of CI.
#
# Microsoft.Testing.Platform's --list-tests prints the discovery list before TUnit applies
# --treenode-filter, so this script takes the unfiltered JSON list once and applies the same
# segment glob semantics (including top-level `(a)|(b)` namespace groups) to each test.
# The matcher below mirrors Microsoft.Testing.Platform's tree-node filter grammar; keep it in
# step if that grammar changes (the per-shard run counts are its independent oracle).
#
# Usage: scripts/check-test-shards.sh [Poly.Tests.dll]
set -euo pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
dll=${1:-src/Poly.Tests/bin/Debug/net11.0/Poly.Tests.dll}
if [ ! -f "$dll" ]; then
  echo "error: test assembly not found: $dll (build Poly.Tests first)" >&2
  exit 2
fi

shards=()
while IFS= read -r shard; do
  shards+=("$shard")
done < <("$here/test-shard-filter.sh" --list)
workflow="$here/../.github/workflows/ci.yml"
matrix=$(sed -n 's/^ *shard: *\[\(.*\)\] *$/\1/p' "$workflow" | tr -d ' ')
listed=$(IFS=,; echo "${shards[*]}")
if [ "$matrix" != "$listed" ]; then
  echo "error: ci.yml unit matrix shard list [$matrix] != test-shard-filter.sh --list [$listed]" >&2
  exit 1
fi
parts=()
while IFS= read -r part; do
  parts+=("$part")
done < <("$here/integration-shard-filter.sh" --list)
part_matrix=$(sed -n 's/^ *part: *\[\(.*\)\] *$/\1/p' "$workflow" | tr -d ' ')
part_listed=$(IFS=,; echo "${parts[*]}")
if [ "$part_matrix" != "$part_listed" ]; then
  echo "error: ci.yml integration matrix part list [$part_matrix] != integration-shard-filter.sh --list [$part_listed]" >&2
  exit 1
fi
filters=()
for shard in "${shards[@]}"; do
  filters+=("$shard=$("$here/test-shard-filter.sh" "$shard")")
done

list=$(mktemp)
trap 'rm -f "$list"' EXIT
dotnet "$dll" --list-tests json > "$list"
python3 - "$list" "${filters[@]}" <<'PY'
import json
import re
import sys
from collections import Counter

list_path = sys.argv[1]
filters = {}
for item in sys.argv[2:]:
    name, value = item.split("=", 1)
    filters[name] = value

text = open(list_path, encoding="utf-8").read()
start = text.find("{")
if start < 0:
    raise SystemExit("error: --list-tests json produced no JSON document")
doc = json.loads(text[start:])
tests = doc["tests"]
if not tests:
    raise SystemExit("error: --list-tests json found no tests")


def split_alternatives(pattern):
    parts, depth, current = [], 0, []
    for ch in pattern:
        if ch == "(":
            depth += 1
            current.append(ch)
        elif ch == ")":
            depth -= 1
            current.append(ch)
        elif ch == "|" and depth == 0:
            parts.append("".join(current))
            current = []
        else:
            current.append(ch)
    if depth != 0:
        raise ValueError(f"unbalanced parentheses in filter segment: {pattern!r}")
    parts.append("".join(current))
    return parts


def segment_matcher(pattern):
    regexes = []
    for alt in split_alternatives(pattern):
        alt = alt.strip()
        while alt.startswith("(") and alt.endswith(")"):
            depth = 0
            wraps = True
            for i, ch in enumerate(alt):
                if ch == "(":
                    depth += 1
                elif ch == ")":
                    depth -= 1
                    if depth == 0 and i != len(alt) - 1:
                        wraps = False
                        break
            if not wraps:
                break
            alt = alt[1:-1]
        pieces = [re.escape(piece).replace(r"\*", ".*") for piece in alt.split("*")]
        regexes.append(re.compile("^" + ".*".join(pieces) + "$"))
    return lambda value: any(rx.match(value) for rx in regexes)


compiled = {}
for name, value in filters.items():
    if not value.startswith("/"):
        raise SystemExit(f"error: {name} filter does not start with '/': {value}")
    segments = value.split("/")[1:]
    if len(segments) != 4:
        raise SystemExit(f"error: {name} filter must have 4 path segments: {value}")
    compiled[name] = [segment_matcher(s) for s in segments]

counts = Counter()
unmatched = []
overlap = []
for test in tests:
    info = test["type"]
    assembly = info.get("assemblyFullName", "").split(",", 1)[0]
    namespace = info.get("namespace", "")
    cls = info.get("typeName", "")
    method = info.get("methodName", "")
    values = (assembly, namespace, cls, method)
    matched = [name for name, matchers in compiled.items()
               if all(match(value) for match, value in zip(matchers, values))]
    if not matched:
        unmatched.append((assembly, namespace, cls, method))
    elif len(matched) > 1:
        overlap.append((matched, namespace, cls, method))
    else:
        counts[matched[0]] += 1

total = len(tests)
shard_sum = sum(counts.values())
failed = False
print(f"Poly.Tests unfiltered --list-tests count: {total}")
for name in filters:
    print(f"  {name}: {counts[name]}")
print(f"  shard sum: {shard_sum}")
if unmatched:
    failed = True
    print(f"error: {len(unmatched)} test(s) matched no shard, e.g.:", file=sys.stderr)
    for row in unmatched[:10]:
        print("  " + ".".join(p for p in row[1:] if p), file=sys.stderr)
if overlap:
    failed = True
    print(f"error: {len(overlap)} test(s) matched more than one shard, e.g.:", file=sys.stderr)
    for row in overlap[:10]:
        print(f"  {row[0]} -> {row[1]}.{row[2]}.{row[3]}", file=sys.stderr)
if shard_sum != total:
    failed = True
    print(f"error: shard sum {shard_sum} != unfiltered count {total}", file=sys.stderr)
if failed:
    raise SystemExit(1)
print(f"OK: {len(filters)} shards are mutually exclusive and collectively exhaustive (0 overlap, 0 dropped)")
PY
