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
| State sync | `IStateSyncRunner` → `ArkivStateSyncRunner`: a peer's GolemDB store over the `arkiv/1` satellite capability (`ArkivProtocolHandler`, `IP2PCapabilityResolver`) from a trusted peer, its head commit checked against the header, account trie rebuilt from it; an `IFullStateFinder` decorator (`ArkivFullStateFinder`) reports the block of a completed peer install as full state however far the headers moved on, where a cold search of Nethermind's own finder checks 128 candidate headers down from each of the head and the best known header (a warm one can also reach back to the height it found last). It does so only while that store is the open native store at that block, canonical, with the local trie written for it: the install's publication records the block (kept once the install is finished, replaced by the next peer install), and at each start, at each install's publication and after a swap rolled back the record is checked against the open store's native head and the recorded head, and the root mapping written for the block is read (a root only staged for it does not count), under the staging lock; the finder looks the trie up by that root; a later write of the block's mapping (an import of the same block accepted after the install) replaces that root. The answer is withdrawn before a block is adopted on the store, whether or not its record then succeeds, until a store is checked again | no |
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
| Block's parent is the store's head | execute and hold the result; a root that does not match the header refuses the block. The block is adopted only once it has passed the rest of its import, as `HoldHeadBlock` says: committed at once with `false`, or kept held until a child or a build adopts it. Its local trie root is staged for its owner (the import, or a kept testing build) and written to the `arkiv` database when that owner accepts the block; one owner's refusal does not drop another's, and of the roots staged for a block the one staged last is read, unless a written one is cached. A kept testing build also writes its root as owed before `testing_commitBlockV1` can make the block canonical; an owed root is read wherever none is written, so the block keeps its root when the acceptance fails or never comes, after a restart too, and an acceptance by any owner that owes it removes it in the same batch as the written root, even while another owner still owes one (that owner can still accept or discard its own), while a drop removes it only once no other owner of the block still owes one. Every write of a root and its caching, and every cache fill from the database, run under one lock (the staging lock; no holder of it then takes the execution lock): ordinary writes, an owner's acceptance, a cold cache fill, and an install's publication, whose batch, WAL sync and cache set are one step under it, inside the execution lock. So the cache and the database end with the root written last: an import's acceptance of the installed block after the publication writes its own root over the install's (the install record then reads as none, unless the two roots are equal), and one before it is written over. A publication that fails after its batch caches the root the database then holds for the block, as one that succeeds does, before the lock is let go (a recovery from a journal written as published keeps that mapping with the new store); one whose step wrote no root leaves the cache as it was, and one whose database cannot be read back drops the block's cached root. A root an import of the block staged and has not accepted is read only while no written root is cached for the block, and a later acceptance writes over the install's, as always. A failed write of an import's root can be retried on the live import; disposing the import drops what it has not written, and the block stays adopted without it. An acceptance that fails while adopting needs recovery, not a retry: a held block marked accepted before its intent failed to sync can still be adopted by a child, and its import's staged roots are then dropped unwritten. A refused block commits nothing of its own, though bringing the store to its parent can already have adopted an accepted held ancestor |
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
| Store copy (checkpoint, or a copy to serve): copied to `<name>.partial`, then renamed | the live store is untouched. A checkpoint that replaces one of the same name removes the old one only once the new one is complete: a stop between the removal and the rename leaves the name without a usable copy and the new one unfinished. A stop after the rename (or a served copy's label) and before the older copies are removed leaves three finished copies. A served copy's label is written in full under `<copy>.label.partial` and renamed over the old one, so a stop leaves the old label or the new one | unfinished checkpoint copies are removed at start, and a third finished one before the next copy's space check; unfinished and unlabelled served copies, and labelled ones older than the two published last (by the publication number each label holds; none while a label without one is there, until the next copy attempt), at the first serving request, which keeps those two in the order they were published, and with them the labels of missing copies and what a stop left under `.label.partial`, which each copy attempt also removes before it starts (but the two kept copies' labels); one that cannot be removed is logged and tried again before the next copy (with `ServeState=false`, every served copy and label at start). A restore's validation refuses a copy that is not what its name says | none | `A_replayed_copy_replaces_an_unusable_one_and_a_start_removes_unfinished_copies`, `With_serving_off_a_start_removes_the_served_copies_and_nothing_else`, `Checkpoint_copies_a_stop_left_beyond_the_two_kept_are_removed_before_the_next_copy`, `A_served_copy_a_stop_left_beyond_the_two_kept_is_removed_at_the_first_request`, `A_start_offers_the_served_copy_published_last_though_it_is_at_a_lower_block_and_charges_there`, `A_start_removes_no_served_copy_while_a_label_holds_no_publication_number`, `A_served_copy_a_start_cannot_remove_leaves_the_others_offered_and_goes_before_the_next_copy`, `A_stop_while_a_served_copy_is_labelled_again_leaves_the_old_label_and_order_or_the_new_ones`, `A_label_a_start_cannot_remove_goes_before_the_next_copy_and_keeps_no_copy_from_being_made_at_its_block` |
| Checkpoint swap (restore): the pending journal is written and WAL-synced before any rename; then live → `.restore-backup`, staging → live; then the managed head, entity history and published phase in one batch; then the backup removed and the journal cleared | pending journal: the old store, as live or as the backup. Published phase: the new store and its managed head. A swap that fails while the node runs is rolled back at once; if that rollback fails too, the store stays closed, and each later use of it (an import, a block build, a read, a served copy or an install) first tries the rollback again and, while it still fails, fails with an error that names it; a restart rolls back as after a stop | before the native store opens, the directories are checked against the journal: a pending journal rolls back (the candidate removed, the backup moved back to live, the journal cleared), and a staging directory without a journal is removed when the live store is there. With a published journal the live store is opened, its native head checked against the managed head, and then the backup removed and the journal cleared. A journal the directories do not fit (a published one without a live store or with a staging directory left, a pending one with neither the live store nor its backup, or with both a candidate and a staging directory) stops the start and leaves the directories as they are | if removing the backup fails, a Warn names its path, the restore stands and the journal is cleared, so no start retries the removal; that backup refuses every later restore and install before either changes anything, until the operator removes it. A start the journal stops needs the operator to choose the store to keep. The renames need a store directory that is neither a symbolic link nor a mount point: a start refuses either before anything is opened, and the operator points `Arkiv.StoreDirectory` at a plain directory (mount points are read from `/proc/self/mountinfo`, so on Linux) | `An_interrupted_checkpoint_restore_rolls_back_before_native_open` (both rename phases), `A_store_directory_that_is_a_symbolic_link_is_refused_before_anything_is_opened`, `A_store_directory_that_is_a_mount_point_is_refused_before_anything_is_opened`, `A_restore_whose_journal_write_fails_is_undone_by_its_journal_and_can_be_retried`, `A_rollback_that_fails_after_a_failed_swap_is_tried_again_at_the_next_import`, `A_published_restore_marker_finishes_backup_cleanup_after_restart`, `A_swap_whose_archive_scan_fails_writes_none_of_its_publication(restore)`, `A_backup_a_restore_cannot_remove_is_kept_and_refuses_the_next_swap_until_it_is_removed`, `A_leftover_restore_backup_refuses_a_restore_before_any_copy_is_staged` |
| Peer-install swap (state sync): the same journal, then the download moved to the staging name and the same renames; the install is checked once more as the publication's last step, under the execution lock, after the archive scan and just before the batch (state-sync mode, no recorded head on the followed chain past the copy's block, the recorded head still the one the copy was asked for at, and a replaced install that was the open store not followed again), and a refusal rolls the swap back; the publication batch also writes the local trie root, an install record and a record of the installed store | as for a restore; the install record from publication until the node finishes syncing from the store; the installed-store record until the next peer install | as for a restore, and the installed-store record is checked against the open store's head (the full-state finder reports its block only while they match); then, when state sync runs again (`Sync.FastSync` and `Arkiv.AllowUnverifiedStateSync` on), the state-sync runner first waits for the installed block's header, before it looks for synced state or waits for state-sync mode, and finishes the install (finalizes the sync at its block, drops the record) if that block is on the chain the node follows and the open store is that install's (its installed-store record, native head and recorded head name the block), without looking for the block's local trie; with another store open there, a copy of a followed block replaces it. An install whose block's mapping an import accepted after it wrote over with another root is no longer read as waiting, and is never finished. Otherwise the store stays and a copy of a followed block replaces it, fetched and installed only while the node is in state-sync mode (a transfer is abandoned when the node leaves it). A copy carries what it would replace, as the runner decided to fetch it: the recorded head, and the install with whether it was the open store. It is refused while the recorded head is on the followed chain past the copy's block, once the recorded head moves (the node processed a block), or, when that install was the open store, once its block is followed again: before the download, at each chunk, around the local trie or at its publication (then rolled back). The runner then decides again, as it does when an offered copy is behind such a head or the store moved while a manifest was awaited: it finishes an install followed again, or ends state sync if the node reports synced state. A download a stop left in `<store>.incoming`, before the swap moved it, is removed as the chain is composed at the next start, whatever the sync settings | as for a restore; the install is settled only while state sync stays configured | `A_peer_install_stopped_at_any_step_reopens_on_the_old_or_the_installed_store`, `A_swap_whose_archive_scan_fails_writes_none_of_its_publication(install)`, `An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download`, `An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished`, `A_download_a_stopped_node_left_is_removed_as_the_node_is_composed`, `A_replacement_is_rolled_back_when_its_publication_is_no_longer_wanted`, `A_change_during_a_replacement_s_archive_scan_is_seen_by_its_publication`, `A_start_on_another_store_than_the_installed_copy_does_not_report_its_block`, `A_copy_is_not_taken_once_the_store_it_would_replace_moved_on`, `Only_the_installed_store_is_finished_as_the_install`, `An_install_whose_sync_fails_after_its_batch_leaves_no_older_mapping_of_its_block_read`, `A_copy_below_a_store_followed_again_is_not_taken`, `A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported`, `The_finder_follows_an_acceptance_of_the_installed_block_after_the_install`, `An_acceptance_as_the_installed_store_is_checked_is_followed` |

## 4. Choices considered

| Option | Verdict |
| --- | --- |
| Reimplement GolemDB + executor in C# | Rejected: ~100k lines to keep byte-identical (Merkle encoding, metering, query engine) with every upstream release. |
| Run arkiv-reth as a side service and copy its results | Rejected: that is depending on another client's execution. |
| GolemDB as a separate local service | Unneeded: the store is a library with an in-process API; a process boundary adds failure modes (the Arkiv team notes the same for their A/B harness). |
| **Native FFI to Arkiv's own crates, pinned to the deployed tags** | **Chosen**: the state transition is the network's by construction; Nethermind executes every block itself. |
| Nethermind core changes | Kept small: most seams already exist as DI services, and Arkiv decorates the forkchoice-update handler, the Engine API capabilities, the witness methods, the SSZ-REST endpoints and the full-state finder from inside the plugin. Core validation gains an overridable per-transaction step, `BlockToProduce` two optional properties (`MandatoryPrefix`, `Settle`), and both Merge testing methods compare an explicit list transaction by transaction and report once to a producer that asks for it whether the block was kept, also when processing or the commit fails (after a commit that threw, as the chain has the block, or as kept when the chain cannot tell; see the [README](../README.md)). |
