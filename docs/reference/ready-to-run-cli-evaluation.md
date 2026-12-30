# ReadyToRun CLI evaluation (2026-12-29)

Tested on base commit `60182ebc43b51da5c5ea8c48109ed032cf070abe` on macOS 27.2.1 (arm64),
.NET SDK 11.0.101, runtime 11.0.1. Framework-dependent publish compared with the same publish
plus `<PublishReadyToRun>true</PublishReadyToRun>` in `src/Poly/Poly.csproj`.

## Workloads and commands

Fixtures were staged outside the repo: `src/Poly.IntegrationTests/Fixtures/UiBackend` copied
with `*.poly.txt` renamed to `*.poly` (12 documents), and `demo/invoicing/invoicing.poly`.

```bash
# Framework-dependent (base) and ReadyToRun (trial)
dotnet publish src/Poly/Poly.csproj -c Release -o <scratch>/before-fd
dotnet publish src/Poly/Poly.csproj -c Release -o <scratch>/after-r2r
```

Each scenario ran:

- `Poly check <UiBackend directory>`
- `Poly build <UiBackend directory> --out <scratch>/out`
- `Poly check <invoicing.poly>`
- `Poly build <invoicing.poly> --out <scratch>/out`

The build output directory was removed before every timed invocation. The machine was shared
with other work, so before and after runs were interleaved (order alternated each sample).
Median, minimum and maximum are in milliseconds.

## Fresh-process runs (OS cache warm)

Cold first is the first invocation after publish; the warm rows are 11 interleaved fresh-process
samples after two warmups. CPU is child user+system time.

| Scenario | Variant | Cold first wall | Warm wall median (range) | Warm CPU median (range) |
|---|---|---:|---:|---:|
| UiBackend check | framework-dependent | 2248.5 | 2797.3 (2353.6–5486.3) | 2737.6 (2379.9–3301.1) |
| UiBackend check | ReadyToRun | 1592.1 | 1837.4 (1603.3–4022.0) | 1773.3 (1616.7–2601.4) |
| UiBackend build | framework-dependent | 3404.1 | 2555.2 (2436.0–3120.9) | 2584.4 (2461.6–2879.4) |
| UiBackend build | ReadyToRun | 1826.3 | 1734.8 (1645.6–1903.6) | 1752.6 (1660.1–1929.6) |
| invoicing check | framework-dependent | 612.6 | 626.6 (618.9–978.1) | 631.0 (624.9–758.1) |
| invoicing check | ReadyToRun | 304.1 | 296.5 (291.1–516.0) | 298.9 (293.9–370.2) |
| invoicing build | framework-dependent | 634.2 | 678.3 (641.6–1040.1) | 683.2 (647.5–807.7) |
| invoicing build | ReadyToRun | 294.9 | 329.7 (307.1–423.9) | 328.8 (310.4–393.3) |

ReadyToRun clearly helped cold one-shot starts (about 32–53% less wall and CPU time on warm
fresh-process runs).

## Warm in-process runs

A scratch console harness loaded the published `Poly.dll` from each publish directory, resolved
its dependencies from that directory, and invoked internal `Poly.Hosting.PolyApp.Run` via
reflection. Each harness process did four warmups then nine timed calls; two rounds per variant
were interleaved for 18 samples total. Wall time is `Stopwatch`, CPU time is process
`TotalProcessorTime`.

| Scenario | Variant | Wall median (range) | CPU median (range) |
|---|---|---:|---:|
| UiBackend check | framework-dependent | 658.1 (586.3–1208.1) | 1018.6 (841.9–1453.5) |
| UiBackend check | ReadyToRun | 853.8 (641.6–1669.1) | 1111.7 (877.7–2491.0) |
| UiBackend build | framework-dependent | 687.3 (600.3–1125.3) | 994.0 (845.1–1363.6) |
| UiBackend build | ReadyToRun | 1027.8 (742.1–1375.6) | 1369.3 (1000.7–1904.1) |
| invoicing check | framework-dependent | 77.2 (64.6–104.8) | 77.2 (64.7–141.5) |
| invoicing check | ReadyToRun | 56.5 (46.4–76.3) | 60.7 (46.4–111.5) |
| invoicing build | framework-dependent | 80.5 (62.9–95.8) | 85.7 (63.0–115.9) |
| invoicing build | ReadyToRun | 59.1 (49.5–72.6) | 61.8 (50.3–103.1) |

ReadyToRun sped up the small demo in process (about 21–28% less CPU), but noticeably slowed
the heavier UiBackend workload: wall median +30% for check and +50% for build, CPU median +9%
and +38%.

## Published size

| Variant | Total publish size | `Poly.dll` |
|---|---:|---:|
| Framework-dependent | 25.8 MiB | 507 KiB |
| ReadyToRun | 66.3 MiB | 1528 KiB |

## Decision

ReadyToRun clearly helps cold one-shot start but noticeably slows warm in-process UiBackend
`check`/`build` and grows the publish folder by about 40 MiB. Per the slice decision rule it is
left out of `src/Poly/Poly.csproj`; `dotnet publish` stays framework-dependent, and the README
documents the publish command.
