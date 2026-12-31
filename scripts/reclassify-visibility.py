#!/usr/bin/env python3
"""Reclassify .poly declaration visibility for #1911 (D8 hard cutover).

Run AFTER the #1909 noun-first syntax PR has landed and merged into master.

Semantics:
  public   = externally visible (HTTP/OpenAPI/client/SignalR, external contracts/libraries)
  internal = visible to all domains in the same family (one WorkspaceCompiler workspace)
  unmarked = private to the declaring domain

The script handles both the current leading form (`public entity X`) and the post-#1909
form (`X: public entity`, `X: public Text`, `X: public action`, ...). It is idempotent.

What it does:
  * drops every visibility mark on a seed (D7; `seed` and `function` take no mark);
  * keeps `public` on transport-exposed declarations: views, hubs, ports, routed actions,
    entities/actions/types in an `uses http` + storage domain, and declarations in external
    contracts (`contract external`) or the public library sample corpus;
  * reclassifies sibling/family-only `public` marks to `internal` when their file/snippet is
    a workspace/sibling/`contract internal`/direct-call test or guide example;
  * leaves parser/printer fixtures, golden baselines and `poly-platform` untouched.

Usage:
  python3 scripts/reclassify-visibility.py [--apply] [--root .] [--report PATH]

Without --apply it only prints the plan and counts; with --apply it rewrites files.
"""

from __future__ import annotations

import argparse
import re
import sys
from pathlib import Path

# A declaration head after the colon, e.g. `Order: public entity ...`,
# `Pay: public action ...`, `ProjectName: public Text ...`.
POST_COLON = re.compile(
    r"(?P<lead>^[ \t]*(?P<name>[A-Za-z_][A-Za-z0-9_.]*)[ \t]*:[ \t]*)"
    r"(?P<mark>public|internal)[ \t]+"
    r"(?P<kind>entity|enum|value|action|view|hub|port|seed|function)\b"
    r"(?P<rest>[^\n]*)",
    re.MULTILINE,
)

# The legacy leading form, still accepted until #1909 retires it.
LEADING = re.compile(
    r"(?P<lead>^[ \t]*)(?P<mark>public|internal)[ \t]+"
    r"(?P<kind>entity|enum|value|action|seed|function)\b"
    r"(?P<mid>[ \t]+[A-Za-z_][A-Za-z0-9_.]*)?"
    r"(?P<rest>[^\n]*)",
    re.MULTILINE,
)

LEADING_NAMED = re.compile(
    r"(?P<lead>^[ \t]*)(?P<mark>public|internal)[ \t]+"
    r"(?P<kind>view|hub|port)[ \t]+(?P<name>[A-Za-z_][A-Za-z0-9_.]*)"
    r"(?P<rest>[^\n]*)",
    re.MULTILINE,
)

LEADING_NAMED_COLON = re.compile(
    r"(?P<lead>^[ \t]*)(?P<mark>public|internal)[ \t]+"
    r"(?P<name>[A-Za-z_][A-Za-z0-9_.]*)[ \t]*:[ \t]*"
    r"(?P<kind>view|hub|port|seed|Text|Number|Decimal|Boolean|Date|Time|Uuid|Duration)\b"
    r"(?P<rest>[^\n]*)",
    re.MULTILINE,
)

TRANSPORT_KIND = {"view", "hub", "port"}
STORAGE_IDS = ("storage", "persistence", "sqlite", "sqlserver", "mysql")

# Files whose embedded snippets are parser/printer/baseline or public API fixtures: never
# reclassify `public` there; only seed marks are dropped.
PROTECTED_PARTS = (
    "/Parsing/",
    "/Golden/",
    ".golden",
    "PrintBaseline",
    "ResolverBaseline",
    "RoundTripMatrix",
    "PolyDefineEditTests",
    "DslOutlineTests",
    "OutlineCommandTests",
    "SeedDslTests",
    "VisibilityTransportBoundaryTests",
)
# Paths that are explicitly external/library surfaces and stay public.
EXTERNAL_PART_PARTS = (
    "/Poly.Samples.Fulfillment/",
    "/Packs/PackOracle",
    "/CSharpExport",
    "/MemberVisibility",
    "/docs/",
    "/demo/",
    "/Poly.RestApi/",
)


def segments_for(path: Path, text: str) -> list[tuple[int, int]]:
    """Only DSL-bearing segments: whole .poly files, ```poly fences in md, and C#
    triple-quoted raw string literals (which hold inline .poly snippets)."""
    if path.suffix == ".poly":
        return [(0, len(text))]
    if path.suffix == ".md":
        return [(m.start(1), m.end(1)) for m in re.finditer(r"```poly[^\n]*\n(.*?)```", text, re.S)]
    ranges = []
    for m in re.finditer(r'\$*"""(.*?)"""', text, re.S):
        ranges.append((m.start(1), m.end(1)))
    return ranges


def is_http_exposed_snippet(snippet: str) -> bool:
    return "uses http" in snippet or re.search(r"^\s*route\s+(GET|POST|PUT|PATCH|DELETE)\b", snippet, re.M) is not None


def is_storage_snippet(snippet: str) -> bool:
    return any(re.search(r"^\s*uses\s+" + re.escape(s) + r"\b", snippet, re.M) for s in STORAGE_IDS)


def should_keep_public(path: Path, snippet: str, kind: str, name: str) -> bool:
    posix = "/" + str(path).replace("\\", "/") + "/"
    if kind in TRANSPORT_KIND:
        return True
    if kind == "entity" and re.search(r":\s*(?:public|internal)\s+action\b", snippet):
        return True
    if any(part in posix for part in EXTERNAL_PART_PARTS):
        return True
    if "contract external" in snippet:
        return True
    if any(part in posix for part in PROTECTED_PARTS):
        return True
    if is_http_exposed_snippet(snippet):
        if is_storage_snippet(snippet):
            return True
        if kind in ("value", "enum", "action"):
            return True
        if kind in ("Text", "Number", "Decimal", "Boolean", "Date", "Time", "Uuid", "Duration"):
            return True
        return False
    # No transport in this snippet: a standalone library/domain export stays public only
    # when the snippet is a contract/library surface; otherwise sibling family -> internal.
    if "contract internal" in snippet or "uses " in snippet:
        return False
    return True


def normalize_leading_to_post_colon(segment: str, path: Path, report: list[str], line_base: int) -> tuple[str, int]:
    """Convert the retired leading visibility forms to the #1909 post-colon spelling."""
    changed = 0
    # `public Name: view|Text|...` -> `Name: public view|Text|...` (seed/function marks dropped)
    def named_colon(m: re.Match[str]) -> str:
        nonlocal changed
        lead, mark, name, kind, rest = m.group('lead'), m.group('mark'), m.group('name'), m.group('kind'), m.group('rest')
        changed += 1
        if kind in ('seed', 'function'):
            return f"{lead}{name}: {kind}{rest}"
        return f"{lead}{name}: {mark} {kind}{rest}"

    def leading_named(m: re.Match[str]) -> str:
        nonlocal changed
        lead, mark, kind, name, rest = m.group('lead'), m.group('mark'), m.group('kind'), m.group('name'), m.group('rest')
        changed += 1
        return f"{lead}{name}: {mark} {kind}{rest}"

    def leading(m: re.Match[str]) -> str:
        nonlocal changed
        lead, mark, kind, mid, rest = m.group('lead'), m.group('mark'), m.group('kind'), m.group('mid') or '', m.group('rest')
        if kind == 'enum' and not re.search(r"^\s*domain\s+", segment, re.M) and 'uses ' not in segment:
            # A C# `public enum` sample in a test literal, not a Poly declaration.
            return m.group(0)
        name = mid.strip()
        if not name:
            return m.group(0)
        changed += 1
        if kind in ('seed', 'function'):
            return f"{lead}{name}: {kind}{rest}"
        return f"{lead}{name}: {mark} {kind}{rest}"

    out = LEADING_NAMED_COLON.sub(named_colon, segment)
    out = LEADING_NAMED.sub(leading_named, out)
    out = LEADING.sub(leading, out)
    return out, changed


ENTITY_HEAD = re.compile(r"^(?P<indent>[ \t]*)(?P<name>[A-Za-z_][A-Za-z0-9_.]*)[ \t]*:[ \t]*(?:(?P<vis>public|internal)[ \t]+)?entity\b(?P<rest>.*)$")


UNMARKED_DECL = re.compile(
    r"^(?P<indent>[ \t]*)(?P<name>[A-Za-z_][A-Za-z0-9_.]*)[ \t]*:[ \t]*"
    r"(?P<kind>entity|enum|value|action|view|hub|port)\b(?P<rest>.*)$",
    re.MULTILINE,
)


def add_public_to_unmarked_exposed(segment: str, path: Path, report: list[str], line_base: int) -> tuple[str, int]:
    if not ("uses http" in segment or re.search(r"^\s*route\s+(GET|POST|PUT|PATCH|DELETE)\b", segment, re.M)):
        return segment, 0
    storage = any(re.search(r"^\s*uses\s+" + re.escape(id_) + r"\b", segment, re.M)
                  for id_ in ("storage", "persistence", "sqlite", "sqlserver", "mysql"))
    lines = segment.splitlines(keepends=True)
    changed = 0
    for i, raw in enumerate(lines):
        body = raw.rstrip("\r\n")
        m = UNMARKED_DECL.match(body)
        if not m:
            continue
        kind = m.group("kind")
        expose = kind in ("view", "hub", "port", "action") or (kind == "entity" and storage)
        if not expose:
            continue
        new_body = f"{m.group('indent')}{m.group('name')}: public {kind}{m.group('rest')}"
        lines[i] = new_body + raw[len(body):]
        report.append(f"PUBLIC {path}:{line_base + i}: {new_body.strip()}")
        changed += 1
    return "".join(lines), changed


def promote_public_action_owners(segment: str, path: Path, report: list[str], line_base: int) -> tuple[str, int]:
    """D6: a public action needs a public owner. In an HTTP-exposed snippet, an entity that
    owns a public action is part of the composition surface, so promote its mark to public."""
    if not ("uses http" in segment or re.search(r"^\s*route\s+(GET|POST|PUT|PATCH|DELETE)\b", segment, re.M)):
        return segment, 0
    lines = segment.splitlines(keepends=True)
    changed = 0
    i = 0
    while i < len(lines):
        body = lines[i].rstrip("\r\n")
        m = ENTITY_HEAD.match(body)
        if not m:
            i += 1
            continue
        depth = body.count("{") - body.count("}")
        j = i + 1
        if depth <= 0:
            while j < len(lines) and depth <= 0:
                b = lines[j].rstrip("\r\n")
                depth += b.count("{") - b.count("}")
                if depth <= 0 and "{" in b:
                    j += 1
                    break
                j += 1
        else:
            while j < len(lines) and depth > 0:
                b = lines[j].rstrip("\r\n")
                depth += b.count("{") - b.count("}")
                j += 1
        body_block = "".join(lines[i:j])
        if m.group("vis") != "public" and re.search(r":\s*public\s+action\b", body_block):
            new_body = f"{m.group('indent')}{m.group('name')}: public entity{m.group('rest')}"
            lines[i] = new_body + lines[i][len(body):]
            report.append(f"OWNER-PUBLIC {path}:{line_base + i}: {lines[i].strip()}")
            changed += 1
        i = j
    return "".join(lines), changed


def process_file(path: Path, apply: bool, report: list[str]) -> tuple[int, int, int]:
    posix = "/" + str(path).replace("\\", "/") + "/"
    if any(part in posix for part in PROTECTED_PARTS):
        return 0, 0, 0
    original = path.read_text(encoding="utf-8")
    text = original
    changed = kept_public = to_internal = 0
    for seg_start, seg_end in reversed(segments_for(path, original)):
        segment = original[seg_start:seg_end]
        line_base = original.count('\n', 0, seg_start) + 1
        new_segment, normalized = normalize_leading_to_post_colon(segment, path, report, line_base)
        changed += normalized
        segment_lower = segment
        for match in reversed(list(POST_COLON.finditer(new_segment))):
            line_start = new_segment.rfind("\n", 0, match.start()) + 1
            line_end = new_segment.find("\n", match.end())
            if line_end < 0:
                line_end = len(new_segment)
            line = new_segment[line_start:line_end]
            groups = match.groupdict()
            kind, mark = groups["kind"], groups["mark"]
            name = groups.get("name") or ""
            if mark != "public":
                continue
            snippet = segment_lower
            if kind in ("seed", "function"):
                new_line = remove_mark("post", line, kind)
                report.append(f"DROP {path}:{line_base + new_segment.count(chr(10), 0, line_start)}: {line.strip()}")
                changed += 1
            elif should_keep_public(path, snippet, kind, name):
                new_line = line
                kept_public += 1
            else:
                new_line = mark_internal("post", line, kind)
                if new_line != line:
                    report.append(f"INTERNAL {path}:{line_base + new_segment.count(chr(10), 0, line_start)}: {line.strip()}")
                    changed += 1
                    to_internal += 1
            new_segment = new_segment[:line_start] + new_line + new_segment[line_end:]
        new_segment, exposed = add_public_to_unmarked_exposed(new_segment, path, report, line_base)
        changed += exposed
        new_segment, promoted = promote_public_action_owners(new_segment, path, report, line_base)
        changed += promoted
        text = text[:seg_start] + new_segment + text[seg_end:]
    if apply and text != original:
        path.write_text(text, encoding="utf-8")
    return changed, kept_public, to_internal


def remove_mark(form: str, line: str, kind: str) -> str:
    if form == "post":
        return re.sub(r"(:\s*)(public|internal)\s+", r"\1", line, count=1)
    return re.sub(r"^(\s*)(public|internal)\s+", r"\1", line, count=1)


def mark_internal(form: str, line: str, kind: str) -> str:
    if form == "post":
        return re.sub(r"(:\s*)public(\s+)", r"\1internal\2", line, count=1)
    return re.sub(r"^(\s*)public(\s+)", r"\1internal\2", line, count=1)


HTTP_MARK_RE = re.compile(
    r"^[ \t]*(?:(?:public|internal)[ \t]+(?:entity|enum|value|action|seed|function)\b"
    r"|(?:(?:public|internal)[ \t]+)?[A-Za-z_][A-Za-z0-9_.]*[ \t]*:[ \t]*"
    r"(?:(?:public|internal)[ \t]+)?(?:entity|enum|value|action|view|hub|port|seed|function|Text|Number|Decimal|Boolean|Date|Time|Uuid|Duration)\b)",
    re.MULTILINE,
)


def add_public_old(line: str, base_indent: int | None = None) -> str | None:
    """Add an old-syntax leading public mark to an unmarked declaration, or None."""
    stripped = line.lstrip()
    indent = line[:len(line) - len(stripped)]
    # Already marked?
    if re.match(r"(public|internal)\b", stripped):
        return None
    m = re.match(r"^(entity|enum|value|action)\s+(\S+)(.*)$", stripped)
    if m:
        return f"{indent}public {m.group(1)} {m.group(2)}{m.group(3)}"
    m = re.match(r"^([A-Za-z_][A-Za-z0-9_.]*)\s*:\s*(entity|enum|value|action)\b(.*)$", stripped)
    if m:
        return f"{indent}public {m.group(2)} {m.group(1)}{m.group(3)}"
    m = re.match(r"^([A-Za-z_][A-Za-z0-9_.]*)\s*:\s*(view|hub|port)\b(.*)$", stripped)
    if m:
        return f"{indent}public {m.group(1)}: {m.group(2)}{m.group(3)}"
    m = re.match(r"^(view|hub|port)\s+(\S+)(.*)$", stripped)
    if m:
        return f"{indent}public {m.group(1)} {m.group(2)}{m.group(3)}"
    m = re.match(r"^([A-Za-z_][A-Za-z0-9_.]*)\s*:\s*(Text|Number|Decimal|Boolean|Date|Time|Uuid|Duration)\b(.*)$", stripped)
    if m and base_indent is not None and len(indent) == base_indent:
        return f"{indent}public {m.group(1)}: {m.group(2)}{m.group(3)}"
    return None


def process_transport_only(path: Path, apply: bool, report: list[str]) -> tuple[int, int, int]:
    original = path.read_text(encoding="utf-8")
    text = original
    changed = added = dropped = 0
    for seg_start, seg_end in reversed(segments_for(path, original)):
        segment = original[seg_start:seg_end]
        http = "uses http" in segment or re.search(r"^\s*route\s+(GET|POST|PUT|PATCH|DELETE)\b", segment, re.M) is not None
        domain_line = next((l for l in segment.splitlines() if re.match(r"^\s*domain\s+", l)), None)
        base_indent = len(domain_line) - len(domain_line.lstrip()) if domain_line is not None else None
        new_segment = segment
        # 1) Drop seed visibility marks everywhere (D7).
        for pattern, form in ((POST_COLON, "post"), (LEADING, "leading"), (LEADING_NAMED, "leading"), (LEADING_NAMED_COLON, "leading")):
            for match in reversed(list(pattern.finditer(new_segment))):
                kind = match.group("kind")
                if kind not in ("seed",):
                    continue
                line_start = new_segment.rfind("\n", 0, match.start()) + 1
                line_end = new_segment.find("\n", match.end())
                if line_end < 0:
                    line_end = len(new_segment)
                line = new_segment[line_start:line_end]
                new_line = remove_mark(form, line, kind)
                if new_line != line:
                    report.append(f"DROP {path}:{text.count(chr(10), 0, seg_start + line_start)+1}: {line.strip()}")
                    new_segment = new_segment[:line_start] + new_line + new_segment[line_end:]
                    changed += 1
                    dropped += 1
        # 2) Add public to unmarked exposed declarations in HTTP snippets.
        if http:
            lines = new_segment.splitlines(keepends=True)
            contract_depth = 0
            for i, raw in enumerate(lines):
                body = raw.rstrip("\r\n")
                ending = raw[len(body):]
                stripped = body.strip()
                opening = contract_depth == 0 and re.search(r"\bcontract\s+(internal|external)\b", stripped) is not None
                if opening:
                    contract_depth = body.count("{") - body.count("}")
                    continue
                if contract_depth > 0:
                    contract_depth += body.count("{") - body.count("}")
                    if contract_depth < 0:
                        contract_depth = 0
                    continue
                if not HTTP_MARK_RE.match(body):
                    continue
                new_body = add_public_old(body, base_indent)
                if new_body is not None and new_body != body:
                    report.append(f"PUBLIC {path}:{text.count(chr(10), 0, seg_start) + i + 1}: {body.strip()}")
                    lines[i] = new_body + ending
                    changed += 1
                    added += 1
            new_segment = "".join(lines)
        text = text[:seg_start] + new_segment + text[seg_end:]
    if apply and text != original:
        path.write_text(text, encoding="utf-8")
    return changed, added, dropped


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apply", action="store_true", help="Rewrite files in place (default: dry run).")
    parser.add_argument("--transport-only", action="store_true",
                        help="Only enforce D2/D7 now: add public to unmarked HTTP-exposed declarations (old "
                             "leading syntax so it works before #1909) and drop seed marks; skip reclassification.")
    parser.add_argument("--root", default=".", help="Repository root.")
    parser.add_argument("--report", help="Write the per-declaration plan to this path.")
    args = parser.parse_args()
    root = Path(args.root).resolve()
    if "poly-platform" in str(root):
        print("refusing to touch poly-platform before the 2027-01-04 demo", file=sys.stderr)
        return 2

    files: list[Path] = []
    files += sorted(root.glob("src/**/*.poly"))
    files += sorted(root.glob("docs/**/*.poly"))
    files += sorted(root.glob("demo/**/*.poly"))
    files += [root / "src/Poly.Mcp/Docs/poly-dsl-guide.md"]
    files += sorted(root.glob("src/Poly.Tests/**/*.cs"))
    files += sorted(root.glob("src/Poly.IntegrationTests/**/*.cs"))

    report: list[str] = []
    total_changed = kept_public = to_internal = 0
    for path in files:
        if not path.exists() or any(part in path.parts for part in ("bin", "obj")):
            continue
        if args.transport_only:
            changed, added, dropped = process_transport_only(path, args.apply, report)
            total_changed += changed
            kept_public += added
            to_internal += dropped
            continue
        changed, kept, internal = process_file(path, args.apply, report)
        total_changed += changed
        kept_public += kept
        to_internal += internal

    report.append("")
    report.append(
        f"files={len(files)} changed={total_changed} kept_public={kept_public} "
        f"became_internal={to_internal} mode={'apply' if args.apply else 'dry-run'}"
    )
    output = "\n".join(report)
    if args.report:
        Path(args.report).write_text(output + "\n", encoding="utf-8")
    else:
        print(output)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
