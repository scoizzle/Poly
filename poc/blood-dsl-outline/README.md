# Blood POC: Poly's `.poly` DSL lexer + outline, ported to Blood

A POC/MVP port of one self-contained part of Poly — the `.poly` document scanner
(`DslTokenReader` / `DslToken` / `DslTokenKind` / `SourceText`'s line rule) and the
token-driven outline builder (`DslOutline.Builder.TopLevel` / `MarkedTop` / `Members`) — to
[Blood](https://github.com/anomalyco/blood) 0.0.20, with an A/B harness against Poly's own C#
implementation.

**Verdict:** viable. The Blood port agrees token-for-token and node-for-node with Poly on every
`.poly` document in the repository plus 7 adversarial documents, and runs the same workload
about **2.7–2.8× faster for full outline passes** and **3.9–4.1× faster for tokenizing alone**
on this machine (Apple M4, macOS 27.2.1, Blood 0.0.20 release binary vs .NET 11 Release JIT).

## What was set up for Blood

- Installed Blood 0.0.20 (`blood --version`: `blood 0.0.20 (#9858feae, store vintage #c0ae8ad1)`)
  into `~/.blood` from the official release archive, SHA-256 verified. `~/.blood/bin` is needed
  on `PATH` (scripts here add it automatically).
- Read the skill at `skills/blood/SKILL.md` and its `references/{language,errors,traps}.md`,
  plus the toolchain's bundled `share/skill` examples/std signature catalog.

## What is ported

Ported behavior (Blood, `namespace poly_dsl_outline`):

| Blood file | Mirrors in Poly |
|---|---|
| `tokenizer.blood` (431 lines) | `src/Poly.Extensions.Dsl/DslTokenReader.cs`, `DslTokenKind.cs`, `DslToken.cs` (`Name`/spans), `DslTokenText.Word`, `DslGrammar.CanonicalText` word kinds, `src/Poly.Grammar/SourceText.cs` (line/column + BOM origin) |
| `outline.blood` (624 lines) | `src/Poly.Extensions.Dsl/DslOutline.cs` — `BuildDocument`, `TopLevel`, `MarkedTop`, `Members`, `TryMemberStart`, `TryTopLevelStart`, `EndsHeader`, `AfterParameterList`, `Make`, `MarkSharedLines`, brace matching |
| `main.blood` (309 lines) | POC harness only: canonical `dump` / `corpus` output, `bench` / `bench-tokens` timing and digest |

Not ported (out of MVP scope): `DslOutline.Locate` / `Find` / `FindContainer` / `NearMisses` /
`Inspect`/`SnippetShape` (the edit-splice helpers), `DslTokenReader.IsIdentifier` /
`IsPropertyName`, `DslToken.Unescape`, `DslTokenWriter`, `DslSyntaxTree.Parse` / header duplicate
checking (only `TryReadUse` is needed by the outline). Scanner error **message wording** is not
ported; only the 1-based line/column position is (matching Poly's rule that tests assert typed
facts, not message text).

`tokenizer_tests.blood` (73 lines) and `outline_tests.blood` (264 lines) port the cases of
`src/Poly.Tests/Mcp/DslOutlineTests.cs` and add scanner/outline edge cases. `blood test` runs 17
tests; `blood check` and `blood lint` are clean (0 findings).

## A/B comparison

Harness: `ab.py` (or run the pieces below manually). It

1. builds the Blood release binary and runs `blood check`/`test`;
2. dumps **all `.poly` documents in the repository** (44 real docs + 7 adversarial fixtures in
   `parity/`) from both implementations as canonical text — every token's kind/source
   range/line/col (12,323 tokens), every outline node's kind/name/path/offsets/lines/indent/
   flags/brace offsets/shared-line/children (1,594 nodes), plus the scanner failure position —
   and requires byte-identical output;
3. runs interleaved timed rounds (`--runs 7 --iters 1000`) of the full pass over the 44-doc
   corpus (65,699 bytes): tokenize → drop EOF → build outline → walk and hash every field,
   inside each process with a one-pass warm-up before the timed loop, and requires the
   node/token counts and digests to match.

Latest run (`results/ab.txt`):

| Pass | Blood median | C# median | Speedup |
|---|---:|---:|---:|
| Outline (tokenize + outline) | 351.0 µs / corpus pass (348.9 ms / 1000) | 973.3 µs / corpus pass (966.7 ms / 1000) | **2.77×** |
| Tokenize only | 221.4 µs / corpus pass (220.8 ms / 1000) | 873.6 µs / corpus pass (874.9 ms / 1000) | **3.95×** |

Range across three separate 7-round runs on the same host: outline 2.69–2.77×, tokenize
3.95–4.10×. The C# side ran as `.NET 11.0.101`, `Release`, file-based app, default tiered JIT;
Blood as `blood build --release` (201,853-byte native binary). Both read the texts once and
time only the in-memory loop with `std.perf.now_ns()` / `Stopwatch`; the benchmark digest was
identical on every run (`outline digest=00bb4fcfedcc4104`, `tokens digest=d70f34e5e1708ab2`).

This is an end-to-end comparison of the same slice as shipped, not a per-operation microbench.
The C# side allocates managed objects (token list, `SourceText` line table, `OutlineNode`
records, strings) and pays JIT tiering; Blood owns its values with no GC. Part of the gap is
therefore language/runtime, not just the specific code. It is still the fair A/B for "Poly's
implementation of this part vs. the Blood port".

### Correctness evidence

- Parity run in `results/ab.txt`: 51 files, 12,323 tokens, 1,594 outline nodes, 1 scanner error
  — exact match.
- The corpus diff caught a real port bug during development (`currentOpen`/`currentClose` not
  reset between sibling members; Poly resets them in `Flush`), which was fixed and re-verified.
- 17 Blood tests cover: source-exact ranges/line/col (Poly's own outline test), keywords and
  every operator, comments/CRLF, fractional-number scanning, scanner error position, BOM skip,
  single-line blocks, same-line shared members, braces in comments/strings, tabs/CRLF indent,
  unnamed non-addressable members, marked entity/value/action, `uses` pins, function declarations
  with parameter lists, enum/policy/navigation/action nesting.

### POC limits / caveats

- **ASCII-only identifiers/whitespace.** Blood works on UTF-8 bytes; the port's word rule is
  `A-Z a-z 0-9 _`, and any non-ASCII byte outside strings/comments is a positioned scanner
  error. Poly's C# uses `char.IsLetter`/`char.IsLetterOrDigit` (Unicode categories). The entire
  repository `.poly` corpus is pure ASCII, which is what the parity test covers.
- **Offsets are UTF-8 byte offsets**, whereas Poly's `int Start/Length` are UTF-16 code-unit
  offsets (`SourceText` over `string`). They coincide for ASCII documents. The leading BOM is
  skipped as 3 bytes in Blood vs 1 UTF-16 unit in C#; line/column agree, offsets differ.
- Not ported: edit-splice/outline lookup helpers (`Find`, `Locate`, `Inspect`), `DslTokenWriter`
  / printer, full `DslSyntaxTree.Parse` header logic, `IsIdentifier`/`IsPropertyName`,
  `Unescape`; scanner error message text.
- Blood is pre-alpha (`0.0.20`), no backwards-compatibility promise before 1.0.
- Performance numbers are one host, one workload (small documents); no claim about
  multithreaded, really large docs, or the rest of Poly.

### Code size and effort

- Ported Blood production code: **1,055 lines** (`tokenizer.blood` 431 + `outline.blood` 624),
  of which ~90 are doc comments. The corresponding C# files cover **~1,350 relevant lines**
  (`DslTokenReader.cs` 285, `DslToken.cs` 85, `DslTokenText.cs` 33, `DslTokenKind.cs` 78,
  `SourceText.cs` 76, `DslOutline.cs` 678 including ~170 lines of unported edit helpers, plus
  ~120 lines of `DslSyntaxTree.TryReadUse` + `DslGrammar.CanonicalText`). This is a
  like-for-like core, not a strict line-count win either way.
- The Blood language's ownership rules (moves for `str` fields, mutating locals, no
  mutable-capture closures, `Result`/`fails`) took a few compile-error rounds; `blood check`
  failures were precise and fast. Writing the port on the probe/test loop was smooth.

## Reproduce

```sh
# from the repo root; needs ~/.blood/bin and ~/.dotnet on PATH
cd poc/blood-dsl-outline
blood check && blood test && blood lint    # 17 passed, 0 lint findings
python3 ab.py --runs 7 --iters 1000        # parity + build + timing, writes results/ab.txt
```

Manual pieces used by `ab.py`:

```sh
blood build --release -o /tmp/poly_dsl_outline      # in this folder
# from repo root; files = all .poly files
/tmp/poly_dsl_outline corpus <files...>
dotnet run -c Release poc/blood-dsl-outline/harness/OutlineHarness.cs -- corpus <files...>
/tmp/poly_dsl_outline bench 1000 <44 docs>
dotnet run -c Release poc/blood-dsl-outline/harness/OutlineHarness.cs -- bench 1000 <44 docs>
```

## File map

```
poc/blood-dsl-outline/
  package.blood
  tokenizer.blood            # Blood port of the DSL scanner + Sourcetext line rule
  outline.blood              # Blood port of the DslOutline builder
  main.blood                 # dump / corpus / bench / bench-tokens CLI + digest
  tokenizer_tests.blood      # scanner tests
  outline_tests.blood        # outline tests (ported from DslOutlineTests + edges)
  parity/                    # 7 adversarial .poly docs (functions, contracts, pins, errors...)
  harness/OutlineHarness.cs  # C# side: Poly's DslTokenReader/DslOutline + same dump/bench format
  ab.py                      # build + parity + interleaved timing
  results/ab.txt             # latest run
```
