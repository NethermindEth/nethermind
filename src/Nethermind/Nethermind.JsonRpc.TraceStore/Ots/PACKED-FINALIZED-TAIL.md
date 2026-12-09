# Experimental state-coordinated finalized PK64 history

This writer captures address/transaction memberships during validated **MAIN execution**. Only finalized blocks enter packed history. Canonical (currently accepted) blocks are not necessarily finalized: ordinary reorgs select another retained hash-keyed tail without rewriting finalized chunks.

This is an experimental implementation, not a qualified production recovery or mainnet performance claim. Native crash/restart, power-loss ordering, actual backend identity and sustained threshold-crossing benchmarks require independent execution evidence.

## Runtime selection

For an actual Runner process, set:

```text
TraceStore.Enabled=false
TraceStore.AddressIndexEnabled=true
TraceStore.AddressIndexFromBlock=1
NETHERMIND_PK64_STATE_COORDINATED=true
NETHERMIND_PK64_FINALIZED_BUFFER_MIB=250
```

The environment opt-in accepts exactly `true` or `false`; unset means false. The buffer defaults to **250 MiB** and accepts a positive decimal integer up to **500**; use `500` for the second experiment. The unit is encoded membership-record bytes, **not measured managed-heap consumption** or RocksDB memtable size. Small byte/block budgets can be supplied internally by tests. Reset and the P1 sidecar must be off. The legacy AppContext writer switch still selects the durable fallback when the environment opt-in is absent.

RAM coordination requires the actual `FlatStateActivationPolicy.ShouldTurnOnFlatDb()` decision, not merely `FlatDb.Enabled`. Import/migration configurations and an existing migration cursor conservatively select the **per-block-durable fallback**, as does patricia/HalfPath. One startup log reports the loaded TraceStore assembly location, its file SHA256, informational version, resolved recovery mode, range parent and encoded buffer target. Single-file or unreadable assemblies explicitly report identity unavailable; benchmark qualification must reject that rather than guess a DLL hash. Do not describe fallback measurements as RAM-coordinated results.

An optional immutable base still uses `Nethermind.Ots.PackedHistoryPath`. It cannot be combined with a non-default explicit start.

## Explicit partial history

Set `AddressIndexFromBlock=N` for a snapshot whose canonical parent is `N-1`. Both owned databases persistently bind the configured start, genesis and that parent's hash. Missing parent identity or incompatible existing bindings fail closed. This is an explicit partial range, not an empty full-history seed: coverage is absent until a captured block at `N` exists, then starts at `N`.

A finalized signal below an otherwise untouched partial anchor is allowed only with hash-parent ancestry proof; the anchor itself is not advertised as finalized history. Once real finality at/above the anchor is observed or packed publication advances, regression protections apply.

Packed OTS searches return unavailable when traversal reaches below the partial range or an uncaptured gap. They neither silently report empty history nor replay the EVM to fill the index. A page wholly within captured coverage may succeed using whole-block lookahead. `ots_traceTransaction` remains an explicitly requested archive replay and never stages memberships. Keep canonical bodies, receipts and transaction lookup history; requested traces additionally require retained archive state.

## Recovery ordering

`PackedHistoryRecovery` owns staging and its database independently of `PackedHistory`, BlockTree and the worker. A barrier decorator depends on that owner, so state teardown retains checkpoint storage after worker stop. The shared lock serializes staging, checkpointing, selection and publication; the callback never acquires the worker lock in the opposite order.

In flat mode, fresh validated blocks initially change RAM only, after database schema initialization. `IStatePersistenceBarrier` runs a recovery drain that writes **all validated staged hashes, including non-canonical branches**, in one record/manifest batch with one throwing `SyncWal`. A checkpoint preserves recent records; it does not require permanent packed publication.

The following flat boundaries checkpoint before making state recoverable:

- `PersistenceManager.PersistSnapshot`: before its state write batch.
- `ConvertCompactedRange`: once before the batch of base conversions.
- `ConvertSingleBase`: before its first conversion.
- `PersistPersistedSnapshot`: before folding a disk snapshot into the base.
- `PersistInMemoryTailForShutdown`: once before tail conversion.

`PersistedSnapshotLoader.ConvertAndRegister` fsyncs arena/blob data and publishes the catalog before the manager removes RAM snapshots. Base persistence publishes the current StateId before removing its snapshots. `FlatDbManager.HasStateForBlock` rechecks the base after repository lookup, covering the transition. Flat StateId includes block number and root, but not block hash: after staging, the MAIN processor checks `IStateReader.HasStateForBlock`. Already available state forces a conservative checkpoint before returning to branch commit/adoption. This includes RAM reuse and can produce extra writes; lookup/checkpoint failures propagate, never become “state absent.”

After abrupt loss, records beyond the normal state restart boundary may disappear. Ordinary MAIN state replay regenerates them. A same-chain restart head below persisted finality observations or packed publication pauses indexing until replay catches up, with ancestry proof rather than unsigned height arithmetic. Missing proof pauses; contradictory hashes fail closed. Uncaptured state-ahead gaps never become coverage certificates. There is no indexing-only replay mechanism.

Trie is deliberately not qualified for RAM coordination. Root/top batches can reach WAL before a node-storage flush, full pruning has direct persistence paths, and an already existing/empty root can be reused. Its validated memberships therefore remain synchronously durable **per block**, before branch commit. No flush-only trie safety claim is made.

## Publication, queries and costs

Recent canonical postings are address-oriented sorted block lists. Selection changes update those lists; a sparse address query does not load every recent block. Matching blocks still verify hash/parent/ordered transaction identity. IDs remain `(blockNumber << 16) | txPosition`, with checksums, deduplication, whole boundary blocks and lookahead preserved.

The finalized-but-unpacked portion is counted separately from the unfinalized portion when deciding publication. At its target, pressure, or explicit internal `FlushBuffered`, publication drains bounded batches of up to 64 blocks / 16 MiB encoded input. An address's existing packed tail is read and merged once per batch, not once per block. Each packed checkpoint syncs once, followed by one durable-tail prune batch if needed. `BuildNext(CancellationToken)` remains the ordinary one-step/reflection entry point; `FlushBuffered(CancellationToken)` forces residual finalized publication for completion accounting.

Observed finality has an independent durable signal and executed-ancestry watermark. Future finality certifies executed ancestors only by actual hash-parent proof. Proof work is limited to 4096 headers per step, retaining per-descendant sparse checkpoints plus a bounded near-head hash window; moving head does not discard traversal progress. Productive proof steps yield instead of sleeping one second. Missing ancestors retain memberships and eventually backpressure rather than drop them.

**Not all disk work is batched.** Finality metadata is synchronized when observations advance; with a fixed future signal, its executed watermark can advance once per block. Queries can observe and synchronize finality. Reusable-state checkpoints may also occur before a buffer fills. These costs must be included and measured, not relabeled as amortized packed merge work. Power-of-two debug counters report checkpoint/publication progress; startup/stop logs report recovery mode and boundary/reuse calls. Internal reflection-only `BufferStatus` distinguishes canonical unfinalized and finalized-not-packed blocks/encoded bytes, all retained records, durable records, and checkpoint-unprotected RAM payload. It also exposes peak finalized encoded bytes and threshold/capacity/forced publication-trigger counts. The coordinator stop summary includes finality metadata commits, packed batches/blocks and proof-header work. These snapshots belong outside timed background observer paths; they are not heap measurements. Once at stop, the summary also samples whole-process `PeakWorkingSet64` as `processPeakRssBytes` and `GC.GetTotalMemory(false)` as `sampledManagedBytes`. Neither is index-attributed heap usage: process peak RSS includes other node components and native memory, and the managed sample does not force a collection.

## Bounds and remaining qualification

The shared tail permits at most **131,072 distinct fork records / 1 GiB encoded values**. Record pressure starts at **98,304 records**; encoded-byte pressure remains **768 MiB**. This leaves room for a 500-MiB finalized cohort of roughly 52,429 records averaging 10 KiB, rather than forcing publication at the former 12,288-record pressure point. Very small/empty records, retained forks or a large unfinalized backlog can still trigger publication earlier: qualify the actual cohort and capacity-trigger counters, not the configured target alone. The manifest remains bounded to 5 MiB with unchanged record encoding and anchor/schema validation; older readers fail closed on manifests exceeding their smaller bound.

These are encoded-payload limits, not a whole-process or exact managed-memory cap: RAM postings, dictionaries, decoded cache and proof metadata add bounded overhead. The decoded cache is limited to 64 MiB / 256 records; canonical ancestry shares the 131,072-record hard bound; proof state to four descendants with at most 8192 sparse headers and 8192 recent hashes each. Sparse spacing increases when needed. A finalized atomic write batch remains capped at 128 MiB. Capacity refusal backpressures before state commit; absent finality/proof may require operator intervention rather than infinite retry.

WAL/batch failures poison the affected owner until reopen. Cancellation before commit is retryable; an atomic commit is not interrupted halfway by cancellation. Successful packed synchronization precedes pruning; replay/reopen tolerates a surviving durable tail alongside already packed data.

Graceful stop first rejects further MAIN staging and joins the worker, then checkpoints retained RAM and force-drains only the already ancestry-proven finalized canonical suffix. It does not observe new finality, perform additional ancestry walks, or replay the EVM. A changed head, a membership gap, capacity or a 30-second cancellation budget can leave packing unfinished; the stop log reports the outcome and remaining encoded buffers, and faults propagate rather than discard journal records. The budget is checked between atomic batches: an in-flight native write/WAL synchronization is not interruptible and can exceed that wall-clock interval. Disposal still closes worker-owned stores after a drain failure; the independent recovery owner remains available to state teardown. Abrupt crashes cannot run a final save.

Finite-batch benchmark completion must include this final drain and state shutdown, or report its elapsed time and remaining backlog separately. A timed processing interval that excludes owed packing is foreground-only, not inclusive throughput.

Non-null tracing still disables the BAL parallel execution policy. This implementation does not make collector callbacks transaction-parallel, and does not claim the no-index baseline has the same execution policy. Report MAIN-only and inclusive completion separately, including checkpoint/publication backlog, final residual drain, memory, state flush and finality metadata syncs. Existing synthetic numbers do not establish mainnet overhead or 250/500-MiB amortization.
