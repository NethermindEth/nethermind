# Architecture

## 1. Rabdi as deployed (established from source and the live chain)

| | Fact | Source |
| --- | --- | --- |
| Network record | chain id / network id 7794095, public RPC `rpc.rabdi.db-chain.testnet.arkiv.network` | `db-chain-networks/networks/testnet/rabdi/metadata.yaml` |
| Execution client | `ghcr.io/arkiv-network/arkiv-reth:v1.0.0` (digest-pinned) — `Arkiv-Network/arkiv` tag v1.0.0 (827a83b), reth fork `custom-golemdb-v2.7.0-v1.0.0` (a91d851), golemdb v1.0.0 (aa20dbe) | `rabdi/images.env`; `arkiv/Cargo.toml` at v1.0.0; `web3_clientVersion` = `reth/v2.7.0-a91d851` |
| Consensus | Lighthouse v8.3.1, 64 genesis validators, `SLOT_DURATION_MS: 2000`, every fork through Electra at epoch 0 (Fulu not scheduled) | `rabdi/config.yaml`, `images.env` |
| Execution forks | Frontier…Prague all at genesis (block 0 / timestamp 0), TTD 0 | `rabdi/genesis.json` |
| Genesis | 2026-10-30 18:40:17 UTC; block 0 `0xa65a2b9e…cbce`, `stateRoot` `0x18f6f205…a9ec` (GolemDB's) | public RPC, reproduced by this plugin |
| Peering | 10 watcher execution enodes (port 30002) and 10 beacon ENRs, discovery off, trusted peers | `rabdi/p2p.yaml`, `run-node.sh` |
| Joining | `run-node.sh`: arkiv-reth + Lighthouse; restores a published snapshot unless `FROM_GENESIS=1` | `rabdi/README.md` |

**Public data.** The public RPC serves every historical block, transaction and receipt, but state (balances,
nonces, entities, queries) at the head only, and its `eth_getLogs` fails (`golemdb segment_range_of(transactions):
NotImplemented`). Peer discovery is off network-wide: the 10 watchers' enodes and ENRs in `p2p.yaml` are the way in,
and they serve blocks over devp2p (`eth/71`) and libp2p. Execution+consensus snapshots are published at
`testnet.snapshots.arkiv.network` (not used here). Lighthouse's genesis sync from the watchers ran at 60–100 slots/s.

**Not OP Stack.** There is no L1, no derivation pipeline, no sequencer feed: Lighthouse drives the execution client
over the Engine API like any post-merge Ethereum chain. `arkiv-op-geth` and `arkiv-op-reth` are the earlier OP
Stack product (last changed July 2026) and play no part in Rabdi.

### The execution client's differences from upstream reth

`arkiv-reth` is reth's Ethereum node with these substitutions (`arkiv/bin/arkiv-reth/src/node.rs`,
`crates/arkiv-reth-executor/src/lib.rs`):

1. **No EVM.** `ArkivEvm::transact_raw` replaces revm for user transactions: a call to `0x4400…0044` runs the entity
   engine (`execute(Operation[])`, the `entityNonce`/`customAttributeNames`/`attributeTypeId` views, the protocol-only
   `purgeExpired`), anything else is a plain transfer (21 000 gas, floored at EIP-7623's calldata cost), and `CREATE`
   is a typed invalid transaction. System calls (EIP-4788, 2935, 7002, 7251) still go to revm.
2. **Fees.** EIP-1559 as revm applies it, except that the base-fee share of an entity transaction's *storage* gas
   is credited to the pool account `0x4400…0044` instead of burned. Gas for entity operations is GolemDB's metering
   priced by the genesis' `config.arkiv.golemdb.metering` weights (`arkiv-tokenomics`).
3. **Base-fee floor.** `next_base_fee = max(eip1559(parent), genesis base fee)` (`arkiv-reth-chainspec`), 1 gwei on
   Rabdi. This is why every Rabdi block has base fee exactly 1 gwei.
4. **State and state root.** Balances, nonces, entities, the query index and minting nonces all live in GolemDB.
   The header's `stateRoot` is GolemDB's commitment (`ArkivStateRootStrategy`); reth's Merkle stages are disabled.
5. **Protocol purge.** The producer adds one `purgeExpired(bytes32[])` per block, from a fixed sender with
   `nonce == block number`, `gasLimit == 1 000 000`, `maxFeePerGas == 2^128−1`; it skips sender checks and fees and
   deletes up to 10 expired entities.
6. **Storage of blocks.** Headers, transactions and receipts go to GolemDB's immutable-data segments, outside the
   state root; reth's own database is never written after genesis.
7. **No rewind.** GolemDB commits are final; the store reads at its committed head only (v1.0.0). Historical, sibling
   and descendant calls are refused ("arkiv serves state at the chain head only … (see #145)"); the reference's state
   provider (`arkiv-reth-golemdbprovider/src/lib.rs:113` at v1.0.0) waits for the canonical tip to be committed before
   it answers a call at that tip.
8. **RPC.** `arkiv_query`, `arkiv_getEntity`, `arkiv_getEntityCount`, `arkiv_debugEntityExists`,
   `arkiv_getBlockTiming`.

### GolemDB

GolemDB is a cell-oriented, Merkleised, historised database on MDBX: records of typed cells, a bitmap/term index
over indexed cells, a branch-only Merkle trie committing cells and index terms, immutable-data segments for
append-only rows, branches with frames (checkpoint/rollback) for transaction atomicity, and seal/commit for block
atomicity. **It is integrated into Rabdi** — it *is* Rabdi's state (`arkiv/crates/arkiv-golemdb`,
`arkiv-golemdb-state`) — and its root is consensus. It does not use Ethereum's state trie. Entities are records keyed
by entity key; accounts are records keyed by address with `$balance`/`$nonce` cells; expiry is the `$expiresAt`
cell, enforced by the purge transaction and filtered at read time; the Merkle commitment is computed at seal.
Determinism requirements: identical genesis settings (cell/record limits, hash function, metering weights, segment
schemas — all part of the root), identical operation order, identical metering.

## 2. Where the plugin plugs in

```
                Lighthouse ──Engine API──▶ Nethermind (unchanged core)
                                            │  devp2p (eth/71) ◀──▶ arkiv-reth watchers
                                            │  BlockchainProcessor / BranchProcessor
                                            ▼
                    ┌───────────── ArkivBlockProcessor (subclass of BlockProcessor) ─────────────┐
                    │ ProcessOne: ArkivChain.Execute(block) ──P/Invoke──▶ libarkiv_ffi            │
                    │                                   reth's executor + ArkivEvmFactory        │
                    │                                   over GolemDB; commit iff root == header  │
                    │ system calls ─▶ EVM (mirror state)                                           │
                    │ each user tx ─▶ ArkivTransactionProcessor: takes its native receipt          │
                    │ FinalizeBlock: mirror accounts into the trie, header.StateRoot = GolemDB's  │
                    │ producing: purge tx first, then pool txs one by one through a native build  │
                    │   session (taken or refused by Arkiv's executor); root of the sealed branch │
                    └────────────────────────────────────────────────────────────────────────────┘
```

| Concern | Mechanism | Core change? |
| --- | --- | --- |
| Block execution | `IBlockProcessor` → `ArkivBlockProcessor` (DI, scoped) | no |
| Transaction execution, eth_call, estimateGas | `ITransactionProcessor` decorator | no |
| Header state root | `FinalizeBlock` override; `IGenesisBuilder` decorator for block 0 | no |
| Opening state by header | `IWorldStateManager` and `IStateHeaderProvider` decorators open a header at its block's local trie root (looked up by block hash), not at its GolemDB root | no |
| Base-fee floor | `Eip1559BaseFeeMinValue` (existing Nethermind feature), set from the genesis base fee when the chain spec (Rabdi's genesis file) leaves it out | no |
| Arkiv RPC | `IArkivRpcModule` (`arkiv` namespace) | no |
| State sync | `IStateSyncRunner` → `ArkivStateSyncRunner`: the cells of a peer's GolemDB state over the `arkiv/1` satellite capability (`ArkivProtocolHandler`, `IP2PCapabilityResolver`), from which the node builds its store, checked against the header's state root, and its account trie; an `IFullStateFinder` decorator (`ArkivFullStateFinder`) answers with the store's block however far the headers moved on, as an Arkiv node has state for no other | no |
| Execution witnesses | refused: `IRpcCapabilitiesProvider` decorator (`ArkivEngineCapabilities`) leaves out every witness capability, so the Merge plugin installs no witness capture; the engine witness handlers and `IWitnessGeneratingBlockProcessingEnvFactory` replaced by `ArkivWitnessRefusal`; an `IJsonRpcServiceConfigurer` decorator (`ArkivSszEndpoints`) leaves the witness resources out of the SSZ-REST `GET /engine/v1/capabilities` and answers an authenticated payload witness `GET` at a fork the endpoint serves with the refusal (HTTP 404, method not found) | no |
| Block production | `ArkivBlockProcessor` on a `BlockToProduce` (purge prepended, native build session); `IBlockProductionTransactionPicker` → `ArkivTransactionPicker` (nonce, balance and fees left to Arkiv's executor) | no |
| Storage | `arkiv` RocksDB (keyed DB via `AddDatabase`) + the GolemDB store directory | no |
| Consensus, sync, peers | Nethermind's merge sync, devp2p, Engine API as they are | no |
| Precompiles / opcodes | none: Arkiv runs no EVM for users | — |

**Calls at a held tip.** With `Arkiv.HoldHeadBlock` (the default) the canonical tip is executed and held over the
store's committed head, and committed only once a block builds on it. An `eth_call` or estimate at that exact tip is
answered at once, over the committed parent's state, without committing the tip; the reference waits for the tip's
commit instead (see item 7). A hold lives in the store's memory, so after the store was opened again (a restart, a
restore) the first such call executes the tip once more over its parent and holds it again, still without committing
it. A call at any other block is refused.

## 3. Storage model

Three stores, one per kind of data:

1. **GolemDB** (`<db>/arkiv_golemdb`): Arkiv's consensus state at the head, exactly as `arkiv-reth` keeps it, committed
   block by block and tagged with the block hash. The plugin never writes it except through Arkiv's own executor.
2. **Nethermind's databases**: blocks, receipts, the tx index, and an **account trie** (archive, patricia). The trie is
   a mirror: the balance and nonce of every account a block wrote come from Arkiv's execution result for that block
   and are set in the trie as the block is processed, which for a held import or a built block is before the store
   commits the block; system-contract state comes from the system calls Nethermind runs.
   Its root is local — it is not in any header — and serves `eth_getBalance`, `eth_getTransactionCount` and
   `eth_getProof` at any past block.
3. **The `arkiv` database**: (a) block hash → local trie root, which is how the world-state manager and the header
   provider open a header as state (keyed by block hash, as sibling blocks can share a GolemDB root and still need
   their own trie roots). Witness generation would walk the header's own state root instead, which no trie the node
   keeps has, so witnesses are refused on Arkiv blocks ([README](../README.md#prototype-limits)); (b) each
   committed block's native result under its hash; (c) the entity archive: per entity key, the blocks that touched it
   and its `arkiv_getEntity` JSON after each.

### Keeping GolemDB and Nethermind in step

GolemDB has no rewind and opens a block only over its head. `ArkivChain` handles every way the two can diverge:

| Situation | Handling |
| --- | --- |
| Block's parent is the store's head | execute and hold the result; a root that does not match the header refuses the block. The block is adopted only once it has passed the rest of its import, as `HoldHeadBlock` says: committed at once with `false`, or kept held until a child or a build adopts it. Its local trie root is staged by the import and written to the `arkiv` database when the import accepts the block; until then the staged root is read, unless a written one is cached. A build maps no root, on the main state either (`Blocks.BuildBlocksOnMainState`): its block's import does. Every write of a root and its caching, and every cache fill from the database, run under one lock (the staging lock), so the cache and the database end with the root written last. A store swap writes its block's root in its publication's batch, and caches it once the batch is written. A refused block commits nothing of its own, though bringing the store to its parent can already have adopted an accepted held ancestor |
| Block already committed (restart that lost Nethermind's last blocks, a retried branch) | replay its cached result. Before each native adoption attempt, the exact result and a pending-block marker are WAL-synced. On restart, a matching native head finalizes the staged metadata. Otherwise the marker is withdrawn so the block can be executed again; its result row stays, so a read-only run, or a committing run once the head has moved, can still be answered from it |
| Store behind (parent is a descendant of the head) | execute the missing blocks from Nethermind's block tree |
| Reorg below the head | find the store copies on the new branch's ancestry; refuse while an earlier swap's `.restore-backup` is still there, before any copy is sized, staged, opened or swapped in; then copy the newest usable store copy on the new branch's ancestry to same-filesystem staging (beside the store directory, which a start requires to be neither a mount point nor a symbolic link, so both renames of the swap stay within one filesystem) and validate its persisted native tag/root against that checkpoint's ancestry. A copy too large for the reported free space is skipped without copying, and one that cannot be read or fails validation is skipped, for the next older one. The restore ends instead on a failure to write the staging; on a failed staging copy that cannot be removed; and on a failed open of the staged copy, other than the managed invalid-data exception, after which the staging check fails: listing the staged directories, or creating, writing or flushing a 64 KiB test file in one. That error names the step and keeps the open's error as its cause. Any other failed open counts as the copy's, a local cause the check does not reproduce (descriptor pressure, say) included, since the native open reports no OS error. With no copy restored, the error is the last unusable copy's, or the space the smallest needs when every copy was skipped for space. Then journal a live→backup and staging→live swap; publish the managed head/entity history and record the published phase in one batch, remove the backup, clear the journal, and replay forward (see the steps below). Two ranges differ here: the archive repair in that batch holds the entity snapshots from the common ancestor of the old and the new branch to the restored copy's own head, with the repair writes its scan of the `arkiv` database finds; the replay then runs from that head to the requested parent |
| Wrong state root | `InvalidBlockException`; nothing committed |
| A transaction Arkiv's executor refuses, or a block it cannot decode | `InvalidBlockException`; nothing committed. A failure of the node's own (the store, the native library) is reported as an error, not as an invalid block |
| Read-only processing (a block processed with `ProcessingOptions.ReadOnlyChain`, the only option that makes an Arkiv run read-only) | a block with a cached result is answered from it, whatever its parent; any other block runs as a dry run over the store's committed head, discarded. An uncached block on any other parent, the held tip's child included, fails with `NotOnHead`, a local error rather than an invalid block, and moves nothing: the store is never adopted, replayed or restored toward it. A read-only run maps no local trie root. Tracing (`debug_*`, `trace_*`) does not come to `ArkivBlockProcessor`: the trace modules replay blocks on the block processor a chain registers under `TransactionTraceModule.BlockProcessorKey`, and Arkiv's (`ArkivTraceBlockProcessor`) refuses each replay before any of it runs, at the head or below it, with "Arkiv transactions run no EVM and cannot be traced"; Arkiv's transaction processor refuses a replay on any other processor too ([compatibility](compatibility.md#rpc)) |

### When the process stops part-way

Each step that changes the store or the `arkiv` database, what is durable if the process stops (or the step fails) in
it, what the next start does, and what is left to the operator. This is what the named tests show for a process that
stops (killed, or crashed) or a step that fails; it is no promise for a power loss, where directory renames are not
synced.

| Step | Durable when the process stops in it | Next start | Operator | Tests |
| --- | --- | --- | --- | --- |
| Native adoption of a block: its result and a pending marker naming it are written and WAL-synced, then the store commits the block | before the sync: the store has not committed the block (a held block lives in the store's memory), but the marker and the result may already have reached the database, and a result row the block had from an earlier run stays. After it: the marker and the result; the store has committed the block or not | the marker is resolved before anything else: if the store's head is the marked block, the managed record is written from the staged result (next row); otherwise the marker is withdrawn, the result row kept, and the block executes again when it comes back. Until recovery resolves the marker, recording the adoption or withdrawing the intent, the registered `arkiv_*` state reads, raw native-backed RPC and new served copies are refused; `arkiv_getBlockTiming` still reads the canonical head's header, and an account read that names no block is still answered under the execution lock | none | `A_wal_failure_before_adoption_discards_the_staged_result_for_retry`, `A_block_whose_intent_failed_is_adopted_by_its_own_retry`, `A_block_held_before_a_restart_is_staged_once_before_its_adoption` |
| Managed record of an adoption: the managed head, the block's entity history (or its unknown-history height) and the cleared marker, in one batch | a stop: all or none of the batch, as RocksDB, which the node uses, writes a batch atomically (a database that writes a batch through keeps the writes before a failing one). With `EntityHistory` on, the step reads each touched entity's index while it fills the batch, and a read that fails there still writes the entity rows added before it, but not the head and the cleared marker, which come last. The marker and the result stay until the whole record lands | the batch is written again from the staged result, as above; entity rows already written are written again with the same values | none | `A_managed_batch_failure_after_held_adoption_recovers_staged_entities` |
| Block-tree replay (a store behind its block tree, or the replay after a restore): each block is adopted as in the two rows above, one at a time | every block adopted before the stop, with its result; the result of a block the store had adopted earlier is kept even when its new marker is withdrawn | the store and the managed head stay at the last adopted block; the next import replays the rest from the block tree. After a restart, re-executing the one held tip is logged at Info, any longer replay at Warn | none | `After_a_restart_committed_blocks_replay_and_the_chain_continues`, `An_interrupted_replay_keeps_the_archived_result_for_a_later_restore`, `Executing_the_held_tip_again_after_a_restart_is_not_a_warning` |
| Store copy (checkpoint, or the copy a state file is made from): copied under an unfinished name, then renamed | the live store is untouched. A copy, a state file or a copy being removed has a name nothing reads until it is complete | removes unfinished checkpoints, and everything under `<store>.served` | none | `A_replayed_copy_replaces_an_unusable_one_and_a_start_removes_unfinished_copies`, `A_start_removes_what_an_earlier_run_served_and_left_unfinished` |
| Checkpoint swap (restore): the pending journal is written and WAL-synced before any rename; then live → `.restore-backup`, staging → live; then the managed head, entity history and published phase in one batch; then the backup removed and the journal cleared | pending journal: the old store, as live or as the backup. Published phase: the new store and its managed head. A swap that fails while the node runs is recovered at once. After the live store is closed, recovery follows the durable journal: a pending swap restores the previous store, and a published swap keeps the new one. The journal may already be clear. Journal recovery comes in two phases around the check of the store directory: a pending swap is undone before it (the backup put back, the staging removed, the journal cleared); a published swap keeps its journal and its backup through it, and once the store opens with its native head at the managed head, the opener tries to remove the backup and clears the journal, also when the removal fails (a Warn names the backup, which then refuses every later restore and install until it is removed). The store directory is checked as at a start, before the store is opened again, and a missing or emptied directory is refused while the arkiv database records progress, before a store is created or opened and with nothing else written. A reopen that finds a genesis store checks the last install's record before it takes the head back to genesis, so a reopen that fails there leaves the head and the entity history as they were. The rewind then writes the head, the removal of the entity history above genesis and the history-tracking stamp in one batch, after every read it needs: a read that fails writes none of them, and on RocksDB, whose batch is applied only when it completes, neither does a write that fails; a database whose batch writes each change at once can keep part of the rewind, and a later step of the open that fails leaves the whole rewind written, with its stamp; recovery that completed before the check (of a restore's journal, of an unrecorded adoption) keeps its effects. If recovery, the check or the reopen fails, the store stays closed, and the operations that need the native store try again: an import, a block's acceptance, a build and an install each time; a read for a request (an RPC, a call, an account read or a registered read) and a copy made in the background for a peer at most once every 5 s, throwing the failure of the last of their tries in between. A failed try throws an error naming both failures, and a copy made in the background for a peer logs it. A registered read that needs the native store tries that reopen (or, within 5 s of a failed try by a read for a request or by a copy made in the background for a peer, throws that try's failure) before the one-time rebuild of an older database's entity history, so one refused again runs no rebuild, though before a later step of the reopen fails it can still have written the recovery of a restore's journal or of an unrecorded adoption, or the rewind to a genesis store, whole with its stamp when a later step fails (on RocksDB a failure within the rewind writes none of it). An operation that needs no native store, such as offering a copy already made or a managed-only answer (a past entity among them), does not reopen it. The retry runs journal recovery, the start's check of the store directory and the native opener's start-up mode, not the start's checks of the configured location; the installed identity is published again from the root written last for the reopened block. A restart recovers as after a stop | before the native store opens, the directories are checked against the journal: a pending journal rolls back (the candidate removed, the backup moved back to live, the journal cleared), and a staging directory without a journal is removed when the live store is there. With a published journal the live store is opened, its native head checked against the managed head, and then the backup removed and the journal cleared. A journal the directories do not fit (a published one without a live store or with a staging directory left, a pending one with neither the live store nor its backup, or with both a candidate and a staging directory) stops the start and leaves the directories as they are | if removing the backup fails, a Warn names its path, the restore stands and the journal is cleared, so no start retries the removal; that backup refuses every later restore and install before either changes anything, until the operator removes it. A start the journal stops needs the operator to choose the store to keep. The renames need a store directory that is neither a symbolic link nor a mount point: a start refuses either before anything is opened, and the operator points `Arkiv.StoreDirectory` at a plain directory (mount points are read from `/proc/self/mountinfo`, so on Linux) | `An_interrupted_checkpoint_restore_rolls_back_before_native_open` (both rename phases), `A_store_directory_that_is_a_symbolic_link_is_refused_before_anything_is_opened`, `A_store_directory_that_is_a_mount_point_is_refused_before_anything_is_opened`, `A_restore_whose_journal_write_fails_is_undone_by_its_journal_and_can_be_retried`, `A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import`, `A_rollback_that_fails_after_a_failed_swap_is_tried_again_by_the_first_operation_that_needs_the_store`, `A_rollback_tried_again_over_a_missing_store_is_refused_as_a_start_is`, `A_rollback_retried_by_reads_is_tried_at_most_once_per_interval`, `A_read_within_the_interval_after_the_serving_workers_failed_try_throws_its_failure`, `A_rollback_retried_by_reads_is_paced_by_elapsed_time_not_by_the_wall_clock`, `A_restore_that_fails_after_its_publication_with_its_store_missing_makes_no_genesis_store`, `A_published_restore_marker_finishes_backup_cleanup_after_restart`, `A_swap_whose_archive_scan_fails_writes_none_of_its_publication(restore)`, `A_backup_a_restore_cannot_remove_is_kept_and_refuses_the_next_swap_until_it_is_removed`, `A_leftover_restore_backup_refuses_a_restore_before_any_copy_is_staged`, `A_reopen_whose_rewind_to_genesis_fails_writes_none_of_it`, `A_reopen_that_fails_after_its_rewind_to_genesis_keeps_the_rewind_with_its_stamp` |
| State sync, up to the install: the state file and the store built from it in `<store>.incoming`; the account trie in the state database | the genesis store, untouched. Trie nodes nothing refers to are harmless | removes `<store>.incoming`; state sync starts over | none | `A_node_stopped_in_any_phase_stays_at_genesis_with_nothing_left` |
| State sync, the install: the swap of the row above, with the built store as the staging; its batch writes the head, the block's local trie root, "entity history unknown from block 1" and the install record | pending journal: the genesis store, as live or as the backup. Published phase: the installed store with all of the batch | as for a restore: at genesis, and state sync starts over; or at the installed block | none | `A_stop_at_any_step_of_an_install_leaves_genesis_or_the_installed_state` |
| State sync, the report to Nethermind (`ITreeSyncStore.FinalizeSync`): then the install record is marked as reported | the installed store and its record, marked or not | the runner reports an unmarked install again, which changes nothing the second time | none | `An_installed_state_is_reported_until_that_is_recorded` |

## 4. Choices considered

| Option | Verdict |
| --- | --- |
| Reimplement GolemDB + executor in C# | Rejected: ~100k lines to keep byte-identical (Merkle encoding, metering, query engine) with every upstream release. |
| Run arkiv-reth as a side service and copy its results | Rejected: that is depending on another client's execution. |
| GolemDB as a separate local service | Unneeded: the store is a library with an in-process API; a process boundary adds failure modes (the Arkiv team notes the same for their A/B harness). |
| **Native FFI to Arkiv's own crates, pinned to the deployed tags** | **Chosen**: the state transition is the network's by construction; Nethermind executes every block itself. |
| Nethermind core changes | None: the seams already exist as DI services, and Arkiv decorates the forkchoice-update handler, the Engine API capabilities, the witness methods, the SSZ-REST endpoints, the testing namespace and the full-state finder from inside the plugin. |
