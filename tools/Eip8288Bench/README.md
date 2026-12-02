# EIP-8288 benchmarks

Two benchmarks of EIP-8288 signature aggregation. Both sign their leanSPHINCS claims in-process with
`SphincsSecretKey.FromSeed` from a fixed seed, so every run proves the same claims.

## Builder aggregation: `tools/eip8288-bench/builder.sh`

Proves N proof-frame claims into one dependency proof, as a block builder does, with the production
schedule (`wide`) and the former pairwise one (`narrow`). It runs the BenchmarkDotNet class
`DependencyProofAggregationBenchmarks` under `--quick` (ShortRun: one launch, 3 warm-up and 3 measured
iterations), each (schedule, N) case in a process of its own.

```bash
tools/eip8288-bench/builder.sh [--profile whole|local-block-builder] [--claims "16 64 256 500"] [--out DIR]
```

- `--profile local-block-builder` confines the run to EIP-7870's 16 vCPU / 64 GiB through a systemd scope.
- Output: `DIR/builder.jsonl`, one line per case, and the BenchmarkDotNet artifacts under `DIR/bdn`.
  - `proveMs` is the median of the measured iterations.
  - `cpuCores` is the CPU time over the wall time of those iterations.
  - `peakRssMiB` is the process's peak, warm-up included.
  - `verifyMs` is the median of 5 verifications of the final proof.
  - Each line also records the host: CPU model, logical and physical cores, `leanVmTier` and `leanVmProtocolVersion`.
- A run replaces `DIR/builder.jsonl`.

## Mempool propagation: `tools/eip8288-bench/run.sh` and `mempool.sh`

`mempool.sh <out> <image> [label]` starts a network of Nethermind nodes on one Linux host with docker.
- Each node runs in its own container, with a CPU quota, a memory limit and `tc netem` on its egress.
- `Eip8288Bench load` submits a Poisson stream of frame transactions carrying leanSPHINCS proof frames.
- Each node's `newPendingTransactions` subscription times their arrival.

Settings come from the environment; the script header lists them with their defaults. The main ones:

| variable | default | meaning |
|---|---|---|
| `NODES`, `DEGREE` | 6, 5 | network size and peers per node |
| `NODE_CPUS`, `NODE_MEMORY` | 8, 16g | per-node CPU quota and memory limit |
| `LOAD_CPUS` | 1 | CPUs for the load generator |
| `AGGREGATION` | Mempool | `Blocks.DependencyProofAggregation` on every node |
| `RATE`, `SECONDS_TO_RUN` | 5, 120 | transactions per second and offered duration |
| `WARMUP_SECONDS`, `GRACE_SECONDS` | 20, 30 | idle time before the load and drain time after it |
| `DELAY_MS`, `JITTER_MS`, `UP_MBIT`, `LOSS_PCT` | 40, 10, 25, 0 | egress shaping per node |
| `DEPS` | `1:60,2:25,4:10,8:5` | weighted proof frames per transaction |

Per-run output in `<out>`:
- `load.json`: admission and propagation latency, coverage, errors and host info.
- `wrappers.csv`, `arrivals.csv`: per transaction and per arrival.
- `results.json`, `nodes.csv`, `summary.md`: per-node CPU, memory, bandwidth and native proving.
- `node*.log`: node logs.

`run.sh <out>` builds the image and the tool, then runs `mempool.sh` for each EIP-7870 profile and arm.
- It reads `MEMPOOL_RUNS` [3], `ARMS` [Mempool,None], `PROFILES` [full-node,attester], `CPU_SCALE` and `MEMORY_SCALE` [fit].
- Arms alternate run by run.
- Output: `aggregate.md` per profile and arm, `host.txt`, and `summary.md` with everything.

## Summary: `tools/eip8288-bench/summarize.cs`

`dotnet run --file tools/eip8288-bench/summarize.cs -- <dir>` reads every `builder.jsonl` and mempool `results.json` under `<dir>`.
It prints a Markdown table: per metric, the median across runs and, from three runs on, a 95% percentile-bootstrap interval of
that median.

## CI: `.github/workflows/run-eip8288-benchmarks.yml`

Adding a label to a pull request from this repository benchmarks its head commit. The run removes the label, so adding it
again runs again.

| label | runs |
|---|---|
| `eip8288-bench` | both suites |
| `eip8288-bench:builder` | `builder.sh` on the `reproducible-benchmarks` box |
| `eip8288-bench:mempool` | `run.sh` on an ephemeral GCE VM, deleted at the end |

The pull request body can override the defaults with key=value lines in a fenced block; any other key or an out-of-range value
fails the run:

````
```eip8288-bench
runs=5                      # 1-20
claims=16,64,256,500        # builder
machine_type=c3-standard-88 # mempool, x86-64
provisioning=SPOT           # or STANDARD
nodes=4                     # 2-32
rate=5                      # transactions per second
duration=120                # seconds, 10-3600
profiles=full-node,attester
arms=Mempool,None           # and/or BuilderOnly
bench_env=DEGREE=3 DELAY_MS=60
timeout_minutes=240         # per suite, 1-360
```
````

`bench_env` takes only `CPU_SCALE`, `MEMORY_SCALE`, `LOAD_CPUS`, `DEGREE`, `DELAY_MS`, `JITTER_MS`, `LOSS_PCT`, `WARMUP_SECONDS`,
`GRACE_SECONDS`, `DEPS`, `DUP_FRACTION`, `SHARED_FRACTION`, `SEED` and `ACCOUNTS`.

Results: the `summarize.cs` table and each host's hardware go to the run summary and to one pull request comment, updated by
later runs. The raw results and logs are the run's artifacts.

## Caveats

- Builder `proveMs` comes from 3 iterations of one launch. Repeat the script for independent samples.
- Builder `peakRssMiB` includes warm-up. Proof sizes and native call counts are exact.
- `leanVmTier` is `LEANVM_TIER` when set, otherwise inferred from CPUID. The native library picks its tier itself and does not report it.
- All mempool nodes share one host, so CPU quotas bound each node but caches and memory bandwidth are shared.
  - Compare arms only within one run of `run.sh`.
  - Compare hosts only on the same machine type.
- Mempool latency includes the load generator's own submission time. With fewer than 20 samples, p95 and p99 are the maximum.
- With 3-5 runs, the bootstrap interval of the median is close to the range of the runs; treat it as a spread, not a tight bound.
