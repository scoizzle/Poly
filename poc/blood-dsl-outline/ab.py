#!/usr/bin/env python3
"""A/B harness: Poly's C# DslTokenReader/DslOutline vs the Blood port in this folder.

1. Builds the Blood release binary and runs the Blood tests.
2. Dumps every `.poly` document in the repository from both implementations (tokens,
   outline nodes, scanner errors) and requires byte-identical output.
3. Runs interleaved timed rounds of a full outline pass and a tokenizer-only pass over
   the repository's `.poly` corpus (the 44 files outside `poc/`), requires the
   benchmark digests to match, and reports min/median/mean ns per corpus pass.
"""

import argparse
import os
import platform
import statistics
import subprocess
import sys
from pathlib import Path

PKG = Path(__file__).resolve().parent
ROOT = PKG.parents[1]
BUILD = PKG / ".build"
RESULTS = PKG / "results"
BLOOD_BIN = BUILD / "poly_dsl_outline"
CS_HARNESS = PKG / "harness" / "OutlineHarness.cs"


def run(cmd, *, cwd=ROOT, capture=True, check=True):
    env = os.environ.copy()
    env["PATH"] = f"{Path.home()}/.blood/bin:{Path.home()}/.dotnet:" + env.get("PATH", "")
    proc = subprocess.run(
        cmd,
        cwd=str(cwd),
        env=env,
        text=True,
        capture_output=capture,
        check=False,
    )
    if check and proc.returncode != 0:
        sys.stderr.write(f"command failed ({proc.returncode}): {' '.join(map(str, cmd))}\n")
        if proc.stdout:
            sys.stderr.write(proc.stdout[-2000:] + "\n")
        if proc.stderr:
            sys.stderr.write(proc.stderr[-2000:] + "\n")
        raise SystemExit(1)
    return proc


def poly_files(*, include_poc):
    files = []
    for dirpath, dirnames, filenames in os.walk(ROOT):
        dirnames[:] = [d for d in dirnames if d not in (".git", ".blood", "bin", "obj", ".build")]
        rel_dir = Path(dirpath).relative_to(ROOT)
        if not include_poc and rel_dir.parts and rel_dir.parts[0] == "poc":
            continue
        for name in filenames:
            if name.endswith(".poly"):
                files.append(str(Path(dirpath, name).relative_to(ROOT)))
    return sorted(files)


def parse_kv(line):
    values = {}
    for part in line.strip().split():
        key, _, value = part.partition("=")
        values[key] = value
    return values


def summary_row(name, blood_ns, cs_ns):
    b_med = statistics.median(blood_ns)
    c_med = statistics.median(cs_ns)
    b_min = min(blood_ns)
    c_min = min(cs_ns)
    b_mean = statistics.mean(blood_ns)
    c_mean = statistics.mean(cs_ns)
    return (
        f"{name:<8} blood min={b_min/1e6:8.2f}ms med={b_med/1e6:8.2f}ms mean={b_mean/1e6:8.2f}ms | "
        f"csharp min={c_min/1e6:8.2f}ms med={c_med/1e6:8.2f}ms mean={c_mean/1e6:8.2f}ms | "
        f"speedup min={c_min/b_min:5.2f}x med={c_med/b_med:5.2f}x mean={c_mean/b_mean:5.2f}x"
    )


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--runs", type=int, default=7)
    ap.add_argument("--iters", type=int, default=1000)
    args = ap.parse_args()

    BUILD.mkdir(exist_ok=True)
    RESULTS.mkdir(exist_ok=True)

    lines_out = []

    def emit(line=""):
        print(line)
        lines_out.append(line)

    emit(f"host: {platform.platform()} {platform.machine()}")
    emit(f"cpus: {os.cpu_count()} ({subprocess.run(['sysctl', '-n', 'machdep.cpu.brand_string'], capture_output=True, text=True).stdout.strip()})")

    blood_version = run(["blood", "--version"]).stdout.strip()
    dotnet_version = run(["dotnet", "--version"]).stdout.strip()
    emit(f"blood: {blood_version}")
    emit(f"dotnet: {dotnet_version} (C# Release, file-based app, default tiered JIT)")
    emit("")

    emit("== build ==")
    run(["blood", "check"], cwd=PKG)
    test_out = run(["blood", "test"], cwd=PKG).stdout.strip().splitlines()[-1]
    emit(f"blood test: {test_out}")
    run(["blood", "build", "--release", "-o", str(BLOOD_BIN)], cwd=PKG)
    emit(f"blood build --release -> {BLOOD_BIN.relative_to(PKG)} ({BLOOD_BIN.stat().st_size} bytes)")

    # Warm the C# file-based app build (timing is internal, this just removes the build step).
    run(["dotnet", "run", "-c", "Release", str(CS_HARNESS), "--", "dump", "docs/probes/smoke/smoke.poly"])
    emit("")

    all_files = poly_files(include_poc=True)
    corpus = poly_files(include_poc=False)

    emit("== parity (all .poly documents) ==")
    blood_dump = run([str(BLOOD_BIN), "corpus", *all_files]).stdout
    cs_dump = run(["dotnet", "run", "-c", "Release", str(CS_HARNESS), "--", "corpus", *all_files]).stdout
    if blood_dump != cs_dump:
        first_diff = next((i for i, (a, b) in enumerate(zip(blood_dump.splitlines(), cs_dump.splitlines())) if a != b), None)
        emit(f"MISMATCH at line {first_diff}:")
        emit(f"  blood : {blood_dump.splitlines()[first_diff] if first_diff is not None else '<eof>'}")
        emit(f"  csharp: {cs_dump.splitlines()[first_diff] if first_diff is not None else '<eof>'}")
        (RESULTS / "ab.txt").write_text("\n".join(lines_out) + "\n")
        raise SystemExit(1)
    counts = {
        "files": sum(1 for l in blood_dump.splitlines() if l.startswith("F ")),
        "tokens": sum(1 for l in blood_dump.splitlines() if l.startswith("T ")),
        "nodes": sum(1 for l in blood_dump.splitlines() if l.startswith(("R ", "D "))),
        "errors": sum(1 for l in blood_dump.splitlines() if l.startswith("E ")),
    }
    emit(f"exact match: {counts['files']} files, {counts['tokens']} tokens, {counts['nodes']} outline nodes, {counts['errors']} scanner error(s)")
    emit(f"corpus for timing: {len(corpus)} files, {sum((ROOT / f).stat().st_size for f in corpus)} bytes")
    emit("")

    benchmarks = {
        "outline": (["bench", str(args.iters), *corpus], ["dotnet", "run", "-c", "Release", str(CS_HARNESS), "--", "bench", str(args.iters), *corpus]),
        "tokens": (["bench-tokens", str(args.iters), *corpus], ["dotnet", "run", "-c", "Release", str(CS_HARNESS), "--", "bench-tokens", str(args.iters), *corpus]),
    }

    # Check digests on one warm-up pass per mode before timing.
    for mode, (blood_cmd, cs_cmd) in benchmarks.items():
        b = parse_kv(run([str(BLOOD_BIN), *blood_cmd]).stdout)
        c = parse_kv(run(cs_cmd).stdout)
        b.pop("ns", None)
        c.pop("ns", None)
        if b != c:
            emit(f"{mode} digest mismatch: blood={b} csharp={c}")
            (RESULTS / "ab.txt").write_text("\n".join(lines_out) + "\n")
            raise SystemExit(1)
        emit(f"{mode} result agrees: {b}")
    emit("")

    emit(f"== timing: {args.runs} interleaved rounds x {args.iters} corpus passes ==")
    times = {mode: {"blood": [], "csharp": []} for mode in benchmarks}
    for round_index in range(args.runs):
        order = ("blood", "csharp") if round_index % 2 == 0 else ("csharp", "blood")
        for mode, (blood_cmd, cs_cmd) in benchmarks.items():
            for side in order:
                if side == "blood":
                    out = run([str(BLOOD_BIN), *blood_cmd]).stdout
                else:
                    out = run(cs_cmd).stdout
                kv = parse_kv(out)
                times[mode][side].append(int(kv["ns"]))
    for mode in benchmarks:
        emit(summary_row(mode, times[mode]["blood"], times[mode]["csharp"]))
        emit(f"         pass avg: blood={statistics.median(times[mode]['blood'])/args.iters/1e3:.1f}us "
             f"csharp={statistics.median(times[mode]['csharp'])/args.iters/1e3:.1f}us "
             f"(median ns / {args.iters} passes)")
    emit("")
    emit("raw ns outline blood=" + ",".join(map(str, times["outline"]["blood"])))
    emit("raw ns outline csharp=" + ",".join(map(str, times["outline"]["csharp"])))
    emit("raw ns tokens blood=" + ",".join(map(str, times["tokens"]["blood"])))
    emit("raw ns tokens csharp=" + ",".join(map(str, times["tokens"]["csharp"])))

    (RESULTS / "ab.txt").write_text("\n".join(lines_out) + "\n")


if __name__ == "__main__":
    main()
