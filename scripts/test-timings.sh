#!/usr/bin/env bash
# Parses a TRX file into a per-class timing table sorted by total duration (slowest first).
# Usage: scripts/test-timings.sh <file.trx> [top-classes]
set -euo pipefail
if [ "$#" -lt 1 ] || [ "$#" -gt 2 ]; then
  echo "usage: $0 <file.trx> [top-classes]" >&2
  exit 2
fi
trx=$1
top=${2:-0}
if [ ! -r "$trx" ]; then
  echo "error: TRX file not readable: $trx" >&2
  exit 2
fi
if ! [[ "$top" =~ ^[0-9]+$ ]]; then
  echo "error: top-classes must be a non-negative integer: $top" >&2
  exit 2
fi

python3 - "$trx" "$top" <<'PY'
import re
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict

trx_path, top = sys.argv[1], int(sys.argv[2])
try:
    root = ET.parse(trx_path).getroot()
except ET.ParseError as ex:
    raise SystemExit(f"error: {trx_path} is not valid XML: {ex}")


def local(tag):
    return tag.rsplit("}", 1)[-1]


def duration_seconds(value):
    # TRX durations are HH:MM:SS.fffffff, or TimeSpan-style d.HH:MM:SS.fffffff.
    if not value:
        return 0.0
    match = re.fullmatch(r"(?:(\d+)\.)?(\d+):(\d+):(\d+(?:\.\d+)?)", value.strip())
    if not match:
        return 0.0
    days = int(match.group(1) or 0)
    hours, minutes, seconds = int(match.group(2)), int(match.group(3)), float(match.group(4))
    return days * 86400 + hours * 3600 + minutes * 60 + seconds


class_by_id = {}
for elem in root.iter():
    if local(elem.tag) != "UnitTest":
        continue
    test_id = elem.attrib.get("id")
    class_name = ""
    for child in elem.iter():
        if local(child.tag) == "TestMethod":
            class_name = child.attrib.get("className", "")
            break
    if test_id:
        class_by_id[test_id] = class_name or "(unknown class)"

totals = defaultdict(float)
counts = defaultdict(int)
maxima = defaultdict(float)
seen = 0
for elem in root.iter():
    if local(elem.tag) != "UnitTestResult":
        continue
    seen += 1
    test_id = elem.attrib.get("testId", "")
    class_name = class_by_id.get(test_id, "(unknown class)")
    seconds = duration_seconds(elem.attrib.get("duration", ""))
    totals[class_name] += seconds
    counts[class_name] += 1
    if seconds > maxima[class_name]:
        maxima[class_name] = seconds

if seen == 0:
    raise SystemExit(f"error: no UnitTestResult entries found in {trx_path}")

rows = sorted(totals, key=lambda name: (-totals[name], name))
if top > 0:
    rows = rows[:top]

class_width = max(len("Class"), *(len(name) for name in rows))
print(f"{'Class':<{class_width}}  {'Tests':>5}  {'Total (s)':>9}  {'Avg (ms)':>9}  {'Max (ms)':>9}")
print(f"{'-' * class_width}  {'-' * 5}  {'-' * 9}  {'-' * 9}  {'-' * 9}")
for name in rows:
    count = counts[name]
    total = totals[name]
    print(f"{name:<{class_width}}  {count:>5}  {total:>9.3f}  {total / count * 1000:>9.1f}  {maxima[name] * 1000:>9.1f}")
grand_total = sum(totals.values())
print(f"{'TOTAL':<{class_width}}  {sum(counts.values()):>5}  {grand_total:>9.3f}  {grand_total / sum(counts.values()) * 1000:>9.1f}  {max(maxima.values()) * 1000:>9.1f}")
PY
