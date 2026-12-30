# Nethermind.Xdc

Nethermind's implementation of the [XDC Network](https://xdc.org) — the XDPoS 2.0 consensus engine plus the
execution, networking, storage and RPC behaviour that XDC layers on top of a standard Ethereum client.

Everything ships as two Autofac-based consensus plugins, selected by `sealEngineType` in the chainspec:

| Plugin                                            | `sealEngineType` | Module                                       | Chains                                                        |
| ------------------------------------------------- | ---------------- | -------------------------------------------- | ------------------------------------------------------------- |
| [`XdcPlugin`](XdcPlugin.cs)                        | `XDPoS`          | [`XdcModule`](XdcModule.cs)                   | XDC mainnet (`xdc.json`), Apothem testnet (`xdc-testnet.json`) |
| [`XdcSubnetPlugin`](XdcSubnetPlugin.cs)            | `XDPoSSubnet`    | [`XdcSubnetModule`](XdcSubnetModule.cs)       | XDC subnets                                                    |

`XdcSubnetModule` derives from `XdcModule` and only overrides what differs, so the two share nearly the whole
stack (see [Subnets](#subnets)).

> [!IMPORTANT]
> **XDPoS 2.0 (V2/HotStuff) only.** V1 consensus is not supported and pre-V2 state is not available. `switchBlock`
> (80,370,000 on mainnet, 56,828,700 on Apothem) is the last V1 block; V2 starts at `switchBlock + 1`.
>
> - V1 blocks cannot be executed, so the bundled mainnet and Apothem profiles skip V1 execution by fast-syncing from
>   a pivot above `switchBlock` (`xdc_archive.json` pins `PivotNumber` 80,370,001). A subnet with `switchBlock = 0`
>   has no V1 blocks to skip. See [Synchronisation](#synchronisation).
> - Below `switchBlock` a synced node holds headers from genesis, bodies, receipts and logs only from
>   `AncientBodiesBarrier`/`AncientReceiptsBarrier` (80,368,000 on mainnet, 56,828,700 on Apothem), and state only
>   from the sync pivot.
> - V1-era consensus RPCs fail explicitly. `XDPoS_calculateBlockInfoByV1EpochNum` always fails with
>   `V1 epoch is not supported`, and so do `XDPoS_getBlockInfoByEpochNum`, `eth_getCandidates` and
>   `eth_getCandidateStatus` for an epoch below `switchEpoch`. `XDPoS_getSnapshot*`, `XDPoS_getSigners*`,
>   `eth_getBlockSignersBy*` and `eth_getBlockFinalityBy*` fail with `Unsupported block version : V1` below
>   `switchBlock`, except at genesis, where `eth_getBlockSignersBy*` returns `[]` and `eth_getBlockFinalityBy*`
>   returns `0`. See [JSON-RPC](#json-rpc).
>
> Route V1-era consensus and history queries to an XDPoSChain node.

## Table of contents

1. [Module layout](#module-layout)
2. [Consensus — XDPoS 2.0](#consensus--xdpos-20)
3. [Epochs, snapshots and masternodes](#epochs-snapshots-and-masternodes)
4. [Penalties and rewards](#penalties-and-rewards)
5. [Block and header format](#block-and-header-format)
6. [Networking](#networking)
7. [Synchronisation](#synchronisation)
8. [Execution differences](#execution-differences)
9. [Storage](#storage)
10. [JSON-RPC](#json-rpc)
11. [Configuration](#configuration)
12. [Subnets](#subnets)
13. [Testing](#testing)
14. [References](#references)

---

## Module layout

```
Nethermind.Xdc/
├── Contracts/     System contract wrappers (masternode voting, minted record)
├── Discovery/     Discv4 overrides — XDC has no ENR request/response
├── Errors/        Consensus-specific exception types
├── P2P/           xdpos2 (eth/100) subprotocol: vote, timeout, syncInfo
├── RLP/           Header, certificate, vote, timeout and snapshot encoders
├── RPC/           XDPoS_* module and eth_* extensions
├── Spec/          Chainspec engine parameters, release spec, spec provider
├── TxPool/        Special-transaction filters, gossip policy, comparer
├── Types/         Consensus value types (QC, TC, Vote, Snapshot, …)
└── *.cs           Consensus orchestration, managers, validators, producers
```

The consensus core is roughly:

```
┌──────────────────────────────────────────────────────────────────────┐
│                        XDPoS 2.0 CONSENSUS                           │
│                                                                      │
│  XdcHotStuff  ── round driver: leader check, propose, vote, timeout   │
│      │                                                               │
│      ├── XdcBlockProducer ── XdcSealer ── XdcBlockSuggester           │
│      │                                                               │
│      ▼                                                               │
│  XdcConsensusContext ── CurrentRound, HighestQC, LockQC,              │
│      │                  HighestTC, HighestCommitBlock                 │
│      │                                                               │
│      ├── VotesManager                ── collect votes → build QC      │
│      ├── QuorumCertificateManager    ── verify/commit QC, 3-chain     │
│      ├── TimeoutCertificateManager   ── timeouts → TC, liveness       │
│      ├── SyncInfoManager             ── QC/TC catch-up between peers  │
│      ├── EpochSwitchManager          ── epoch boundaries, committees  │
│      ├── SnapshotManager             ── candidate sets at gap blocks  │
│      ├── MasternodesCalculator       ── candidates − penalties        │
│      └── PenaltyHandler              ── liveness/penalty accounting   │
│                                                                      │
├──────────────────────────────────────────────────────────────────────┤
│  XdcBlockTree │ XdcHeaderStore │ XdcBlockStore │ XdcSnapshots DB      │
└──────────────────────────────────────────────────────────────────────┘
```

---

## Consensus — XDPoS 2.0

XDPoS 2.0 is a HotStuff-derived BFT protocol. Blocks carry a round number and a quorum certificate for their
parent; a block is finalised once three consecutive rounds are chained on top of it.

### Round lifecycle

[`XdcHotStuff`](XdcHotStuff.cs) implements `IBlockProducerRunner` and drives one task per round. A round is
(re)started by a new head block, by a round change, or at startup, and only while the node is synced or
bootstrapping a fresh chain.

```
SetNewRound(N)
   │
   ├─ Vote on current head (if it is a V2 block and we are a masternode)
   │     └─ VotesManager.VerifyVotingRules → CastVote → broadcast
   │
   └─ TryPropose
         ├─ Parent = block referenced by HighestQC (not necessarily head)
         ├─ Leader for round N == our signer address?
         ├─ State for that parent available (process the fork block if not)?
         ├─ Wait until parent.Timestamp + MinePeriod
         └─ BuildAndProposeBlock → XdcBlockProducer → XdcSealer → block tree
```

The node proposes at most once and votes at most once per round.

### Leader selection

Round-robin over the epoch's masternode set ([`XdcHotStuff.GetLeaderAddress`](XdcHotStuff.cs)):

```
leaderIndex = (round % EpochLength) % masternodes.Length
```

On an epoch-switch round the *next* epoch's masternodes are computed first. The same formula is re-checked in
[`XdcSealValidator.ValidateParams`](XdcSealValidator.cs), which rejects a block whose recovered author is not
the expected leader.

### Voting rules

[`VotesManager.VerifyVotingRules`](VotesManager.cs) admits a vote only when all hold:

1. no vote has been cast at a round ≥ `CurrentRound` (no double voting), including before a restart;
2. the block's round equals `CurrentRound`;
3. `LockQC` is unset, **or** the block's parent QC round is above `LockQC`'s round, **or** the block descends
   from the locked block (ancestry walk).

Votes received from peers are additionally dropped when they are too far from the head block or the current
round.

`CastVote` stores the round in the `XdcVotes` database before signing. The node keeps syncing but does not vote if the
stored round cannot be read, or if the database was repaired after corruption, since a repair can drop the record or
restore an older one. It then logs an error and counts each skipped vote in a metric. To clear the record, stop the
node and delete the `XdcVotes` database folder. Do this only when:

- the node refuses to vote for one of those reasons, and the network has moved past the rounds it may have voted in; or
- all masternodes roll the chain back together, since they would otherwise refuse to vote again in the replayed rounds.

### Quorum certificates

```
Vote (BlockRoundInfo + GapNumber, signed)
   │  signature recovered against the gap snapshot's candidate set
   ▼
Vote pool, keyed by (round, block hash)
   │  count ≥ masternodes × CertificateThreshold
   │  signatures re-checked against the epoch's masternodes, deduplicated by signer
   ▼
QuorumCertificate { ProposedBlockInfo, Signature[], GapNumber }
   │
   ▼
QuorumCertificateManager.CommitCertificate
```

Votes may arrive before the block they refer to; they are buffered and drained once the block shows up. Vote
pools are pruned to a short window of recent rounds.

`CommitCertificate` ([`QuorumCertificateManager`](QuorumCertificateManager.cs)) then:

1. raises `HighestQC` if the QC's round is higher;
2. raises `LockQC` to the proposed block's *parent* QC;
3. applies the 3-chain rule and, on success, updates `HighestCommitBlock` and calls
   `IBlockTree.ForkChoiceUpdated`;
4. advances the round to `qc.Round + 1`.

It is also invoked for every processed header as the main chain advances, which is how a syncing node rebuilds
consensus state from the chain alone.

Certificate verification requires `ceil(masternodes × CertificateThreshold)` distinct valid signatures over the
vote hash, and that the QC's `GapNumber` matches the gap block implied by the epoch switch.

### 3-chain finalisation

```
Round N-2          Round N-1          Round N
┌────────┐        ┌────────┐        ┌────────┐
│Block B │◀───────│Block C │◀───────│Block D │
│ QC(A)  │        │ QC(B)  │        │ QC(C)  │
└────────┘        └────────┘        └────────┘
     ▲
     └── committed when QC(D) is processed
```

The rounds must be strictly consecutive — a gap anywhere in the three-block chain blocks the commit — and the
committed head never moves backwards.

### Timeouts and liveness

[`TimeoutTimer`](TimeoutTimer.cs) fires after `TimeoutPeriod` seconds without progress.
[`TimeoutCertificateManager`](TimeoutCertificateManager.cs) then:

```
OnCountdownTimer
   ├─ masternode? sign Timeout(round, gapNumber) and broadcast
   ├─ TimeoutCounter++
   ├─ every TimeoutSyncThreshold timeouts → broadcast SyncInfo(HighestQC, HighestTC)
   └─ reset timer

HandleTimeoutVote (own or received)
   ├─ same round only, signer must be in the gap snapshot's candidate set
   ├─ pool by round; count ≥ masternodes × CertificateThreshold
   └─ TimeoutCertificate { Round, Signature[], GapNumber }
         └─ ProcessTimeoutCertificate → HighestTC, SetNewRound(round + 1)
```

Timeouts and timeout certificates referring to an epoch far from the head are discarded.

### SyncInfo

[`SyncInfoManager`](SyncInfoManager.cs) exchanges `(HighestQC, HighestTC)` so a lagging node can jump to the
current round without waiting for blocks. Incoming `SyncInfo` is rejected when both certificates are at or
below what the node already knows, or when either certificate fails verification; otherwise the TC is processed
and the QC committed. A TC for a round below the current one is skipped, as it cannot advance the round.

### Fork choice

[`XdcBlockTree`](XdcBlockTree.cs) replaces total-difficulty fork choice, since every XDC block adds difficulty 1
([`XdcDifficultyCalculator`](XdcDifficultyCalculator.cs)):

- A suggested block is accepted only if it descends from `HighestCommitBlock`; anything on a dead fork, or at or
  below the committed height, is rejected.
- Equal-TD ties are broken by consensus round, then by whether the node produced the block itself.

### Forensics

[`IForensicsProcessor`](IForensicsProcessor.cs) receives committed QC chains and vote-equivocation candidates.
`NullForensicsProcessor` is registered by default; equivocation detection and proof gossip are not yet wired up.

---

## Epochs, snapshots and masternodes

An epoch is `EpochLength` blocks. The candidate set for an epoch is snapshotted `Gap` blocks *before* the epoch
starts, so validators can be agreed on ahead of the switch.

```
Block number                    Action
──────────────────────────────────────────────────────────────────────
epochBase                       Epoch switch: header carries Validators + Penalties
…                               Normal blocks
epochBase + (EpochLength − Gap) Gap block: snapshot candidates from the voting contract
…                               Normal blocks
epochBase + EpochLength         Next epoch switch, using the snapshot above
```

With `EpochLength = 900` and `Gap = 450` the gap block sits halfway through the epoch, 450 blocks before the
epoch it configures. A snapshot is `{ BlockNumber, HeaderHash, NextEpochCandidates }`, RLP-encoded into the
`XdcSnapshots` database and cached in memory. [`SnapshotManager`](SnapshotManager.cs) reads candidates from the
masternode voting contract ordered by stake, or from `GenesisMasterNodes` at genesis, and can recompute a
missing snapshot on demand as long as the gap block's state is still available.

Epoch-switch detection ([`EpochSwitchManager`](EpochSwitchManager.cs)) differs either side of `SwitchBlock`:
below it, a switch is every `EpochLength`th block; above it, a block starts a new epoch when its parent QC's
round falls in the previous epoch. [`BaseEpochSwitchManager`](BaseEpochSwitchManager.cs) resolves and caches the
`EpochSwitchInfo` (masternodes, standby nodes, penalties) for any header by walking back to its epoch-switch
block.

[`MasternodesCalculator`](MasternodesCalculator.cs) derives the next committee:

```
candidates = snapshot(gap).NextEpochCandidates
penalties  = PenaltyHandler.HandlePenalties(...)
masternodes = (candidates − penalties).Take(MaxMasternodes)
```

The first V2 epoch is the exception: it uses the raw candidate list, since there is no V2 history to penalise
against yet.

Under `TIPUpgradeReward`, candidates beyond the masternode cap are further split into **protector** and
**observer** tiers (`MaxProtectorNodes`, `MaxObserverNodes`) for reward purposes.

---

## Penalties and rewards

### Penalties

[`PenaltyHandler`](PenaltyHandler.cs) counts blocks produced per miner since the previous epoch switch and
penalises any masternode that produced too few (or none at all). The threshold is a hard-coded single block
until `TIPUpgradePenalty` activates, after which the configured `MinimumMinerBlockPerEpoch` applies. Two
comeback paths exist, selected by the same flag:

| | Pre-`TIPUpgradePenalty` | Post-`TIPUpgradePenalty` |
| --- | --- | --- |
| Penalty window | `XdcConstants.LimitPenaltyEpochV2` epochs | `LimitPenaltyEpoch` epochs |
| Comeback scan | last `RangeReturnSigner` blocks | last `EpochLength` blocks |
| Comeback condition | one signing tx for a block at a `MergeSignRange` multiple | `MinimumSigningTx` such signing txs |

Penalised addresses are written into the epoch-switch header's `Penalties` field and re-derived independently
by every validator during seal validation.

### Rewards

[`XdcRewardCalculator`](XdcRewardCalculator.cs) pays out **only at epoch-switch blocks**, based on signing
transactions observed two epochs back (blocks at heights that are multiples of `MergeSignRange`):

- **Pre-`TIPUpgradeReward`** — `Reward` XDC for the epoch, split proportionally to each masternode's signing
  count.
- **Post-`TIPUpgradeReward`** — fixed `MasternodeReward` / `ProtectorReward` / `ObserverReward` (XDC) per
  qualifying signer, with minted and burned totals reported to the minted-record contract
  ([`IMintedRecordContract`](Contracts/IMintedRecordContract.cs)).

Each signer's reward is split 90% to the candidate owner (resolved through the masternode voting contract) and
10% to `FoundationWalletAddr`.

The per-epoch breakdown is persisted by [`RewardsStore`](RewardsStore.cs) in the `XdcRewards` database, which
backs `eth_getRewardByHash` and `XDPoS_getRewardByAccount`.

### Signing transactions

[`SignTransactionManager`](SignTransactionManager.cs) is what makes the above possible. On every processed head
block whose number is a multiple of `MergeSignRange`, a masternode submits a zero-gas-price transaction to
`BlockSignerContract` carrying `sign(uint256 blockNumber, bytes32 blockHash)`. Only recent blocks are signed, so
a node catching up does not flood the pool replaying old ones.

---

## Block and header format

[`XdcBlockHeader`](XdcBlockHeader.cs) extends `BlockHeader` with:

| Field | Meaning |
| --- | --- |
| `Validators` | Concatenated masternode addresses; set only on epoch-switch blocks |
| `Penalties` | Concatenated penalised addresses; set only on epoch-switch blocks |
| `Validator` | 65-byte ECDSA seal over the header |
| `ExtraConsensusData` | Decoded from `ExtraData` |
| `IsSelfMined` | Local flag used as the last fork-choice tie-break |

`ExtraData` for a V2 block is a consensus-version byte followed by RLP-encoded
[`ExtraFieldsV2`](Types/ExtraFieldsV2.cs) — `{ BlockRound, QuorumCert }`. Headers up to and including `SwitchBlock`
keep the V1 clique-style layout: 32-byte vanity, packed signer list, 65-byte seal.

Other header invariants: uncles must be empty ([`MustBeEmptyUnclesValidator`](MustBeEmptyUnclesValidator.cs)),
difficulty is always 1, `MixHash` is zero, and on epoch-switch blocks the vote nonce must be zero.

Consensus value types live in [`Types/`](Types):

```csharp
BlockRoundInfo      { Hash, Round, BlockNumber }
Vote                { ProposedBlockInfo, GapNumber, Signature, Signer }
QuorumCertificate   { ProposedBlockInfo, Signature[], GapNumber }
Timeout             { Round, Signature, GapNumber, Signer }
TimeoutCertificate  { Round, Signature[], GapNumber }
SyncInfo            { HighestQuorumCert, HighestTimeoutCert }
Snapshot            { BlockNumber, HeaderHash, NextEpochCandidates }
EpochSwitchInfo     { Masternodes, StandbyNodes, Penalties, EpochSwitchBlockInfo, EpochSwitchParentBlockInfo }
```

Votes and timeouts are signed over the Keccak hash of their RLP encoding, and all signatures must be low-S.

---

## Networking

### xdpos2 subprotocol

[`XdcProtocolHandler`](P2P/XdcProtocolHandler.cs) extends `Eth63ProtocolHandler` and advertises itself as
`xdpos2`, protocol version **100**, adding three message codes:

| Code | Message | Handler |
| --- | --- | --- |
| `0xe0` | `VoteMsg` | `VotesManager.OnReceiveVote` |
| `0xe1` | `TimeoutMsg` | `TimeoutCertificateManager.OnReceiveTimeout` |
| `0xe2` | `SyncInfoMsg` | `SyncInfoManager.VerifySyncInfo` → `ProcessSyncInfo` |

Votes and timeouts are ignored entirely while the node is syncing (unless it is bootstrapping from genesis), and
re-broadcast is deduplicated so a message is forwarded to a peer at most once.
[`RelayFilter`](RelayFilter.cs) also forwards only one vote per signer and round, and one timeout per signer, round
and gap number, for rounds within 10 of the current one.

[`XdcP2PCapabilityResolver`](XdcP2PCapabilityResolver.cs) replaces the default resolver so the node advertises
exactly `eth/100`, `eth/164` and `eth/165` — one per registered handler. A peer that shares no capability at all
(an old `tomo` node offering nothing above `eth/63`, for example) is disconnected with `NoCapabilityMatched`.

### Discovery

[`XdcDiscoveryApp`](Discovery/XdcDiscoveryApp.cs) overrides the default Discv4 app: XDC does not implement the
ENR request/response messages, so [`XdcKademliaAdapter`](Discovery/XdcKademliaAdapter.cs) disables remote ENR
refresh and [`XdcDiscoveryHandler`](Discovery/XdcDiscoveryHandler.cs) plus
[`XdcPingMsgSerializer`](Discovery/XdcPingMsgSerializer.cs) adjust wire compatibility.

---

## Synchronisation

Header validation needs the gap-block snapshot for the epoch being validated, but fast sync never processes
those blocks. XDC therefore rebuilds them as part of state sync:

- [`XdcStateSyncSnapshotManager`](XdcStateSyncSnapshotManager.cs) computes every gap block between the first
  reachable epoch switch and the pivot.
- [`XdcStateSyncPivot`](XdcStateSyncPivot.cs) walks those gap blocks as intermediate sync targets, storing each
  snapshot as its state becomes available, before finalising on the real pivot.
- On a subnet, [`SubnetStateSyncSnapshotManager`](SubnetStateSyncSnapshotManager.cs) takes each gap snapshot's
  penalties from the header after the gap block, as recomputing them needs block bodies below the pivot. Its
  candidates are still read in stake order from the gap state, since their order picks the masternodes and the
  header's order isn't validated. This is why a subnet's pivot must not be a gap block (see
  [Setting up a subnet](#setting-up-a-subnet)).
- [`XdcBeaconSyncStrategy`](XdcBeaconSyncStrategy.cs) neutralises the merge/beacon code paths and reports the
  configured pivot as the sync target. Once the pivot state is synced, it also holds full sync back until old bodies
  sync has stored the bodies below the pivot that the first epoch rewards read.

### Snap sync and flat storage

On a fresh database (`xdc-testnet` for Apothem):

```sh
nethermind --config xdc --Sync.SnapSync true --FlatDb.Enabled true
```

Requires a snap-capable peer with `Sync.SnapServingEnabled`, HalfPath or flat storage, and retained states
covering all gap blocks and the pivot throughout sync. Increase `Sync.SnapServingMaxDepth` and retention
(`Pruning.PruningBoundary` for HalfPath, `FlatDb.MinReorgDepth` for flat); the default 128-block snap window is
too short. Larger windows cannot recover pruned states. Set matching `Sync.PivotNumber`, `Sync.PivotHash` and
`Sync.PivotTotalDifficulty` for a recent canonical pivot.

Gap states require full trie verification even with `Sync.VerifyTrieOnStateSyncFinished=false`, which can be
slow for large states. Flat storage cannot serve legacy `GetNodeData` requests from XDPoSChain peers, so bundled
XDC profiles keep it disabled.

---

## Execution differences

### Special transactions

[`XdcExtensions.Transactions`](XdcExtensions.Transactions.cs) recognises two **overlapping but distinct** sets of
transactions by recipient, and [`XdcTransactionProcessor`](XdcTransactionProcessor.cs) dispatches on them
separately:

| Set | Recipients | Effect |
| --- | --- | --- |
| Fee-exempt | `BlockSignerContract`, `RandomizeSMCBinary` | Sender buys no gas and pays no fee |
| Execution-skipping | `BlockSignerContract`, plus the DEX/lending contracts (`XDCXAddressBinary`, `XDCXLendingAddressBinary`, `XDCXLendingFinalizedTradeAddressBinary`, `TradingStateAddressBinary`) | No intrinsic gas, no gas validation, EVM skipped, empty successful receipt |

The overlap is only partial, and the difference is what determines gas accounting:

- **Sign** transactions are in both sets — free *and* skipped — but the nonce is still checked and incremented.
- **Randomize** transactions are fee-exempt only. They charge intrinsic gas, take the normal nonce path and
  **execute in the EVM**, consuming block gas; only the sender's payment is waived.
- **Trading / lending** transactions are execution-skipping only, with nonce checks bypassed.

The DEX/lending contracts qualify only inside the `TipXDCX` → `TIPXDCXReceiverDisable` window, which is already
closed on mainnet.

### Fees and blacklist

- Post-`TipTrc21Fee`, gas fees are paid to the **candidate owner** of the block beneficiary rather than the
  beneficiary itself. From `TIPBaseFeeBurn` the owner receives only the tip and the base fee is burned.
- Post-`BlackListHFNumber`, transactions with a blacklisted sender or recipient are rejected during execution,
  and on pool admission, so they are never gossiped.

### Block execution context

[`XdcBlockProcessor`](XdcBlockProcessor.cs) derives `PrevRandao` from the block number rather than a beacon
value, and forces blob base fee to zero, since XDC enables the `BLOBBASEFEE` opcode without blob transactions.

### Gas limit and base fee

- [`XdcGasLimitCalculator`](XdcGasLimitCalculator.cs) uses a fixed target (`TargetBlockGasLimit`, default
  420,000,000) until `DynamicGasLimitBlock`. After genesis, each step towards the target must satisfy the parent gas limit bound.
  Before the fork, coordinate the same target across producers. A producer that uses a different fixed ceiling
  can build an invalid successor after the gas limit moves towards another target.
  From the fork onwards, an unset target keeps the parent limit. Callers can override the target, but the XDC
  producer uses the configured value. The genesis exception for applying the raw target ends at the fork.
- [`XdcBaseFeeCalculator`](XdcBaseFeeCalculator.cs) returns a fixed base fee when EIP-1559 is enabled, mirroring
  the reference client: **12.5 gwei**, or **625 gwei** from `Gas2500xBlock`.

### Transaction pool

- [`FreeSpecialTransactionFilter`](TxPool/FreeSpecialTransactionFilter.cs) marks the fee-exempt transactions
  free before hashing, so a full pool admits them instead of rejecting them as underpriced.
- [`SignTransactionFilter`](TxPool/SignTransactionFilter.cs) accepts fee-exempt transactions only from current
  epoch candidates, and only when the signed block is recent.
- [`BlackListedAddressFilter`](TxPool/BlackListedAddressFilter.cs) rejects transactions with a blacklisted
  sender or recipient once `BlackListHFNumber` activates, so they never reach a block or a peer. The rejection
  code is deliberately not `AcceptTxResult.Invalid`, which would disconnect the relaying peer.
- [`XdcTxGossipPolicy`](TxPool/XdcTxGossipPolicy.cs) withholds the DEX/lending family; sign and randomize
  transactions are gossiped normally.
- [`XdcTxFilterPipeline`](TxPool/XdcTxFilterPipeline.cs) lets the fee-exempt transactions bypass the
  block-producer filters, since they legitimately carry a zero gas price. The DEX/lending family still goes
  through them.
- [`XdcTransactionComparerProvider`](TxPool/XdcTransactionComparerProvider.cs) orders the pool with XDC's
  fee semantics.
- [`XdcTxSender`](XdcTxSender.cs) refuses the fee-exempt transactions sent over JSON-RPC, with the reference
  client's message. The node's own [`SignTransactionManager`](SignTransactionManager.cs) submits straight to the pool.

---

## Storage

All three are registered by [`XdcModule`](XdcModule.cs):

| Database | Contents | Written by |
| --- | --- | --- |
| `XdcSnapshots` | RLP-encoded candidate snapshots, keyed by gap block hash | [`SnapshotManager`](SnapshotManager.cs) |
| `XdcRewards` | JSON epoch-reward breakdowns, keyed by epoch block hash | [`RewardsStore`](RewardsStore.cs) |
| `XdcVotes` | The highest round this node voted in | [`VotesManager`](VotesManager.cs) |

None has dedicated RocksDB tuning options, which is why
[`XdcRocksDbConfigFactory`](XdcRocksDbConfigFactory.cs) exists.

[`XdcHeaderStore`](XdcHeaderStore.cs), [`XdcBlockStore`](XdcBlockStore.cs) and
[`XdcBlockhashStore`](XdcBlockhashStore.cs) exist so that headers round-trip through the XDC RLP decoders
registered by [`XdcHeaderModule`](XdcHeaderModule.cs).

---

## JSON-RPC

### `Xdc` module — [`IXdcRpcModule`](RPC/IXdcRpcModule.cs)

The methods are named `XDPoS_*`, but the module is registered as `Xdc` — that is the name to put in
`JsonRpc.EnabledModules`.

| Method | Purpose |
| --- | --- |
| `XDPoS_getSnapshot(block)` | Candidate snapshot at a block number |
| `XDPoS_getSnapshotAtHash(hash)` | Candidate snapshot at a block hash |
| `XDPoS_getSigners(block)` | Authorised signers at a block number |
| `XDPoS_getSignersAtHash(hash)` | Authorised signers at a block hash |
| `XDPoS_getMasternodesByNumber(block)` | Masternodes, standby nodes and penalties at a block; once the tiered reward fork is active, also the protector and observer tiers, each tier present only when it has nodes |
| `XDPoS_getLatestPoolStatus()` | Current vote pool and timeout pool, keyed by pool key |
| `XDPoS_getV2BlockByNumber(block)` | V2 block info: round, QC, committed status |
| `XDPoS_getV2BlockByHash(hash)` | Same, by hash |
| `XDPoS_networkInformation()` | Network id, system contract addresses and the effective XDPoS config |
| `XDPoS_getMissedRoundsInEpochByBlockNum(block)` | Rounds in the epoch with no block (V2 only) |
| `XDPoS_getRewardByAccount(account, begin, end)` | Rewards paid to an account across a block range |
| `XDPoS_getEpochNumbersBetween(begin, end)` | Epoch numbers spanned by a block range |
| `XDPoS_getBlockInfoByV2EpochNum(epoch)` | Epoch-switch block for a V2 epoch |
| `XDPoS_calculateBlockInfoByV1EpochNum(epoch)` | Always fails: V1 epochs are not supported |
| `XDPoS_getBlockInfoByEpochNum(epoch)` | Epoch-switch block (V2 epochs only) |

On XDC chains a block number argument given as a plain string also accepts the `committed` tag, an alias for
`finalized`: the latest block committed by the three-chain rule. Of the methods above, `XDPoS_getMasternodesByNumber`,
`XDPoS_getV2BlockByNumber` and `XDPoS_getMissedRoundsInEpochByBlockNum` resolve it, as in the reference client. The tag
is not accepted by the log filter bounds of `eth_getLogs` and `eth_newFilter`, by `trace_filter`, or inside the
`{"blockNumber": ...}` object form.

### `eth` extensions — [`IXdcExtendedEthRpcModule`](RPC/IXdcExtendedEthRpcModule.cs)

| Method | Purpose |
| --- | --- |
| `eth_getOwnerByCoinbase(coinbase, block)` | Masternode owner for a coinbase address |
| `eth_getRewardByHash(blockHash)` | Epoch reward breakdown for an epoch-switch block |
| `eth_getTransactionAndReceiptProof(txHash)` | Merkle proofs for a transaction and its receipt |

`eth_getTransactionAndReceiptProof` returns as `receiptRoot` the root of the trie its receipt proof is built from, as
the reference client does. That trie holds each receipt with its transaction's type, while the header's `receiptsRoot`
holds a sign transaction's receipt as a legacy receipt. In a block with a typed sign transaction the two roots
therefore differ, for every transaction in the block, and the proof verifies against `receiptRoot` only.

---

## Configuration

All XDC parameters live under `engine.XDPoS.params` in the chainspec and are bound to
[`XdcChainSpecEngineParameters`](Spec/XdcChainSpecEngineParameters.cs), then projected onto
[`XdcReleaseSpec`](Spec/XdcReleaseSpec.cs) by
[`XdcChainSpecBasedSpecProvider`](Spec/XdcChainSpecBasedSpecProvider.cs).

Note that XDC has **two** dimensions of configuration: standard block-number forks (`TipTrc21Fee`,
`TIPUpgradeReward`, …) and *round*-based V2 configs. Both are resolved together, so the effective spec depends
on the block number *and* the consensus round.

### Chain-level parameters

| Parameter | Unit | Description |
| --- | --- | --- |
| `epoch` | blocks | Epoch length; also the modulus for leader rotation. `900` on mainnet and Apothem |
| `gap` | blocks | Distance before an epoch start at which the candidate snapshot is taken. `450` |
| `switchBlock` | block | Last V1 block; up to it, V1 (clique-style) rules apply, and V2 starts at `switchBlock + 1` |
| `switchEpoch` | epoch | Epoch number corresponding to `switchBlock`, used to number V2 epochs |
| `reward` | XDC | Per-epoch reward pool used before `TIPUpgradeReward` |
| `foundationWalletAddr` | address | Receives 10% of every signer reward |
| `newFoundationWalletAddr` | address | Replaces `foundationWalletAddr` from `TIPFoundationWallet`, which requires it |
| `masternodeVotingContract` | address | Candidate list, stake and owner lookups |
| `blockSignerContract` | address | Target of signing transactions |
| `randomizeSMCBinary` | address | Randomize contract; fee-exempt |
| `XDCXAddressBinary`, `XDCXLendingAddressBinary`, `XDCXLendingFinalizedTradeAddressBinary`, `tradingStateAddressBinary` | address | DEX/lending contracts with special transaction handling |
| `trc21IssuerSMC`, `xdcxListingSMC`, `relayerRegistrationSMC`, `lendingRegistrationSMC` | address | Registration contracts reported by `XDPoS_networkInformation`; the zero address when unset |
| `MergeSignRange` | blocks | Only blocks at multiples of this height are signed and counted for rewards. `15` |
| `RangeReturnSigner` | blocks | Comeback scan window before `TIPUpgradePenalty`. `150` |
| `genesisMasternodes` | address[] | Initial committee; parsed from genesis `extraData` when `switchBlock == 0` |
| `blackListedAddresses` | address[] | Blocked senders/recipients once `BlackListHFNumber` activates |

### Fork activation blocks

| Parameter | Effect once activated |
| --- | --- |
| `tip2019Block` | TIP-2019 rules |
| `TipTrc21Fee` | Gas fees paid to the masternode owner instead of the beneficiary |
| `TipXDCX` | DEX/lending transactions get special handling |
| `TIPXDCXMinerDisable` / `TIPXDCXReceiverDisable` | End of the miner-side / receiver-side XDCX handling |
| `BlackListHFNumber` | Blacklist enforcement |
| `TIPUpgradeReward` | Fixed-rate masternode/protector/observer rewards and minted-record accounting |
| `TIPUpgradePenalty` | New penalty comeback rules (`LimitPenaltyEpoch`, `MinimumSigningTx`) |
| `DynamicGasLimitBlock` | Keep the parent gas limit when the target is unset and allow caller overrides |
| `Gas50xBlock` | Transaction pool gas price floor raised 50×, from 0.25 to 12.5 gwei |
| `Gas2500xBlock` | Gas price floor and base fee raised to 2500× the default, 625 gwei |
| `TIPProportionalReward` | Signers paid in proportion to the sign slots they signed; enables the per-role reward tiers |
| `TIPBaseFeeBurn` | Base fee burned; the masternode owner receives only the tip |
| `TIPFoundationWallet` | Foundation share of the epoch reward paid to `newFoundationWalletAddr`; not scheduled on any network |
| `TIPValidatorOrder` | Epoch switch validators must be in the expected order, not only the same set; not scheduled on any network. On subnets, leave `TIPValidatorOrder` unset until all clients enforce validator order at the same height |

Standard Ethereum forks use the usual `eip*Transition` parameters, set to the reference client's gates: the Berlin and
Shanghai EIPs it ties to EIP-1559 activate at `eip1559Transition`, and Prague (EIP-2028, 2537, 2935, 7623, 7702) at
its `PragueBlock`, scheduled on Apothem only. Typed transactions follow their own EIP: access-list transactions are
accepted from `eip2930Transition` and dynamic-fee transactions from `eip1559Transition`; there is no
`eip2718Transition`.

### `v2Configs` — round-scoped parameters

`v2Configs` is a list ordered by `SwitchRound`; the entry with the greatest `SwitchRound ≤ round` applies. The
list **must** contain an entry with `SwitchRound: 0` and must not repeat a round — a chainspec that violates
either fails to load.

| Field | Unit | Description |
| --- | --- | --- |
| `SwitchRound` | round | Round from which this entry applies |
| `MaxMasternodes` | count | Committee cap. `108` on mainnet |
| `MaxProtectorNodes` / `MaxObserverNodes` | count | Reward-tier caps (post-`TIPUpgradeReward`) |
| `CertificateThreshold` | fraction | Share of masternodes required for a QC or TC. `0.667` on mainnet |
| `TimeoutPeriod` | **seconds** | Round timeout before a timeout vote is broadcast |
| `TimeoutSyncThreshold` | count | Broadcast `SyncInfo` after this many consecutive timeouts |
| `MinePeriod` | **seconds** | Minimum spacing between a parent block and its child. `2` |
| `MasternodeReward` / `ProtectorReward` / `ObserverReward` | XDC | Fixed per-signer epoch rewards (post-`TIPUpgradeReward`). Stated in XDC, as in the reference client, and scaled to wei on load. `63.42` on Apothem |
| `MinimumMinerBlockPerEpoch` | blocks | Below this, a masternode is penalised. Only honoured once `TIPUpgradePenalty` is active; before that a hard-coded `1` applies |
| `LimitPenaltyEpoch` | epochs | Penalty duration used post-`TIPUpgradePenalty`. `5` on Apothem; a chainspec that omits it falls back to `1` |
| `MinimumSigningTx` | count | Signing transactions needed to leave penalty |

Example — mainnet's current entry:

```json
{
  "SwitchRound": 3200000,
  "MaxMasternodes": 108,
  "CertificateThreshold": 0.667,
  "TimeoutSyncThreshold": 3,
  "TimeoutPeriod": 10,
  "MinePeriod": 2
}
```

---

## Subnets

[`XdcSubnetModule`](XdcSubnetModule.cs) reuses the whole mainnet stack and overrides only:

| Component | Subnet replacement | Why |
| --- | --- | --- |
| Engine parameters | [`XdcSubnetChainSpecEngineParameters`](Spec/XdcSubnetChainSpecEngineParameters.cs) | `sealEngineType` is `XDPoSSubnet` |
| Header decoding | [`XdcSubnetHeaderDecoder`](RLP/XdcSubnetHeaderDecoder.cs) via [`XdcSubnetBlockHeader`](XdcSubnetBlockHeader.cs) | Different header layout |
| Block production | [`XdcSubnetBlockProducer`](XdcSubnetBlockProducer.cs) | Subnet header fields |
| Epoch switching | [`SubnetEpochSwitchManager`](SubnetEpochSwitchManager.cs) | Epoch numbering without the V1 era |
| Snapshots | [`SubnetSnapshotManager`](SubnetSnapshotManager.cs) / [`SubnetSnapshot`](Types/SubnetSnapshot.cs) | Snapshots also carry `NextEpochPenalties` |
| State-sync snapshots | [`SubnetStateSyncSnapshotManager`](SubnetStateSyncSnapshotManager.cs) | Gap snapshot penalties come from the header after the gap block |
| Masternodes | [`SubnetMasternodesCalculator`](SubnetMasternodesCalculator.cs) | Penalties come from the snapshot, not recomputed |
| Penalties | [`SubnetPenaltyHandler`](SubnetPenaltyHandler.cs) | Penalties are supplied by the snapshot |
| Seal validation | [`XdcSubnetSealValidator`](XdcSubnetSealValidator.cs) | Subnet header/seal shape |
| Rewards | [`XdcSubnetRewardCalculator`](XdcSubnetRewardCalculator.cs) | Subnet reward model |
| Chainspec loading | [`XdcSubnetChainSpecLoader`](XdcSubnetChainSpecLoader.cs) | Builds a subnet genesis header |

### Setting up a subnet

A subnet is a standalone chain shared by Go (`xinfinorg/xdcsubnets`) and Nethermind nodes, described to each
by its own file — `genesis.json` for the Go nodes, `chainspec.json` here. The two are hand-maintained and have
to agree: the formats differ field by field, no conversion between them is trustworthy, and a chainspec that
drifts from the genesis is the usual reason Nethermind nodes never sync with the Go ones. Check every value
below against the genesis rather than assuming it was carried over.

A working subnet chainspec looks like this (four masternodes, chain id 63473):

```json
{
  "name": "xdpos-chain",
  "engine": {
    "XDPoSSubnet": {
      "params": {
        "epoch": 90,
        "gap": 45,
        "reward": 2,
        "switchBlock": 0,
        "switchEpoch": 0,
        "tip2019Block": 1,
        "TipTrc21Fee": 1,
        "MergeSignRange": 15,
        "RangeReturnSigner": 150,
        "DynamicGasLimitBlock": 99999999999999,
        "BlackListHFNumber": 99999999999999,
        "blackListedAddresses": [],
        "foundationWalletAddr": "0xe03629a8664f947f1bea4bced2ce5475e801ac94",
        "masternodeVotingContract": "0x0000000000000000000000000000000000000088",
        "blockSignerContract": "0x0000000000000000000000000000000000000089",
        "randomizeSMCBinary": "0x0000000000000000000000000000000000000090",
        "XDCXAddressBinary": "0x0000000000000000000000000000000000000091",
        "tradingStateAddressBinary": "0x0000000000000000000000000000000000000092",
        "XDCXLendingAddressBinary": "0x0000000000000000000000000000000000000093",
        "XDCXLendingFinalizedTradeAddressBinary": "0x0000000000000000000000000000000000000094",
        "v2Configs": [
          {
            "switchRound": 0,
            "maxMasternodes": 108,
            "certificateThreshold": 0.667,
            "timeoutSyncThreshold": 3,
            "timeoutPeriod": 10,
            "minePeriod": 1
          }
        ]
      }
    }
  },
  "params": {
    "chainId": 63473,
    "eip7Transition": 1,
    "eip150Transition": 2,
    "eip155Transition": 3,
    "eip160Transition": 3,
    "eip161abcTransition": 3,
    "eip161dTransition": 3,
    "MaxCodeSizeTransition": 3,
    "MaxCodeSize": 24576,
    "eip140Transition": 4,
    "eip211Transition": 4,
    "eip214Transition": 4,
    "eip658Transition": 4,
    "eip145Transition": 0,
    "eip1014Transition": 0,
    "eip1052Transition": 0,
    "eip1283Transition": 0,
    "eip152Transition": 0,
    "eip1108Transition": 0,
    "eip1344Transition": 0,
    "eip1884Transition": 0,
    "eip2200Transition": 0,
    "eip3198Transition": 0,
    "eip3855Transition": 0,
    "eip2718Transition": 999999999999,
    "eip2930Transition": 999999999999,
    "eip1559Transition": 999999999999,
    "eip2929Transition": 999999999999,
    "eip1153Transition": 999999999999,
    "eip4844Transition": 999999999999,
    "eip1559ElasticityMultiplier": "0x1"
  },
  "genesis": {
    "difficulty": "0x1",
    "gasLimit": "0x47b760",
    "timestamp": "0x6a9368ff",
    "parentHash": "0x0000000000000000000000000000000000000000000000000000000000000000",
    "baseFeePerGas": "0x2e90edd00",
    "extraData": "0x…"
  },
  "accounts": {
    "0000000000000000000000000000000000000088": {
      "balance": "0x18d0bf423c03d8de000000",
      "code": "0x6080604052…",
      "storage": { "0x…": "0x…" }
    }
  },
  "nodes": []
}
```

What that file has to get right:

- **Engine key** — `engine.XDPoSSubnet` is what activates [`XdcSubnetPlugin`](XdcSubnetPlugin.cs); the seal
  engine type is derived from it, and it has to be the only engine in the file. Keys bind case-insensitively,
  so `switchRound`/`minePeriod` works as well as `SwitchRound`/`MinePeriod`.
- **No V1 era** — keep `switchBlock` and `switchEpoch` at `0`. The genesis committee then comes from the
  genesis `extraData`, laid out as 32 bytes of vanity, one 20-byte masternode address each, and 65 bytes of
  (zero) seal — 177 bytes for four masternodes. `genesisMasternodes` is only read when `switchBlock > 0`.
- **Fork schedule** — the part that most needs to be exact, and the one no mechanical translation of the
  genesis gets right: the Go `config` block names four forks (`homesteadBlock`, `eip150Block`,
  `eip155Block`/`eip158Block`, `byzantiumBlock`), while XDPoSChain's EVM implements a good deal more than that
  unconditionally. Every EIP has to be placed by hand to match what that EVM actually does — which is neither
  current Ethereum nor mainnet XDC. Both "set everything to `0`" and copying mainnet's `params` from
  [`Chains/xdc.json`](../Chains/xdc.json) (activation heights tens of millions of blocks up, none of which a
  chain starting at 0 reaches) produce a subnet on the wrong rules. The schedule above is the one a working
  subnet runs: the four genesis forks staged at blocks 1–4, a specific Constantinople/Istanbul/Shanghai subset
  from `0` — `eip3198` and `eip3855` are in it, `eip2028` is not — and Berlin and later pushed out of reach
  with `999999999999`, so there are no typed transactions, no EIP-1559, no 2929/3529 repricing and no
  transient storage. Where the two clients disagree here they diverge on execution rather than fail loudly, so
  verify against the Go client's behaviour, not against its config.
- **Genesis fields** — only the members of
  [`ChainSpecGenesisJson`](../Nethermind.Specs/ChainSpecStyle/Json/ChainSpecGenesisJson.cs) are bound, and
  unmapped JSON members are dropped without a warning: the beneficiary key is `author`, not `coinbase`, and a
  Go-client genesis' `validators`, `nextValidators`, `penalties`, `number`, `nonce`, `mixHash` and `gasUsed`
  have no effect — the subnet genesis header ends up with empty validator and penalty fields. Compare the
  resulting genesis hash against the Go client before peering the two implementations.
- **Voting contract** — `extraData` seeds the genesis committee only; every later epoch takes its candidates
  from `masternodeVotingContract`, so that contract must be pre-deployed under `accounts` with its storage
  seeded (candidate list, stakes, owners). Without it the committee is empty from the first gap block on.
- **Epoch geometry** — `gap` must be non-zero and smaller than `epoch`; in both degenerate cases the switch
  block is the only block that ever gets a snapshot, silently. The snapshot for an epoch is taken at
  `epochStart - gap`. `CertificateThreshold` is a fraction of the epoch's committee size, so `0.667` with four
  masternodes means three votes per certificate.
- **Keys that look active but are not** — `period`, `rewardCheckpoint`, `eip1234Transition` and
  `XDCXAddrBinary` all appear in chainspecs in the wild and none of them bind; unmapped members are dropped
  silently here too. Harmless for a subnet, but block spacing comes from `v2Configs[].minePeriod` rather than
  `period`, and the DEX contract only takes effect under the bound spelling, `XDCXAddressBinary` — which is
  what the skeleton above uses.

The node config only has to point at the chainspec and turn on block production; everything else about a node
— JSON-RPC, ports, peers, keys, data directory — is per-node and belongs in its own CLI options or
`NETHERMIND_*` environment variables, not in the chain description:

```json
{
  "Init": {
    "ChainSpecPath": "/work/chainspec.json",
    "BaseDbPath": "nethermind_db/xdc-subnet",
    "LogFileName": "xdc-subnet.log",
    "StateDbKeyScheme": "Hash"
  },
  "FlatDb": { "Enabled": false },
  "TxPool": { "BlobsSupport": "Disabled" },
  "Blocks": { "TargetBlockGasLimit": 420000000 },
  "Sync": { "FastSync": true, "NeedToWaitForHeader": true, "VerifyTrieOnStateSyncFinished": true },
  "Merge": { "Enabled": false },
  "Mining": { "Enabled": true }
}
```

```bash
dotnet run --project src/Nethermind/Nethermind.Runner -c release -- --config ./xdc-subnet-node.json --data-dir ./subnet-node-1
```

- `FlatDb.Enabled: false` and `Init.StateDbKeyScheme: "Hash"` are not optional, and the shipped XDC configs
  set the same pair for the same reason: the Go nodes state-sync from their peers with `GetNodeData`, which
  [`SyncServer`](../Nethermind.Synchronization/SyncServer.cs) answers out of `IWorldStateManager.HashServer`.
  That is null under the flat backend, and null under the default `Current` key scheme, which resolves to
  `HalfPath`. A node left on the defaults syncs itself and produces blocks perfectly well, but serves code
  and nothing else, so a Go node pointed at it never finishes state sync. The first switch selects the
  patricia trie store, the second makes its nodes hash-keyed; `StateDbKeyScheme` applies only to a new
  database, so changing either on a node that already has state means resyncing it.
- With `FastSync`, `Sync.PivotNumber` must not be a gap block (`number % epoch == epoch - gap`): that block's
  snapshot takes its penalties from the header after it, which is above the pivot, so sync stops with an error.
- A relative `ChainSpecPath` resolves against the executable's directory, so either drop the chainspec into
  the build output's `chainspec/` folder or give an absolute path. Embedded chainspecs are probed before the
  filesystem — even for an absolute path — so give the file a name that doesn't collide with a shipped one
  (`xdc.json`, `xdc-testnet.json`, …), or the embedded copy is loaded instead. `--config` takes a path
  to a file (`./file.json`); a value that is not an existing file is looked up among the built-in configs.
- `Mining.Enabled` gates both block production and the signer — without it the node follows the chain but
  never proposes or votes. The signing key is `KeyStore.BlockAuthorAccount` from the keystore; startup fails
  if that key cannot be loaded. When the account is unset, the node key is used, which
  `KeyStore.TestNodeKey` overrides with a plaintext key (dev only; it doubles as the
  node's enode key). Its address has to be in the committee for the node's blocks and votes to count.
- Per node: `Network.Bootnodes` (running a dedicated bootnode and leaving the chainspec's `nodes` array empty
  keeps the chain description free of deployment detail — `Network.StaticPeers` works instead when there is no
  bootnode), `Network.P2PPort` and `Network.DiscoveryPort` (keep the two equal), `Network.ExternalIp` set to
  the address peers should dial, `KeyStore.TestNodeKey`, `--data-dir`, and the `JsonRpc` settings.
  `JsonRpc.EnabledModules` replaces the default list rather than adding to it, so name `Xdc` for the
  `XDPoS_*` methods *and* everything else the node should still serve — `Net` for `net_peerCount`, for
  instance.
- Sanity checks once it runs: `net_peerCount` should see the other nodes, `XDPoS_getMasternodesByNumber`
  should list the committee, and `XDPoS_getV2BlockByNumber` should show rounds advancing and blocks being
  committed.

---

## Testing

Tests live in `Nethermind.Xdc.Test`. Run the whole suite or a single test with:

```bash
dotnet test --project src/Nethermind/Nethermind.Xdc.Test/Nethermind.Xdc.Test.csproj -c release
```

Areas worth covering when changing this module:

- **Consensus logic** — leader selection at epoch boundaries, voting-rule rejection cases, QC/TC threshold
  arithmetic, 3-chain commit and its round-continuity guards.
- **Fork choice** — dead-fork rejection against the committed block, equal-TD tie-breaks.
- **Epoch machinery** — snapshot gap arithmetic, epoch lookups across the V1/V2 boundary, snapshot recovery
  during state sync.
- **Penalties and rewards** — both sides of `TIPUpgradePenalty` / `TIPUpgradeReward`, signing-transaction
  counting across `MergeSignRange`.
- **Execution** — special-transaction gas and nonce handling, TRC21 fee redirection, blacklist enforcement.
- **Serialization** — header, certificate, vote, timeout and snapshot RLP round-trips against reference
  vectors.

---

## References

- XDPoS 2.0 — [XDPoSChain reference client](https://github.com/XinFinOrg/XDPoSChain)
- HotStuff: BFT Consensus with Linearity and Responsiveness — Yin et al., PODC '19
- Practical Byzantine Fault Tolerance — Castro & Liskov, OSDI '99
