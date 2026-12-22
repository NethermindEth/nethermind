# Compatibility with arkiv-reth (the Rabdi reference client)

Reference: `arkiv-reth` v1.0.0 as Rabdi deployed it when these checks ran (`ghcr.io/arkiv-network/arkiv-reth:v1.0.0`, the public RPC
`rpc.rabdi.db-chain.testnet.arkiv.network`, `web3_clientVersion` `reth/v2.7.0-a91d851`). The rows outside
[Block admission](#block-admission) were checked against that RPC or the reference binary built from the same tag,
except where a row says it was not compared, read from the source or not established. The verdicts in that section were
measured on the reference's release image. The checks are in `tools/differential.py`, the
[sync report](sync-report.md) (26 924 comparisons, 0 mismatches) and the tests named in [Block admission](#block-admission).

**Pinned stack.** The native shim builds against the crates of that release: Arkiv `v1.0.0` (`827a83b`), GolemDB
`v1.0.0` (`aa20dbe`) and Arkiv's reth fork `custom-golemdb-v2.7.0-v1.0.0` (`a91d851`), pinned by tag in
`src/native/arkiv-ffi/Cargo.toml` and by commit in its `Cargo.lock`. The arkiv-reth verdicts the tests pin are
v1.0.0's, and they cover admission fixture by fixture, not as a whole: they hold for that release only.

## Consensus: Arkiv's executor and store, checked against every header of the chain

The state transition is Arkiv's pinned executor and GolemDB; Nethermind supplies transaction admission, the base-fee
floor, block assembly and the header checks (below). The archive sync of the [sync report](sync-report.md) executed
every block of the chain and agreed with every header, and arkiv-reth accepted the 20 blocks Nethermind built on the
devnets of [Block production](#block-production).

| | |
| --- | --- |
| Genesis | block 0 `0xa65a2b9e…cbce`, `stateRoot` `0x18f6f205…a9ec` — reproduced from the published genesis file |
| State transition | Arkiv's own executor and GolemDB, the crates of arkiv-reth v1.0.0 at the same commits |
| State root, receipts root, gas used, logs bloom, requests hash | checked by Nethermind against every header of the chain |
| Base fee | Arkiv's floor (`max(eip1559, genesis base fee)`) through Nethermind's `Eip1559BaseFeeMinValue` |
| Header validation, Engine API (V4 payloads, Prague), devp2p | Nethermind's; peers with the watchers over `eth/71`. Block validation gains an overridable per-transaction step, unchanged for other chains, which Arkiv uses for its own transaction rules, and Arkiv decorates forkchoice updates: the forkchoice state is applied as usual, and payload attributes that carry withdrawals are then refused, as arkiv-reth refuses a block with withdrawals |

## RPC

| Method | arkiv-reth | Nethermind + plugin |
| --- | --- | --- |
| `eth_getBlockBy*`, `eth_getTransaction*`, `eth_getTransactionReceipt` | ✓ | identical (consensus fields; see presentation fields below) |
| `eth_getLogs` | **fails**: `-32603 golemdb segment_range_of(transactions): NotImplemented` | works; checked against the logs in the reference's receipts |
| `eth_getBalance`, `eth_getTransactionCount` at the head | ✓ | identical |
| … at a past block | refused: "arkiv serves state at the chain head only" | answered (archive account trie), checked against values the reference reported when that block was its head |
| `eth_getProof` | method not available | answered, against the **local account trie** (its root is not in the header; GolemDB proofs have no RPC yet in either client). On a node that joined by state sync that trie, and so its root, differs from a node that executed every block: see `eth_getStorageAt` below |
| `eth_call`, `eth_estimateGas` | Arkiv executor at the head. A past block is refused: "arkiv serves state at the chain head only", as `-32603`. A known block of another hash at the head's height is not established: read from the v1.0.0 source, not measured, its state provider can resolve such a block to the head's state instead of refusing it | The same executor runs at the committed head. With `HoldHeadBlock=true`, the exact canonical child that is still held is also accepted and runs over its committed parent state at once, where the reference waits for that block's commit (after the store was opened again, the first such call executes the child once more and holds it, still uncommitted); past, same-height sibling (`ArkivTransactionProcessorTests.A_call_at_a_different_hash_at_the_head_height_is_refused`) and unsupported descendant requests are refused with "Arkiv serves state at the chain head only", as `-32000`. The block is identified by its hash: a block override (number, timestamp, …) changes the block fields the call runs under, never its state. "No state available" can occur first when local trie state is absent. |
| `eth_simulateV1` | not compared | unsupported: answers `-32603` (internal error). The simulation setup needs a transaction processor that can skip sender checks, refuses the plugin's, and stops before any block is simulated |
| `eth_getCode`, `eth_getStorageAt` | `0x` / zero for every address (the reference's state provider holds no code or storage) | user accounts: identical. The six genesis predeploys (deposit contract, EIP-4788/2935/7002/7251 contracts, CREATE2 factory) return their genesis code, and EIP-4788/2935 storage carries the system calls' writes: Nethermind keeps the state system calls run on, reth discards it. Not consensus on Arkiv. On a node that joined by state sync, the slots those calls wrote before its install block still hold their genesis value, 0 (the copy carries balances and nonces, not that storage), so they differ from a node that executed every block, and so does the local account-trie root under the same block hash. A test pins this at one install height (`ArkivPeerInstallTests.An_installed_node_has_the_replayed_accounts_and_genesis_code_but_not_the_system_storage_written_before_it`): there the two system slots written before the install were 0 on the joining node and its local root differed, while the balances and nonces of the funded and touched accounts and the code hashes of the four predeploys checked agreed; the next block imported with matching requests and wrote its own block-history slot, and the older slot still differed. A slot written before the install differs until a later block overwrites it. The test reads no proof over RPC and imports one block past the install. |
| `eth_sendRawTransaction` | ✓ | a replayed user transaction is refused (`already known`; the reference says `nonce too low`), the protocol purge too (zero balance; the reference: fee cap). New transactions (entity creates, transfers, a contract creation) accepted into the pool on the devnet below |
| `debug_trace*`, `trace_*` | `debug_trace*`: method not available; `trace_*`: not compared | a replay of a block or of a transaction in it (`debug_traceTransaction`, `debug_traceBlock`, `debug_traceBlockByNumber`, `debug_traceBlockByHash`, `debug_traceBadBlock`, `debug_standardTraceBlockToFile`, `debug_standardTraceBadBlockToFile`, `trace_block`, `trace_transaction`, `trace_replayBlockTransactions`, `trace_replayTransaction`) and a traced call (`debug_traceCall`, `trace_call`) are refused before any of the block runs, at the head or below it, whatever body `debug_traceBlock` carries, an empty one included: no system call, transaction, withdrawal or request is executed. The trace modules replay on the block processor a chain registers for them, and Arkiv's refuses each replay, since an Arkiv transaction is no EVM execution to replay. The refusal is `-32000` with "Arkiv transactions run no EVM and cannot be traced", in one of three shapes: where the answer is not streamed, a JSON-RPC error, its message "tracing failed: …" from the `debug_*` methods other than the file methods, and the bare message from the `trace_*` methods and from `debug_standardTraceBlockToFile` and `debug_standardTraceBadBlockToFile`; a streamed block trace (`debug_traceBlock*` and `debug_traceBadBlock` with struct logs or a native tracer, streaming being `JsonRpc.EnableTracingStreamMode`, on by default, or the request's `streamMode`) is an array whose only entry holds that error and its code; a streamed single trace (`debug_traceTransaction` or `debug_traceCall` with struct logs) has already begun its result object, which then reads `failed: true`, `gas` 0, no steps and that error and code, not a JSON-RPC error. How `debug_traceCallMany` is refused depends on the request: without per-bundle overrides the refusal is per call, while a per-bundle block or state override sends all bundles through one simulation and returns a top-level error. Without `blockOverride` or `stateOverrides` in any bundle, each call comes back inside the result as a failed trace with the call's gas limit and no steps; streamed (struct logs, with `streamMode` on, or left out while `JsonRpc.EnableTracingStreamMode` is set), that trace also carries `"tracing failed: Arkiv transactions run no EVM and cannot be traced"` with `errorCode` `-32000`, while the buffered answer (`streamMode` off, or any named tracer) carries no error at all. With `blockOverride` or `stateOverrides` in any bundle, even an empty one, the bundles run as one simulation, as `eth_simulateV1` does, and the request fails with the top-level error `-32603` "Internal error", streamed or not. No answer carries a transaction's trace. Checked on the composed node through its JSON-RPC service, each response written out whole as the server writes it, not over HTTP. `eth_call`, `eth_estimateGas` and `eth_createAccessList` are not affected (`ArkivTracingTests`) |
| Execution witnesses (`engine_newPayloadWithWitnessV4`–`V6`, `debug_executionWitness`, `proof_call`, the SSZ witness endpoints) | not compared | refused with `-32601` and a message that says witnesses are not supported for Arkiv blocks (the engine methods before they touch the payload, so they import nothing); the engine methods and the SSZ endpoints are not advertised in `engine_exchangeCapabilities`, nor the SSZ witness resources (`payloads/witness`, `payloads/{payloadId}/witness`) in the SSZ-REST `GET /engine/v1/capabilities`; over SSZ-REST an authenticated request to either witness endpoint, at a fork the endpoint serves, answers HTTP 404 with the method-not-found problem and that message, the payload witness `GET` before it looks the payload up (a fork header naming a fork the endpoint does not serve gets the middleware's HTTP 400 unsupported-fork answer first, as on any node). No witness is captured as blocks are processed: a witness proves state against the header's state root, which is GolemDB's commitment, not a trie the node keeps |
| `arkiv_getEntity` at the head | ✓ | identical (Arkiv's own read code), at the head the node has committed, which can trail the canonical head: see [Reads at the head](#reads-at-the-head) |
| `arkiv_getEntity` at a past block | `-32006 state for this block is not retained` | answered from the node's entity archive (`Arkiv.EntityHistory`) where it is complete from genesis up to that block (`rabdi_archive` run from genesis); `-32006` elsewhere ([README](../README.md#prototype-limits)). The canonical-head check and the archive lookup run under the execution lock, so the read waits for a block import, store copy or restore in progress |
| `arkiv_query`, `arkiv_getEntityCount`, `arkiv_debugEntityExists` at the head | ✓ | identical (Arkiv's own query engine, cursors and error codes), at the committed head as `arkiv_getEntity` is. Two error differences: an empty query, `arkiv_query("")`, answers `-32602` (the RPC layer takes an empty required string as missing) where the reference answers `-32001`; and the cursor error, `-32005` in both, comes with HTTP status 503 for a single call over HTTP (200 inside a batch), where the reference sends 200 |
| … at a past block | `-32006` | `-32006` (same) — except `arkiv_debugEntityExists`, which answers from the archive as `arkiv_getEntity` does |
| `arkiv_getBlockTiming` | ✓ | identical (checked at block 771 922) |
| `eth_getBlockByNumber("safe" / "finalized")` | ✓ | identical number and hash (checked at 0xbc72e / 0xbc70e) |
| revert messages (`eth_call`) | `execution reverted: <reason>` + `Error(string)` data | identical message and data |

### Reads at the head

arkiv-reth answers the `arkiv_*` state reads at its head. Nethermind answers them at the head the plugin has committed
to the store, and only while that is the canonical head or, with `HoldHeadBlock`, the canonical head's parent
([README](../README.md#configuration-arkiv)); `arkiv_getBlockTiming` reads the canonical head's header in every case.

- With `HoldHeadBlock=true` (the default) the newest block is held, executed but not committed, until a block builds on
  it or this node builds a payload on it. While it is held, a read that names no block (or `latest`) answers at the
  committed parent. A read that names the held block's own number N, the number `eth_blockNumber` returns, such as
  `arkiv_getEntity(key, N)`, `arkiv_query` with `atBlock` N or `arkiv_getEntityCount` with `block` N, answers `-32006`
  ("ahead of the chain tip") until that block is committed. arkiv-reth answers both at its head N.
- With `HoldHeadBlock=false` each block is committed while it is imported, before forkchoice makes it the canonical
  head. In between, every `arkiv_*` state read answers `-32006`, and `eth_call` and `eth_estimateGas` at the canonical
  head are refused; once the canonical head reaches the block, both are answered at it. A client that reads as soon as
  a new payload arrives can see this.

## Block production

Nethermind builds Arkiv blocks as `arkiv-reth`'s payload builder does. First comes the protocol purge: the published key
signs it, `nonce` is the block number, and it names the entities expired by the block (oldest expiry first, then by
key), at most `MAX_PURGE_KEYS` within `PURGE_GAS_LIMIT`. Then the pool's transactions follow, each taken or refused by
Arkiv's executor (a refused one, e.g. a contract creation or one over the block's remaining gas, is skipped; any other
failure ends the build). The root is that of the sealed but uncommitted GolemDB branch. Checked three ways:

| Check | Result |
| --- | --- |
| Purge contents on Rabdi blocks 1–700 (native test) | at each block whose real purge named keys, the keys chosen equal those keys; the blocks whose purge named none are not compared |
| Purge transaction (C# test) | all 700 purge transactions rebuilt byte for byte: same hash |
| Rebuilding Rabdi blocks with a non-empty purge (native test) | same state root and gas used as the header |
| Devnet (`scripts/run-devnet.sh`, `tools/devnet_build.py`): Nethermind builds from its pool through `testing_buildBlockV1` and through `engine_forkchoiceUpdatedV3` + `engine_getPayloadV4`; each block goes to the official `arkiv-reth` v1.0.0 by `engine_newPayloadV4` | 20 blocks over two devnets, every one `VALID` on `arkiv-reth`: entity creates purged on expiry (blocks 4 and 7 for lifetimes 3 and 5), transfers, a refused contract creation skipped while the rest of the pool went in; entity count and balances equal on both nodes |

The devnet is Arkiv's `genesis/dev.json` plus Rabdi's genesis predeploys and without Osaka. As given, `dev.json` has no
EIP-4788/2935/7002/7251 contracts, so Nethermind refuses its blocks ("Contract is not deployed", as EIP-7002 requires
for a Prague block). Rabdi has them. A transaction Arkiv refuses stays in Nethermind's pool and is tried again at
each build. reth's pool validation would keep a contract creation out of the block too.

### Block admission

Which blocks a node accepts has to match arkiv-reth as well as how it executes them. For each verdict below, a block
carrying a transaction of that shape after the protocol purge (the 800-key case is a purge in its place) was sent with
`engine_newPayloadV4` to both clients on a devnet of Arkiv's dev genesis (chain 1337) with Rabdi's blob schedule. The
tests recreate the shapes in block 1 of a test node built from the plugin's production validator, processor and producer
and the Merge plugin's Engine API module, on the dev genesis. An accepted block must import with a successful receipt
(unless shown otherwise) and the state root of Arkiv's executor (the library arkiv-reth runs); a refused one must be
`INVALID` with Nethermind's reason. The clients word their reasons differently, so the verdict, not the text, is
compared. The tests are in `src/Nethermind/Nethermind.Arkiv.Test/ArkivHostTests.cs` unless named otherwise.

| Transaction | Nethermind | arkiv-reth v1.0.0 | Test |
| --- | --- | --- | --- |
| Type-1 or type-2 transfer with an access list of 1 address and 1 key at 21 000 gas; type 2 with that list at the stock price, 25 300 | `VALID` | `VALID` | `Imports_what_arkiv_reth_accepts` |
| Type-2 transfer with 80 002 storage keys in its access list | `VALID` | `VALID` | `Decodes_a_long_list_up_to_its_bound` |
| Type-4 transfer at 21 000 gas with one authorization or an empty list; with an empty list at 100 000 | `VALID` | `VALID` | `Imports_what_arkiv_reth_accepts` |
| Type-4 transfer with 80 001 authorizations | `VALID` | `VALID` | `Decodes_a_long_list_up_to_its_bound` |
| Type-4 transfer with 80 002 authorizations | `INVALID`, above the decoder's bound: one for each 12 500 gas of `Blocks.MaxGasLimit` (1 000 000 000), and one more | `VALID` | `Decodes_a_long_list_up_to_its_bound` |
| Type-0, 2 and 4 transfers at the EIP-7623 calldata floor and one gas above it: no calldata (21 000), 100 non-zero bytes (25 000), 40 non-zero then 60 zero bytes (23 200) | `VALID` | `VALID` | `Imports_what_arkiv_reth_accepts` |
| The same transfers one gas below the floor, and with calldata priced as before EIP-7623 (22 600, 21 880) | `INVALID`, intrinsic gas too low | `INVALID` | `Refuses_what_arkiv_reth_refuses` |
| Type-2 transfer with a gas limit of 16 777 217, above the EIP-7825 cap, which applies from Osaka | `VALID` | `VALID` | `Imports_what_arkiv_reth_accepts` |
| Type-2 transfer with a gas limit of all the gas left in the block | `VALID` | `VALID` | `A_gas_limit_is_bounded_by_the_gas_left_in_the_block` |
| The same with one gas more | `INVALID`, more than the gas available | `INVALID` | `A_gas_limit_is_bounded_by_the_gas_left_in_the_block` |
| Contract creation, types 0, 1 and 2; type 2 with 64 bytes of init code at the calldata floor and at the floor plus 32 004 | `INVALID`, creation refused | `INVALID` | `Refuses_what_arkiv_reth_refuses` |
| The protocol purge naming 800 keys, whose calldata floor is above its 1 000 000 gas limit | `VALID`, the purge's receipt failed with no gas used | `VALID`, the same receipt | `Imports_the_protocol_purge_naming_800_keys_with_its_failed_receipt` |
| The same purge call sent by a user | `INVALID`, intrinsic gas too low: it is not the protocol purge, so its calldata floor applies | `INVALID`, purgeExpired is protocol-only | `Refuses_an_impostor_purge_and_an_ordinary_call_below_its_floor` |
| Another call to the Arkiv address below its calldata floor | `INVALID`, intrinsic gas too low | `INVALID` | `Refuses_an_impostor_purge_and_an_ordinary_call_below_its_floor` |
| Type-3 transfer with an empty blob hash list | `VALID`, no blob gas used; the pool still refuses it | `VALID` | `Imports_a_blob_transaction_without_blobs` |
| Type-3 transfer with one blob hash of version 1, 2 or 0 | `VALID`; the pool takes version 1 only | `VALID` | `Imports_what_arkiv_reth_accepts`; `ArkivBlockValidatorTests.Accepts_blob_hash_lists_the_stock_rule_refuses` |
| Type-3 transfer with ten blob hashes, above Rabdi's nine a block | `INVALID`, too much blob gas | `INVALID` | `Refuses_what_arkiv_reth_refuses`; `ArkivBlockValidatorTests.Rabdi_blocks_carry_up_to_nine_blobs` |
| Type-3 transfer with one blob hash whose blob fee cap is below the blob base fee | `INVALID`, the blob fee cap | `VALID` | `Refuses_what_arkiv_reth_accepts` |
| Type-3 transfer whose blob fee cap is 2^128, which does not decode | `INVALID`, the block does not decode | `INVALID` | `Refuses_what_arkiv_reth_refuses` |
| Type-2 transfer whose fee cap is 2^128, which does not decode | `INVALID`, the block does not decode | `INVALID` | `A_fee_cap_wider_than_128_bits_is_an_invalid_block`; `ArkivChainExecuteStatusTests.A_block_Arkiv_cannot_decode_is_an_invalid_block_and_the_parent_stays_usable` |
| The same with a fee cap of 2^128 − 1, which decodes | `INVALID`, the sender cannot pay | `INVALID` | `A_fee_cap_wider_than_128_bits_is_an_invalid_block` |
| Type-2 transfer whose fee cap is below the base fee, or below its priority fee | `INVALID` | `INVALID` | `Refuses_what_arkiv_reth_refuses` |
| Type-2 transfer whose nonce is one too high, or 2^64 − 1 | `INVALID` | `INVALID` | `Refuses_what_arkiv_reth_refuses` |
| Type-2 transfer whose signature's `s` is above half the curve order | `INVALID`, the signature | `INVALID` | `Refuses_what_arkiv_reth_refuses` |
| Type-0 transfer signed without a chain ID | `VALID` | `VALID` | `Imports_what_arkiv_reth_accepts` |
| Type-0 or type-2 transfer signed for another chain ID | `INVALID` | `VALID`; arkiv-reth checks the chain ID at import from v1.0.1 | `Refuses_what_arkiv_reth_accepts` |

The accepted blocks are not blocks arkiv-reth built, so their roots are compared with Arkiv's executor; on the devnet
both clients reached the same head after these transactions. Type-3 and type-4 transactions without a destination are
not replayed: both clients refused them on the devnet, and Nethermind's encoder cannot produce them.

## State sync (`arkiv/1`)

Snap carries the account trie, which on Arkiv is neither the header's state root nor the state, so snap cannot sync an
Arkiv node, from Nethermind or from arkiv-reth. The plugin replaces the state phase of Nethermind's snap/fast sync:
- A new node fetches the GolemDB store copy a peer serves over the `arkiv/1` capability, at a block past its sync pivot.
- It installs the copy only if the copy's head commit is that block: tagged with its hash, with the root its header carries.
- It builds its local account trie from the store's accounts, taken from GolemDB's `#recordKeys` binding record, so
  every account is listed.
- It then executes the blocks from the next one on.
- Only that head commit (and the genesis and record lengths) is checked, after native code has opened the files; the
  records themselves are not. The peer is therefore trusted with the node's state, and the copy is taken only from
  peers whose authenticated keys the operator lists ([Joining by state sync](../README.md#joining-by-state-sync)).

arkiv-reth has no equivalent: its nodes restore a published snapshot over HTTPS, unchecked.

| Run | Result |
| --- | --- |
| Devnet: node B joins from an archive node A with snap sync on; arkiv-reth validates every block | B installed A's store at block 146 (16 MiB), executed 147–179 and answered `VALID` from then on; node C then synced from B (a state-synced node serves too). At block 184, arkiv-reth, A and B agreed on 67 checks: block hash, balances and nonces of 28 accounts, entity count, a query page, 8 entities. B, which had finished syncing from the store, restarted cleanly ("state sync unnecessary") |
| Rabdi, a fresh node joining from the archive node of the sync report (block 780 017) | 4 215 MiB fetched in 18.2 s over loopback, the GolemDB root verified against block 780 017's header, 1 846 accounts in the local trie. Against the archive node at that block: 168 checks (balances and nonces of the 33 sampled addresses, entity count, a query page, 100 entities by key), 0 mismatches |
| Installing a real 4.1 GB Rabdi store (block 750 000) natively | accounts listed in 60 ms, store opened in 61 ms, 1 845 accounts read in 14 ms |

Notes:
- A node stopped after its install was published but before it finished syncing from it no longer downloads the store
  again, unlike the build these runs used. When its state sync runs again (`Sync.FastSync` and
  `Arkiv.AllowUnverifiedStateSync` still on), before it looks for synced state or waits for state-sync mode, it waits
  for the block's header, finishes that install once the header is known, if the open store is that install's (the
  installed-store record, the store's head and the recorded head name the block). Each decision on a published
  install checks the open store first and reads the install's record again after that check; a store closed after a
  failed swap is reopened by that check, which can rewind it to a genesis store or let an import's acceptance hide the
  install. A reopen that succeeds in that decision gives the same result whichever use of the store reopened it. A
  failed reopen leaves the store's identity unknown: the install waits if its header is missing or at another height,
  and is otherwise to be replaced. The runner keeps the install record and the store's identity its decision was taken
  on, and checks both again (which can reopen the store) before it asks each peer for a manifest: an install that no
  longer reads as decided (rewound, or hidden by an import's root accepted for its block), or a store now known to be
  the install's, is decided again, and with no install left the runner looks for the node's own state. A reopen by
  another use of the store after that check can still let one manifest be asked. For a store the runner could not
  tell, the copy is then refused before the download, as each chunk arrives and before publication, if the store is
  now identified as the install's or the install's record changed; a reopen that leaves the store unidentified and the
  record unchanged can still lead to installation. When the decision found no install, the copy is refused at the same
  points once a published install reads again (one hidden by an import's root reads again once its block is accepted
  with the install's own root). Either way the install is then decided again. Tested with one and two failing reopens
  in both caller orders, with and without an offer; with three, a fetched copy refused as the store reopens, and a
  registered read while the first of two peers is asked, that peer offering nothing or a copy (the second, which has
  one, is never asked); with two, a registered read during the decision's header lookup, with and without an offer;
  and an install hidden at the decision that reads again as the runner lists its peers (no manifest is asked for) or
  as a manifest is asked for, installed from a copy or with a trie of its own. After identification as the
  installed store, its record, its header at the recorded height and its followed block are checked before it is
  finished. It logs
  `Arkiv state sync finished at block <n>, whose store was installed before the node stopped`. If the block is no
  longer on the chain it follows, or the open store is another store or cannot be told to be the install's, the store
  stays until a copy of a block on that chain replaces it (one below the installed block, while that block is
  followed, only when another store is open), fetched and installed only while the node is in state-sync mode; if the block returns to
  that chain first, while the node waits for that mode, during a transfer or as the replacement publishes (its swap is
  then rolled back), and the install's store is the open one, the install is decided again, and finished if it still
  reads as it did. An acceptance of the install's block with another root before the record is dropped hides and keeps
  it; one with the install's own root leaves it to be dropped. Finishing does not
  look for the block's local account trie. At a start the install is taken as waiting only while the root written for
  its block equals the install's: an import of that block accepted after the install with another root hides the
  record. The install is then not finished; when Nethermind's search for synced state finds the block, the node ends
  state sync as with any state of its own (near the head that search can read a root only staged for the block). It
  records the block as the oldest with state, so `eth_capabilities` reports state available, only when no oldest block
  is on record yet, the trie of the root written for the block last is served by the node (looked up by that root
  through the node's state reader, so the trie store's cache counts) and is in the node's database, and the installed
  store is still the open one at that block on the followed chain. The node persists the trie store's cache for a
  served root missing from its database, and records the block only after confirming the root there and rechecking the
  installed store, the followed block and the empty floor. The flush holds the pruning lock. A new processing scope
  can use an active commit buffer; with no available buffer it can wait for persistence. A trie in an active commit
  buffer (during memory pruning) reaches the cache as a scope ends, as memory pruning finishes or as a later scope
  starts. The runner then looks again, after state sync has ended, up to six times, after 2, 4, 8, 16, 30 and 30
  seconds. Each attempt checks the followed block before the trie lookup, again just before persisting the cache, and
  with the store and the oldest block after it, and stops at the first check that fails; if the check after the flush
  sees the block off the chain, the sync store is not finalized. A fork after that check can still race the
  finalization's own storage flush and its write of the oldest block with state. If the root remains outside storage
  through all six, the runner stops looking; a later eligible start can try again. Cancellation stops the pauses and is
  checked before the cache flush and before the sync store is finalized. A flush already entered may wait for the
  pruning lock and persist queued sealed commit sets before the trie store sees the cancellation. An oldest block
  already on record is kept (it is read before the trie and identity
  checks and again just before the block is recorded; a writer that records a lower oldest block after that second
  read is overwritten, as an oldest block is only ever refused a move back; full pruning, the other writer, is refused
  on an Arkiv node), and a later start records nothing again. Writing the install's root for the block again can make the record read again. The settlement right after an
  install publishes checks only that its block is on the chain the node follows. A store an earlier
  version installed has no install record, so its node starts as any other: it downloads again unless Nethermind's own
  search for synced state finds the store's block. If an earlier build left an install waiting to be finished but no
  record of the installed store, the node does not take that store as the install: in state-sync mode a copy replaces
  it, but while the installed block is on the chain the node follows and the store's own head is of that block, only a
  copy of that block or a later one, even when Nethermind's own search finds the store's block (a store whose own head
  is of another block is another store, which a copy of any followed block replaces, with or without that record); the
  node stays in state sync until such a copy is offered or
  the block leaves that chain. Shown by tests
  (`ArkivStateSyncTests.An_install_published_before_a_stop_is_finished_at_the_next_start_without_a_download`,
  `An_install_published_before_a_stop_of_a_block_the_node_no_longer_follows_is_not_finished`,
  `An_install_whose_block_returns_while_the_node_waits_for_state_sync_mode_is_finished`,
  `A_replacement_is_abandoned_and_the_install_finished_when_its_block_is_followed_again`,
  `A_replacement_is_rolled_back_when_its_publication_is_no_longer_wanted`,
  `Only_the_installed_store_is_finished_as_the_install`,
  `State_found_at_an_install_hidden_by_a_later_acceptance_is_reported_available`,
  `State_found_elsewhere_is_not_recorded_for_an_install_hidden_by_a_later_acceptance`,
  `State_at_a_hidden_install_is_recorded_once_for_its_written_trie`,
  `State_at_a_hidden_install_is_not_recorded_once_another_root_is_written_for_its_block_during_the_lookup`,
  `A_published_install_is_finished_only_as_it_reads_once_its_store_is_reopened`,
  `A_published_install_is_settled_alike_whichever_use_reopens_its_store`,
  `A_published_install_is_settled_alike_after_reopens_that_fail`,
  `A_copy_is_not_installed_once_the_install_it_replaces_no_longer_reads_as_its_store_reopens`,
  `A_published_install_hidden_as_its_header_is_looked_up_is_not_replaced`,
  `A_peer_is_not_asked_for_a_copy_once_the_install_no_longer_reads_as_the_round_decided`,
  `A_peer_is_not_asked_for_a_copy_once_the_store_is_told_to_be_the_install`,
  `An_install_that_reads_again_as_a_manifest_is_asked_for_is_not_replaced`,
  `An_install_that_reads_again_as_peers_are_listed_prevents_the_manifest_request`,
  `State_served_from_the_trie_cache_at_a_hidden_install_is_persisted_and_recorded`,
  `State_served_from_the_trie_stores_commit_buffer_at_a_hidden_install_is_recorded_once_persisted`,
  `State_at_a_hidden_install_is_recorded_only_once_its_trie_is_in_the_node_storage`,
  `State_at_a_hidden_install_is_not_recorded_over_an_oldest_block_recorded_during_the_lookup`), not by a devnet run.
- A copy is checked against the chain the node follows before its download, as its install starts, just before the
  install publishes its writes, and before the node finishes syncing from it; the chain can move in between. A copy
  carries what it would replace, as the node decided to fetch it. It is refused while the recorded head is on the
  followed chain past the copy's block, unless that head is the block of a published install and the open store is
  another store, its own head of another block (the recorded head then names that install, not the store open there,
  and a copy of any followed block replaces that store, even one below its own head); a store that cannot be told
  from the install's own (closed after a failed swap, or at the install's block with no record of being the installed
  store, as an earlier build leaves it) keeps the protection of the install's block while that block is followed (once
  it leaves the followed chain, a copy of any followed block replaces the store), and when state sync
  checks the identity of a store that a failed swap left closed, it first tries to reopen it, and so
  to check it, each time, without the 5 s pause that holds back reads for requests and copies made in
  the background for a peer. It is also refused once the recorded head moves (the node processed a
  block), when that install was the open store, once its block is followed again,
  and, when it was asked for while the store could not be told, once the store is checked to be the install's (the
  install reopens it before the swap; that install is then decided again, and finished if it still reads as it did and
  its block is followed): before the
  download, at each chunk, around the local trie or at its publication (then rolled back). The runner then decides
  again, as it does when an offered copy is behind such a head or the recorded head moved while a peer was asked for a
  manifest, checked however the request ended, short of a shutdown (answered, canceled or failed): it finishes an install followed again, or, when no install still waits or
  needs replacing, ends state sync if the node reports synced state
  (`A_copy_is_not_taken_once_the_store_it_would_replace_moved_on`, `A_copy_below_a_store_followed_again_is_not_taken`,
  `A_copy_below_an_install_that_is_not_the_open_store_replaces_that_store`,
  `A_copy_below_an_install_replaces_only_a_store_known_to_be_another`,
  `A_copy_asked_for_while_the_store_is_closed_is_not_installed_once_the_store_is_checked_to_be_the_install`,
  `A_store_moved_while_the_manifest_was_awaited_ends_state_sync_with_state_reported`). As the last step of the
  publication, after the stores were swapped and the archive scanned, just before the batch and under the execution
  lock, the install is checked once more (state-sync mode, no recorded head on the followed chain past the copy's
  block other than the block of a published install whose open store was found to be another store, the recorded head
  still the one the copy was asked for at, a replaced install that was the open store not followed again, and a store
  the copy was asked for without telling not checked since to be the install's): a refusal there rolls
  the swap back and keeps the old store. A copy that failed, or that its peer stopped serving part-way (an empty
  chunk, three times, as when the peer replaced its copy or cannot read the file), is not fetched from that peer again
  for up to 5 minutes unless the peer names another copy, while the node tries its other trusted peers; it remembers
  the last 64 such failures, so many others can end that wait early. However a
  file's transfer ends, its outstanding requests are cancelled and awaited before the node moves on
  (`ArkivStateSyncTests.A_transfer_given_up_asks_its_peer_for_nothing_more`).
- In these runs, made with an earlier build, Nethermind's sync took about a minute after the install to start executing
  blocks: a cold search for synced state checks 128 candidate headers down from each of its head and its best header,
  which reached the synced block only after its forward header sync had run. The plugin now reports the installed
  block as synced state itself, however far the headers moved on during the download, while that store is the open one
  at that block (no block adopted on it since; one executed and held is not adopted yet) and the local account trie
  whose root was written for that block last (the install's, or that of an import of the same block accepted after it)
  is held; a trie staged for the block meanwhile does not take that answer away, and a staged root cannot give it.
  Nethermind's own search, whose answer stands when it reaches the block, can count a staged trie near the head. The
  chain sets the installed block's identity under its staging lock; the finder reads it without that lock, so its
  answer follows the writes completed before it, and a lookup that overlaps a write can be answered as of before it.
  So the node leaves
  state sync once the store is installed. At a restart on that store, an install still waiting to be finished whose
  record still reads is finished without a download and without looking its trie up while its block stays on the
  followed chain and all of that still reads so once the open store has been checked; otherwise the restart fetches nothing only if it finds synced state as described here, and fetches
  a copy if it does not (`ArkivStateSyncTests.An_installed_store_is_full_state_however_far_past_it_the_headers_are`,
  `A_start_far_past_an_installed_store_fetches_no_copy_again`,
  `An_installed_store_is_not_reported_once_a_block_is_adopted_on_it`,
  `The_installed_trie_is_looked_up_by_the_root_written_for_the_install`,
  `The_finder_follows_an_acceptance_of_the_installed_block_after_the_install`,
  `An_acceptance_as_the_installed_store_is_checked_is_followed`); another store at that location is left to
  Nethermind's own search (`A_start_on_another_store_than_the_installed_copy_does_not_report_its_block`). How soon
  blocks are executed after an install with this build was not measured.
- A copy is fetched and installed only in state-sync mode; one in flight when the node leaves that mode is abandoned
  without counting as failed (`ArkivStateSyncTests.A_copy_being_fetched_is_abandoned_when_the_node_leaves_state_sync_mode`),
  and an install that finds the mode left as it publishes is rolled back, also without counting as failed.
  State sync starts over after a failure outside a copy's handling, after 2 s and then twice as long each time up to a
  minute (`State_sync_starts_over_after_a_failure_outside_a_copy_and_installs_it`), and a download a stopped node left
  beside the store is removed at the next start (`ArkivStartupTests.A_download_a_stopped_node_left_is_removed_as_the_node_is_composed`).
- On one host every devnet peer is 127.0.0.1, so `Network.FilterPeersByRecentIp=false` is needed for a peer to come
  back after a restart (`scripts/run-devnet.sh` sets it).
- Found while building this, in Nethermind itself: satellite protocols that start before a peer's `eth` handler were
  parked under the session's id alone, so of two parked on one session (here `arkiv` and `snap`) only the last reached
  the sync peer. Fixed in `ProtocolsManager` (`fix(network): attach every satellite protocol parked before eth`).

## Operation

| | arkiv-reth | Nethermind + plugin |
| --- | --- | --- |
| Joining | published snapshot (or `FROM_GENESIS=1`) | from genesis, every block executed; or, opt-in, state sync from the store of a peer the operator trusts (`arkiv/1`): only the copy's head commit is checked against the header, so that peer is trusted for the records and for files safe to parse ([Joining by state sync](../README.md#joining-by-state-sync)) |
| Reorg below the committed head | cannot rewind: the node stops ("the arkiv store cannot rewind") | restores a periodic GolemDB copy on the new branch and replays forward |
| Restart after a crash | store is the only record | store and Nethermind reconciled: blocks the store already holds are replayed from their recorded results. The tests stop the process in each named step of an adoption, a restore and a state-sync install, reopening the files and database rows it left, and inject some storage failures; the next start resolves those states, except that a published state-sync install waits for its block's header and for state sync to run again, and a few states the steps name need the operator ([the steps](architecture.md#when-the-process-stops-part-way)) |
| History | head only | `rabdi_archive`: blocks, receipts, logs, accounts at every block, entities at every block |

## Not Rabdi: arkiv-op-geth / arkiv-op-reth

`arkiv-op-geth` and `arkiv-op-reth` are the earlier OP Stack product (an EVM precompile at `0x4400…0044` keeping
entities as accounts in the Merkle-Patricia trie). Their state root is an MPT root, so they cannot validate Rabdi's
headers — not even block 0: over the same genesis allocation the account trie's root makes block 0 hash differently
(the plugin logs both at genesis). The reference for Rabdi is `arkiv-reth`.
