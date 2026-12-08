# Synthetic main processing + PK64 history

`PackedHistoryProcessingBenchmark` is an isolated synthetic fixture, not RPC replay,
BAL reconstruction, or a mainnet performance forecast. Use the **identical source**
and common core `3f59e0c12f0cab46f8102f70dfb6812a942ae050` on both candidate refs.
No workflow or production API change is needed.

## Run

From `src/Nethermind/Nethermind.Benchmark.Runner`:

```sh
dotnet run -c Release -- --filter '*PackedHistoryProcessingBenchmark*' --join --artifacts /owned/results/pk64
```

The existing `.github/workflows/benchmark.yml` accepts explicit `base`, `head` and
`filter='*PackedHistoryProcessingBenchmark*'`, discovers this assembly and runs both
refs on the same ephemeral c2-standard-4/SSD. Its base/head order is **not** an
alternating crossover experiment. Repeat with refs swapped; preserve every attempt.
The workflow's 180-minute bound is authoritative; qualify native execution and a
small subset before dispatching the full matrix. Do not use unrelated base refs.

Parameters (24 cases):

* `Shape=Mixed,Fanout,Transfers`.
* `IndexEnabled=false,true`; full `TraceStore.Enabled=false` throughout.
* `BalEnabled=false,true`: Osaka/no BAL versus Amsterdam/valid supplied BAL.
* `HoldFinality=false,true`: head minus 64 signals versus genesis held until the end.

Every case uses an in-process/no-emit BDN job, invocation/unroll 1, two warmups and
seven measured iterations. BDN also performs jitting; raw JSON sample invocation
numbers intentionally include warmups/jitting. Use BDN's stage-labelled logs to
select measured samples, **not** an assumed fixed number of discarded samples.

Optional environment settings, identical on both refs:

| Variable | Default | Meaning |
| --- | --- | --- |
| `NETHERMIND_PK64_BLOCKS` | `128` | Segment length, bounded 1–256. The default exercises in-segment head-minus-64 finality advancement; at 64 or fewer both finality modes hold genesis until the final advance. |
| `NETHERMIND_PK64_SHAPE` | all three | Select exactly `Mixed`, `Fanout` or `Transfers` for native qualification. |
| `NETHERMIND_PK64_SCHEDULING` | `serial` | `serial` drains after each adoption; `background` starts the actual worker and waits for final coverage, with a five-minute cancellation bound per segment. |
| `NETHERMIND_PK64_EVIDENCE` | current directory | Parent of a unique retained evidence directory; never deleted with scratch. |

A matched background subset (Fanout, both forks/index arms/finality settings):

```sh
NETHERMIND_PK64_SHAPE=Fanout NETHERMIND_PK64_SCHEDULING=background NETHERMIND_PK64_BLOCKS=128 \
  dotnet run -c Release -- --filter '*PackedHistoryProcessingBenchmark*' --artifacts /owned/results/pk64-background
```

For a smallest native smoke use `NETHERMIND_PK64_SHAPE=Transfers` and
`NETHERMIND_PK64_BLOCKS=2` instead (still both forks/index arms/finality settings).
Confirm selected case names in the log. The existing workflow exposes only its
filter input, not arbitrary env settings. Native/manual runs can set these
variables without a workflow change.
All working databases live under a new unique `nethermind-pk64-*` temporary
directory. Only that fixture-owned directory is deleted. No external state/index
path, host cache drop, snapshot export, network client, SSH, or real data is used.

## What executes

The fixture uses `TestNethermindModule` (production DI) plus the existing
`TestMergeModule`/`MergePluginModule`, with trie state, pruning `None`, synchronous
receipt persistence and `RocksDbFactory` restored for processing DBs and the index.
The merge module supplies production `PoSSwitcher`, merge header/seal/uncles/reward
validation decorators and their normal dependencies; `TestMergeModule` supplies the
existing no-engine-request tracker. Synthetic chain spec, test spec provider and
merge config all declare TTD zero, with zero-difficulty genesis.
No always-valid validator or hand-built processing infrastructure is registered. The test module's small trie caches/prewarm settings remain in
place identically on both refs; this is retained/archive-compatible state, not a
claim to reproduce production cache sizing. Test-only peer/discovery stores are
irrelevant in-memory services, not benchmark state. Native RocksDB module paths are
asserted and logged on Linux.

Synthetic signed EIP-1559 transactions have deterministic varying nonces and
recipients. Per block:

* Transfers: 96 value transfers, rotating across 512 initialized addresses.
* Mixed: 48 transfers, 16 storage updates, eight fanout calls.
* Fanout: eight transfers, 48 fanout calls. Each call executes 16 internal CALLs to
  distinct initialized contracts that increment storage; this is not an SLOAD-only
  two-address benchmark. Writer and leaf counters start at **one in slot zero**:
  this models existing-storage updates rather than Amsterdam EIP-8037 slot creation.
  EIP-8038 charges 10,000 gas for an existing-slot write; the writer transaction and
  each leaf CALL retain their 100,000-gas budgets. Repricing and validation remain on.
  The router discards CALL return flags, so successful outer receipts alone are
  insufficient: independent storage-counter checks below must also pass.

Setup first executes the segment with `NoValidation` **only to produce** valid
state/receipt/BAL roots, asserting every receipt succeeds and checking final writer/
leaf storage counters from the produced final header. Genesis starts at 1 Gwei base
fee; each child uses production `BaseFeeCalculator.Calculate(parent, spec)`, rather
than a fixed fee. Fork fields use empty withdrawals with their computed root,
production parent-derived excess blob gas and zero blob usage, a zero synthetic
parent-beacon root, empty requests, and Amsterdam slot numbers incrementing from
zero. PoS difficulty and nonce are zero. Bloom/BAL genesis fields follow the active
spec; produced receipt/request/BAL commitments still come from execution.

Every independently produced block must pass the registered production
`IBlockValidator.ValidateSuggestedBlock(block, parent, ..., validateHashes:true)`
before its fixture encoding is retained. Every newly decoded block must pass again
after sender/BAL recovery and before the timed invocation. This gates real suggested
header/body/transaction/hash checks as well as the existing measured
`ValidateProcessedBlock`; successful processing alone is not sufficient. Suggested
preflight cost is deliberately outside timing, equally for both arms. These are
synthetic valid block/header checks, not a claim to exercise Engine RPC payload
version/side-channel or consensus-layer beacon proof validation. It creates the matching
pristine genesis in RocksDB and flushes/closes it. Each iteration copies this
closed pristine database to a new working copy, decodes new block instances,
installs supplied BALs and recovers senders/BAL data outside timing. No expected
receipts are inserted into measured storage. The index is initially empty.

Measured processing resolves `MainProcessingContext`, its registered **MAIN**
`IBlockTracer`s, and its production branch processor. The disabled arm passes the
actual `NullBlockTracer.Instance`, never an empty composite. Indexed execution
passes the registered collector through a composite, retaining the actual tracer
policy impact on BAL execution. The production merge module's finalized BAL module
is registered but inactive: `ReconstructFinalizedStateFromBlockAccessLists=false`
is explicit and guarded, so no finalized reconstruction processor is installed.
`ProcessingOptions.StoreReceipts` does not disable validation; a guard forbids
`NoValidation` in measured `ProcessOne`. The last main-module decorator times the
inner successful execution/validation **including synchronous index staging**.
Each processed block is adopted using `TryUpdateMainChain(wereProcessed:true)`;
head identity is asserted immediately. Synthetic finality/safe signals are applied
through `IBlockTree.ForkChoiceUpdated`, never inferred from index lag. All runs
finally advance actual tree finality to the accepted last block and drain.

The writer switch is `Nethermind.Experimental.OtsPackedHistoryWriter`; it is
restored at cleanup. `Nethermind.Ots.PackedHistoryPath` must be absent and
`Nethermind.Experimental.OtsPositionSidecarP1` must be off. Guards reject a
TraceStore database, trace serializer, absent indexed MAIN tracer, baseline tracer,
non-RocksDB measured factory or pruning configuration.

## Metrics and gates

The primary BDN number includes the complete segment plus state flush and small
measurement probes. `PK64_SAMPLE` JSON additionally reports:

* `ProcessAndStageMs`: summed successful inner MAIN `ProcessOne` time.
* `DrainAndFinalityMs`: all serial drains/finality signals or final background wait.
* `FinalAdvanceAndDrainMs`: final head-finality advance and drain, a **subset** of
  the preceding metric; do not add it again.
* `StateFlushMs`: separately identified `IWorldStateManager.FlushCache` boundary.
* `TotalMs` and `BeforeStateFlushMs`: complete segment wall time, including adoption,
  index work/wait and optional flush. Compute full durable-segment throughput from
  **TotalMs**, never from ProcessOne alone.
* `BranchAdoptionAndSamplingMs`: residual including state branch commits, canonical
  adoption, tracing/timing bookkeeping and the coverage sampler. Not pure EVM time.
* Process-wide CPU time, total managed allocated bytes/GC deltas, sampled working
  set and process-lifetime peak working set (the latter is **not per iteration**).
* Linux `/proc/self/io` `write_bytes` delta, otherwise null. It is a process-wide
  kernel-accounted physical-write proxy, not RocksDB WAL bytes, device-wide writes,
  fsync latency, or proof of power-loss durability. Deferred kernel/background I/O
  may cross the sampling boundary. No fabricated WAL/IOPS counters are supplied.
* Post-flush logical DB file bytes (not allocated disk blocks or peak disk usage).
* Once-per-adopted-block observed canonical index lag, sampled **before** serial
  drain. This is a sampled high-water mark, not continuous peak worker lag. Sampling
  reads checkpoint observations only, never a query that can refresh canonical
  coverage or write a finality watermark. Its cost/allocations are included. The
  unfinalized-block high-water mark is a chain-level count before finality signals,
  **not** durable-tail bytes or staging queue occupancy. Alternative A additionally
  reports sampled tail record count, encoded record-value bytes and canonical-tail
  blocks through `TailStatus`; these fields are null in the current design, which
  has no equivalent observation API. They are not whole-database physical bytes.

The default `serial-inclusive-work` mode is a deterministic serial cost benchmark,
**not concurrent-worker throughput**. It drains until `BuildNextAsync` returns
false, including its final no-work pass. The optional background mode includes the
real worker's idle polling (currently up to a second) and a 10ms coverage probe
wait. It does not secretly race a second manual writer or subtract idle delays.
Background mode waits for committed coverage; Alternative A must also reach
`FinalizedCoverage.To == head`, never recent-tail query coverage alone. With the
segment head fixed and all staging complete, one serialized builder pass must
return **no advancement**: it acknowledges final post-publication pruning without
stealing publication work from the background worker. Total/final-advance timing
includes that pass, poll waits and state flush. The worker remains alive until
cleanup; this is **not** an idle/compaction/close barrier or a continuous-chain
throughput model. Dispatch `pk64_scheduling=background` for this distinct profile;
serial inclusive work remains the primary comparison baseline. Earlier readiness-
only background smokes do not establish this stronger acknowledgement.

Iteration cleanup, outside timing, checks every processed block hash/state root/
receipt root, exact encoded consensus receipts and success status, canonical
membership, final head/finality identity, and complete packed coverage. A separate
world-state scope at the final processed header checks slot zero of the writer and
all 16 leaves. Expected values derive from the fixed call graph: writer
`1 + blocks * 16` for Mixed (otherwise one); each leaf `1 + blocks * 8` for Mixed,
`1 + blocks * 48` for Fanout (otherwise one). These checks also run after fixture
production, outside timing, and detect ignored failed inner CALLs even if receipts
and address memberships look correct. It compares
all expected address/block/transaction-position memberships in both directions,
including every initialized recipient, all internal callees, absent writer/router
memberships in light cases, zero and request-predeploy negative controls. These
expectations come from the fixed transaction/call graph, not from index output or
RPC replay. It checks the whole segment without pagination truncation. This is a
synthetic known-address-universe gate, not an exhaustive enumeration of unknown
on-disk keys. Reorg/restart/crash correctness remains the production test suite's
responsibility, not this fixture's claim.

The manifest records each block's hash/state/receipt identities, block/BAL and
individual receipt SHA256s, and expected memberships. Compare shape/fork manifests
across **both index arms and both refs** before interpreting results. Proof includes
exact candidate commit, common-core ancestor, fixture source SHA256, loaded benchmark
and TraceStore plugin assembly paths/SHA256s, runtime and OS. Each verified sample
also records the actual resolved index implementation (or `none` for the baseline);
a branch label or an unused DLL is not evidence of runtime adoption. A source-path allowlist rejects unagreed core deltas from
the pinned core; parent must additionally audit the actual source diff and clean
build provenance. The same source SHA is required on both candidates; candidate
assembly hashes are expected to differ. Source must remain available at its compile
path for this audit (the existing same-checkout in-process workflow does so).

Evidence JSON is retained outside scratch, and every proof/manifest/sample/failure
is also emitted with a `PK64_*` prefix into BDN logs, which the workflow uploads.
Standalone evidence directories are not automatically included by that workflow;
collect them explicitly if needed. Unsuccessful measurement/verification attempts
throw and retain failure records. Preserve full BDN logs, audit `Exception`,
`Invalid Block(s)`, `Unhandled`, `Fatal`, `ERROR` and `PK64_FAILURE`; an unexpected
hit invalidates the run. Do not count failing base arms as usable comparisons even
if the generic workflow only gates its head outcome.

Stop/dispose and working-directory deletion are outside timing. Async container
disposal joins workers and closes database handles before resetting the next copy.
The measured flush is a state persistence boundary, not an Ethereum+index crash
atomicity or hardware power-loss test. OS caches are never dropped, so these are
fresh application/DB caches with potentially warm filesystem cache.

## Narrow candidate binding

Only nested `IndexBridge` knows candidate service types. At setup it selects the
registered `PackedHistory` coordinator when present, otherwise `TraceAddressIndex`.
It binds `Start` and either synchronous `BuildNext(CancellationToken)` or current
`BuildNextAsync(CancellationToken)` before timing, without allocating an artificial
Task for Alternative A. Queries use respectively `FindCandidates` or
`FindPackedCandidates`; their shared `SearchResult<Candidates>` shape is checked
outside timing. Reflection observations read A's `Coverage`, `FinalizedCoverage`
and `TailStatus`; current coverage comes from private `_live.Coverage` (a deliberate,
localized benchmark-only coupling, with a fail-closed missing-member check).
No production visibility change/friend assembly is needed. Both refs must receive
this same source. If APIs change, adapt this **one bridge** and copy it identically;
keep drain, coverage, canonical/finality and exact-position semantics unchanged.
Absence/error/incomplete coverage must fail closed.

No build/test/native execution was performed by the fixture implementation worker.
Native qualification (both forks, both index arms, all shapes, 128-block finality
advance and background subset) and source-identical two-ref execution remain
required before reporting performance results.

## Initial window versus retention/pruning steady segment

The 128-block default exercises head-minus-64 finality but does **not** cross the
mutable design's 128-block recovery-journal retention window. Treat it as an
initial-window comparison, not evidence of mature pruning cost. Dispatch the
existing workflow with `pk64_blocks=256` (or set `NETHERMIND_PK64_BLOCKS=256`
locally) to include 128 blocks of mutable-journal pruning and a longer advancing
finalized prefix. Match segment length on both candidates and their no-index
arms, and report these profiles separately; neither is a mature historical LSM
compaction or full initial archive-sync benchmark. Empty workflow input keeps
the fixture's 128-block default.

## Finality cadence profiles

`NETHERMIND_PK64_FINALITY_STEP=1` / workflow `pk64_finality_step=1` preserves the
continuous head-minus-64 advancement stress profile. Use `32` for a separate
epoch-step profile: each consecutive12-second fixture block represents one slot,
so the finalized height is `floor((head-64)/32)*32`. Real Ethereum epochs have32
slots and can contain missed slots; this is a synthetic cadence model, not CL
finality simulation. Forkchoice is still signalled for each processed block.
The held-finality arm continues holding genesis until the final head advance.

Continuous one-block advancement can overstate A's observed-watermark sync
frequency compared with epoch updates. Keep these profiles separate, including
matching no-index controls. Proof records `finalityStep` and the explicit policy;
older artifacts lacking the field use step1. Peak-unfinalized sampling uses the
actual previously signalled height and can reach96 before an epoch update.

## Synthetic transaction density

`NETHERMIND_PK64_TRANSACTION_SCALE` / workflow `pk64_transaction_scale` defaults
to`1` (light) and accepts`4` (denser). It multiplies every transfer/writer/router
transaction count by four; the independent expected storage increments scale
with it. The100Mblock gas limit, initial state, call fanout, validation, durability
and all membership/receipt/counter gates remain unchanged. There is no new
production index configuration or algorithm.

Actual light-block gas is2.016M(Transfers),2.569472/3.657472M(MixedOsaka/Amsterdam)
and7.03968/12.87648M(FanoutOsaka/Amsterdam). Denser Fanout therefore exercises
about28.16/51.51Mgas, rather than comparing fixed sync costs only against tiny
blocks. Proof records`transactionScale`; per-block manifests include gas,
transaction counts and the unchanged identity/membership evidence. Keep light
and denser profiles separate. Neither models a mature mainnet state, arbitrary
calldata, diverse contracts or cold caches; do not extrapolate overhead ratios
to mainnet. No further workload-profile dimensions are implied.

Dense transactions allow a16Gweimax fee (light retains2Gwei), since sustained
AmsterdamFanout is slightly above the50Mtarget and its calculated base fee grows
over256blocks. This is only a sufficient execution budget; both index/no-index
arms use exactly the same signed transactions and parent-calculated fees.

## Background observer correction

Earlier background artifacts sampled coverage/tail properties after every block
inside timing. Those getters take index locks: despite not publishing or
refreshing data, they can perturb worker scheduling. Retain those measurements
as **observer-instrumented** results, not pure algorithm-only throughput.

The corrected fixture omits per-block index-stat reads in background mode; proof
records`indexSampling=outside-timer`. Post-timed cleanup still checks membership,
complete finalized coverage and retained-tail state. Background peak-lag/tail
fields are consequently null, not zero; a post-timed snapshot is not a peak.
The mandatory final coverage/pruning acknowledgement remains inside timing.
Serial mode has no background worker and retains per-block diagnostic sampling.
Do not pool corrected and observer-instrumented background timings. Existing
serial results are unchanged in timing semantics.
