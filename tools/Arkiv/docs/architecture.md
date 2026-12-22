# Architecture

## Rabdi

Rabdi is a post-merge Ethereum chain with two-second slots and the Prague rules from genesis. Its consensus client,
Lighthouse, drives the execution client over the Engine API. Execution differs from Ethereum's:

| | On an Arkiv chain |
| --- | --- |
| Transactions | A transfer, or a call to the entity engine at `0x4400000000000000000000000000000000000044`. No EVM runs for them, and contract creation is refused. System calls still run on the EVM. |
| State | Accounts, entities and their index are in GolemDB, a store of typed cells on MDBX. |
| State root | GolemDB's commitment to every cell, not the root of an account trie. |
| Protocol purge | A block producer puts first a transaction, signed with a published key, that deletes up to ten expired entities. It is no rule for imports: an empty block is valid. |
| Base fee | Never below the genesis base fee. |

## The native boundary

The state root and the gas depend on every detail of GolemDB and of Arkiv's executor. Instead of porting them, the plugin
calls the Rust crates arkiv-reth v1.0.0 is built from, through a C interface. The package `Nethermind.Arkiv.Bindings`
holds the library and its C# class, `ArkivNative`.

| The library | Nethermind |
| --- | --- |
| Executes a block's transactions and reports gas, status and logs | Validates headers, blocks and transactions; runs system calls |
| Computes the state root; holds or commits the block | Networking, sync, block tree, Engine API, transaction pool |
| Answers `arkiv_*` reads and `eth_call` at its head | The RPC server and the other `eth_*` methods |
| Exports and imports the state | Finds peers and transfers the file |

```
  consensus client              peers
         │ Engine API             │ eth, arkiv/1
┌────────▼────────────────────────▼────────┐
│ block tree, validation, pool, RPC        │
└────────┬─────────────────────────────────┘
┌────────▼────────────┐   ┌────────────┐   ┌────────────────┐
│ ArkivBlockProcessor ├──►│ ArkivChain ├──►│ GolemDB store  │
└────────┬────────────┘   └─────┬──────┘   └────────────────┘
┌────────▼────────────┐   ┌─────▼──────────┐
│ local account trie  │   │ arkiv database │
└─────────────────────┘   └────────────────┘
```

## What is stored where

| Store | Holds |
| --- | --- |
| GolemDB store | Arkiv's state at the last committed block, and nothing older |
| `arkiv` database (RocksDB) | The recorded head, each block's result and local trie root, entities after every block (`Arkiv.EntityHistory`), and what recovery needs |
| Nethermind's databases | Blocks, receipts, the transaction index, the local account trie |

**The local account trie.** Nethermind opens state by a trie root, and an Arkiv header has none. The plugin therefore
writes the accounts each block changed, and what the system calls write, into an ordinary account trie. Its root is in no
header; `ArkivWorldStateManager` and `ArkivStateHeaderProvider` find it by the block's hash. The trie answers
`eth_getBalance`, `eth_getTransactionCount` and `eth_getProof`, at past blocks as far back as pruning keeps them.

## Importing a block

GolemDB executes a block only over its head and cannot rewind. `ArkivChain` works with that in three steps:

1. **Hold.** The block is executed over its parent and stays in the native store's memory, uncommitted. A wrong state root
   or a refused transaction makes the block invalid.
2. **Accept.** The block has passed the rest of its import. With `Arkiv.HoldHeadBlock` it stays held; without, it is
   adopted now.
3. **Adopt.** When a child is imported or a block is built on it, the store commits it and the `arkiv` database records it.

Holding lets the node follow a competing block at the tip: both run over the same parent, and the one that gets a child is
committed. A build needs a committed parent, as the store builds only on its committed head. So it commits the held
block, and a competing block at that height then needs a checkpoint.

When the store is not at the block's parent:

| The parent is | The node |
| --- | --- |
| ahead of the store, on the same branch | executes the blocks in between from the block tree |
| on another branch | restores the newest usable checkpoint on that branch and executes the blocks after it |
| on another branch without a checkpoint | fails the import: it cannot follow that branch without a new sync |

## Keeping the store and the database in step

An adoption writes to two databases, and the process can stop between them. The order makes every state recoverable:

1. The block's result and a marker naming the block go to the `arkiv` database, whose write-ahead log is synced to disk.
2. The native store commits the block, tagged with its hash.
3. One batch records the new head and entities, and removes the marker.

Every start, import and build first looks for a marker. If the store's head is the marked block, step 3 is repeated.
Otherwise the store never took the block: the marker is removed, and the block can be executed again. While there is a
marker, `arkiv_*` state reads answer `-32006`.

The disk sync, one a block, stays because restoring a checkpoint relies on these records surviving a power loss.

## Checkpoints and restores

A checkpoint is a copy of the store, made in two passes. The first copies the files while blocks are imported. The second
holds the execution lock, reads the store again and rewrites the 64 KiB pieces that changed. The copy gets its name, the
block it holds, only when it is complete. Two are kept: the new one and the newest below it.

A restore copies a checkpoint next to the live store, checks its block and state root against the block tree, and swaps
the directories:

| Step | After a stop here, the next start |
| --- | --- |
| A journal is synced to disk; the live store becomes `store.restore-backup`, the copy becomes `store` | puts the old store back |
| One batch records the new head and marks the journal as published | keeps the new store |
| The backup is removed and the journal cleared | finishes that |

If a failed swap cannot be undone, the store stays closed. Every import and build tries again, reads at most every five
seconds.

## State sync

Snap sync downloads the trie a header's state root commits to, and Arkiv has none. `ArkivStateSyncRunner` replaces that
phase, over the capability `arkiv/1`; headers and later blocks come from Nethermind's usual sync. The state root commits
to every cell, and the index follows from the cells. So a state file holds only the cells, and the joining node:

1. asks its peers for the state of a block past the sync pivot, on the chain the consensus client follows, and at most
   4096 blocks behind it: Nethermind executes the blocks after it as one branch, and takes 8192 in one;
2. downloads the file and builds a store from it beside the live one, with GolemDB's own code;
3. compares the state root it computed with the header's, and does not ask a peer with a false file again for an hour;
4. builds the local account trie from the state's accounts;
5. swaps the store in as a restore does, and executes the blocks after it; a state more than 8000 blocks behind by then
   is dropped, and a later one asked for.

A node stopped before step 5 starts over from genesis. The file is the state at one block, so on such a node:

- there is no entity history from before that block;
- the local trie lacks what system contracts stored before that block. This changes `eth_getStorageAt` and `eth_getProof`,
  not consensus.

A serving node makes its file from a two-pass copy of the store.

## Reads

A read takes the execution lock only to be admitted, then runs beside block import at the commit it was admitted at. If the
store moves past that commit, the read is admitted again; the third try runs under the lock. Closing the store, for a
restore or a shutdown, waits for running reads.

An `eth_call` on the held block runs over its committed parent. A call at any block but the head is refused.

## Building a block

The protocol purge comes first. The pool's transactions follow, applied one by one in a native build session: Arkiv's
executor decides on nonce, balance and fees, and a transaction it refuses is skipped.

## What the plugin replaces

`ArkivModule` registers everything, only when the plugin is enabled.

| Service | Purpose |
| --- | --- |
| `IBlockProcessor`, `ITransactionProcessor` | Native execution |
| `IBlockValidator` | Arkiv's admission rules |
| `IGenesisBuilder` | Block 0 with GolemDB's state root |
| `IWorldStateManager`, `IStateHeaderProvider` | State opened by the local trie root |
| `IBlockProductionTransactionPicker` | Leaves nonce, balance and fees to the executor |
| `IStateSyncRunner`, `IFullStateFinder`, `IP2PCapabilityResolver` | State sync |
| `IForkchoiceUpdatedHandler`, `ITestingRpcModule` | Refuse withdrawals and explicit transaction lists |
| `IRpcCapabilitiesProvider`, `IJsonRpcServiceConfigurer`, the witness handlers | Refuse execution witnesses, and do not advertise them |
| The `BlockProcessor` of the tracing modules | Refuses traces |

The base-fee floor is Nethermind's `Eip1559BaseFeeMinValue`, set to the genesis base fee.
