# Compatibility with arkiv-reth

This page lists where a Nethermind node with the Arkiv plugin differs from arkiv-reth v1.0.0, the client Rabdi runs. What
it does not list is meant to be the same. The verdicts hold for that release only: later ones change which blocks are valid.

Both clients execute blocks with the same crates: Arkiv v1.0.0 and GolemDB v1.0.0. The differences come from what is around
them.

The column "Known by" says how the arkiv-reth side was established:

- **measured**: both clients were given the same blocks through `engine_newPayloadV4` on a private network;
- **source**: read in the source of arkiv-reth v1.0.0, or of the reth fork it is built on.

## Block validity

arkiv-reth accepts these blocks and Nethermind refuses them. No block was found that only Nethermind accepts.

| A block with | Nethermind | arkiv-reth | Known by | Why it stays |
| --- | --- | --- | --- | --- |
| a transaction signed for another chain | `INVALID` | `VALID` | measured | arkiv-reth refuses it from v1.0.1 on. |
| a type-4 transaction with more than 80,001 authorizations | `INVALID` | `VALID` | measured | It is a bound of Nethermind's decoder. Such a transaction is over 2 MB, more than either client's pool takes. |
| 7 to 9 blobs, on a genesis without `blobSchedule` | `INVALID` | `VALID` | measured | Nethermind then keeps Cancun's limit of six. Rabdi's genesis has the schedule. |

An unmodified arkiv-reth builds none of the first two: its pool checks the chain ID and the size of a transaction (source).

### Block admission

Here both clients agree, and the rule is not Ethereum's or is easy to get wrong. All verdicts are measured.
`ArkivHostTests` pins Nethermind's.

| Transaction or block | Both clients |
| --- | --- |
| Contract creation, any type | `INVALID` |
| Gas limit below the EIP-7623 calldata floor | `INVALID` |
| Gas limit at the floor, although an access list or authorizations would cost more on Ethereum | `VALID` |
| Gas limit above the EIP-7825 cap, which applies from Osaka | `VALID` |
| Gas limit of all the gas left in the block | `VALID` |
| Gas limit of one more than that | `INVALID` |
| Type 4 with an empty authorization list | `VALID` |
| Type 3 with an empty blob hash list, or with a blob hash of a version other than 1 | `VALID` |
| Type 3 with a blob fee cap below the blob base fee | `VALID` |
| More than nine blobs in a block, on Rabdi | `INVALID` |
| Type 0 without a chain ID | `VALID` |
| Fee cap below the base fee or the priority fee; wrong nonce; `s` above half the curve order | `INVALID` |
| A fee cap that does not fit in 128 bits | `INVALID` |
| The protocol purge with a calldata floor above its gas limit | `VALID`, with a failed receipt and no gas used |
| The purge call sent by a user | `INVALID` |
| A block without transactions, whatever state root its header has | `VALID` |

The transaction pool is stricter than block import: it keeps Nethermind's own rules, such as those for blobs and the gas an
access list costs on Ethereum.

## Engine API and block production

| What | Nethermind | arkiv-reth | Known by |
| --- | --- | --- | --- |
| Committing a block to the store | when a child is imported or the node builds on it (`Arkiv.HoldHeadBlock`) | when the block becomes canonical | source |
| A competing block at the height of the tip | followed directly while the tip is held; from a [checkpoint](../README.md#checkpoints) after a build committed it | the store cannot rewind once the tip is committed | source |
| A reorg below the committed head | followed from a checkpoint on the new branch; without one, the node has to sync again | refused: "the arkiv store cannot rewind" | source |
| `testing_buildBlockV1` with an explicit transaction list | `-32000`; `null` builds from the pool | not compared | |
| `testing_commitBlockV1` | `-32601` | not compared | |
| `engine_newPayloadWithWitnessV4` to `V6`, and the SSZ witness endpoints | refused and not advertised | not compared | |

Both clients start a block they build with the protocol's own transaction, so none has exactly a given list. A block's
state root is no trie's root, so no trie witness proves it.

## RPC

| Method | Nethermind | arkiv-reth | Known by |
| --- | --- | --- | --- |
| `eth_getBalance`, `eth_getTransactionCount` at a past block | answered from the local account trie, at all blocks with `rabdi_archive` | refused: "arkiv serves state at the chain head only" | source |
| `eth_getProof` | a proof in the local account trie, whose root is in no header | refused: it keeps no trie | source |
| `eth_getCode`, `eth_getStorageAt` for the system contracts | their code, and what the system calls stored | empty | source |
| `eth_getLogs` | answered | fails for a block with a matching log that is not in its cache: `segment_range_of` is not implemented | source |
| `eth_call`, `eth_estimateGas` at the tip | answered at once, from the state before the tip while it is held | waits until the tip is committed | source |
| … at the parent of a held tip | answered, from the parent's own state | refused, as at any other block | source |
| … at any other block | refused: "Arkiv serves state at the chain head only" | refused with a similar message | source |
| `eth_simulateV1` | `-32603` | answered | source |
| `debug_trace*`, `trace_*` | refused: "Arkiv transactions run no EVM and cannot be traced" | not compared | |
| `debug_executionWitness` | `-32601`, as `proof_call` in both clients | refused: it serves no witness | source |
| `arkiv_getEntity`, `arkiv_debugEntityExists` at a past block | answered with `Arkiv.EntityHistory` on since genesis, else `-32006` | `-32006` | source |
| `arkiv_query`, `arkiv_getEntityCount` at a past block | `-32006` | `-32006` | source |
| The block parameter of `arkiv_getEntity` and `arkiv_debugEntityExists` | a JSON number, a hex quantity or `latest` | a JSON number | source |
| `arkiv_query` with an empty query | `-32602` | `-32001` | source |

Apart from these rows, `arkiv_*` reads at the head run Arkiv's own code in both clients, with the same answers and error
codes.

### Reads at the head

arkiv-reth answers `arkiv_*` reads of state at its head. Nethermind answers them at the last block it committed:

| `Arkiv.HoldHeadBlock` | A read that names no block | A read that names the newest block's number |
| --- | --- | --- |
| `true`, the default | answers from the parent of the held block | `-32006` until that block is committed |
| `false` | answers from the newest block, or `-32006` between its import and the forkchoice update that makes it the head | the same |

Two methods differ: `arkiv_getBlockTiming` reads the newest block's header in both cases, and `eth_call` that names the
held block or its parent answers, from the parent's state.

## State sync

| What | Nethermind | arkiv-reth | Known by |
| --- | --- | --- | --- |
| Joining without executing every block | the state of a recent block from a peer over `arkiv/1`, checked against that block's state root | a published snapshot of its databases, restored by the network's `run-node.sh` | source |
| Serving state to peers | `Arkiv.ServeState`, off by default | does not speak `arkiv/1` | source |

A Nethermind node that joined this way has no entity history from before the block it joined at. What the system contracts
stored before that block is missing too, so `eth_getStorageAt` and `eth_getProof` differ there from a node that executed
every block. Consensus is not affected.

## Platforms

Neither client runs on Windows, because Arkiv's reth fork does not build there. The plugin's native library is available for
Linux and macOS ([README](../README.md#platforms)).
