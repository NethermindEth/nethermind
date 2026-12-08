# Experimental finalized PK64 history

This mode captures address/transaction memberships during ordinary **main EVM execution**, independently of full-trace persistence. `TraceStore.Enabled=false` does not create a trace database, serializer, persisting tracer or TraceStore RPC decorator. Requested traces and uncovered history may use retained archive state; that replay never populates this index.

**Operating limitation:** this writer is currently suitable only for a matched seeded/resumed index with continuous execution handoff and usable finality. General fresh-genesis archive synchronization is not qualified. In particular, a finalized checkpoint above the processed head does not advance publication; the bounded tail can fill before historical execution catches up. Retained execution state alone, an empty index on an already-synced node, or an arbitrarily old index snapshot does not satisfy the bootstrap prerequisites.

## Durable views

- An optional independently verified immutable PK64v1 base anchors genesis, coverage and terminal block identity.
- `OtsPackedHistoryTail` durably stores validated memberships keyed by block hash: block identity, ordered transaction digest, sorted address/position directory and checksum. It does not contain full traces, call trees, bodies or receipts.
- `OtsPackedHistoryFinalized` stores address-oriented packed postings, block identities, a published checkpoint and a durable observed-finality watermark. IDs remain `(blockNumber << 16) | txPosition`; chunks use the existing LogIndex compression codec, not its complete merge/compressor pipeline.

The main-only collector deduplicates memberships. Its processor decorator stages them only after successful execution and processed-block validation, before branch state commit. Ending a speculative block trace does not publish coverage. The coordinator proves adopted-head ancestry and selects staged canonical records; gaps pause certification rather than fabricate an empty result.

## Reorgs and finality

Ordinary unfinalized reorgs select a different retained hash-keyed tail. They do **not** roll back finalized packed chunks. Query results merge immutable/finalized postings with the contiguous canonical tail, preserving complete boundary blocks and lookahead.

Both published coverage and durable observed finality constrain canonical ancestry. A higher finalized signal may not replace a previously observed checkpoint on a contradictory fork, including when publication is behind that watermark. Proven contradictions/regressions fail closed; unavailable ancestry pauses. Finalized publication is atomic across packed/metadata columns and acknowledged by WAL sync. Tail records are pruned only after that acknowledged checkpoint, so restart can recover a publication/pruning boundary without duplicate IDs.

The writer does not infer finality from a fixed head distance. A null/unknown finality signal retains the recent tail without publishing it into finalized history. A known signal above the processed head is likewise unusable by the current proof direction. Supporting historical catch-up against a future finalized checkpoint would require a separately qualified, bounded ancestry-proof/bootstrap strategy; merely removing a height check or increasing retention is not that strategy.

## Bounds and failure behavior

The tail permits at most **16,384 distinct records / 1 GiB of record values**, including retained forks. This is not a whole-directory or whole-process-memory limit. Capacity refusal backpressures main processing before commit; if finality cannot drain the tail, retrying alone does not guarantee progress. A's decoded record cache is bounded at 64 MiB / 256 records, ancestry proof at 131,072 headers, and one finalized atomic append at 128 MiB. Oversized finalized publication pauses while the durable tail remains available until its own bounds.

Storage/validation failures fail closed until recovery/reopen; uncertified or corrupt data is not an empty-history certificate. Cancellation and capacity refusals have separate retry behavior. Shutdown joins the background builder before disposing owned stores. These policies do not claim atomicity between Ethereum state databases and index databases under power loss.

## Configuration and scope

The prototype uses runtime switch `Nethermind.Experimental.OtsPackedHistoryWriter`, `TraceStore.AddressIndexEnabled=true`, `AddressIndexFromBlock=1`, reset disabled and the P1 sidecar disabled. An immutable base may be supplied through runtime data setting `Nethermind.Ots.PackedHistoryPath`. Its genesis/anchor must match the node and all later indexed blocks require captured handoff records. These are experimental runtime settings, not a production rollout recipe; this document does not authorize automatic migration or reuse of existing databases.

With trace persistence disabled, retain archive state for requested trace RPCs plus canonical bodies, receipts and transaction lookup history. Coverage and trace availability are separate: the index certifies memberships, not the ability to replay a pruned historical state. Precompile/unsupported history follows the RPC's conservative fallback rules. Legacy stored-trace and `trace_filter` behavior remain separate.

## Measurement cautions

Non-null tracing can force sequential BAL execution. Callbacks, staging WAL syncs, publication, watermark advancement and pruning all have costs. Recent-tail queries may inspect multiple block-keyed records and verify ordered transaction identities; do not assume the immutable-reader benchmark establishes recent-tail latency. A query that first observes new finality may itself persist its durable watermark.

The synthetic benchmark uses production DI/main execution and independent validity/membership gates with TraceStore disabled. Separate serial/background, retention-window and finality-cadence profiles are documented in [`scripts/packed-history-processing-benchmark.md`](../../../../scripts/packed-history-processing-benchmark.md). Neither a short synthetic run nor process-death store tests prove mature archive LSM behavior, fresh-sync liveness, end-to-end RPC performance or power-loss durability. No zero-overhead claim is made.
