# Arkiv (GolemDB) for Nethermind

Runs Nethermind as an execution node of an [Arkiv](https://docs.arkiv.network) database chain — **Rabdi**
(chain id 7794095) and the other GolemDB networks published in
[db-chain-networks](https://github.com/Arkiv-Network/db-chain-networks) — following the chain from genesis with
Lighthouse, archive mode, and the `arkiv_*` RPC namespace.

The plugin is self-contained: it changes nothing in the rest of Nethermind, and is off unless `Arkiv.Enabled` is set
(`--config rabdi` sets it).

- [Architecture](docs/architecture.md) — what Rabdi is, where the plugin plugs in, the storage model.
- [Compatibility](docs/compatibility.md) — every difference from `arkiv-reth`, the reference client.
- [Sync and validation report](docs/sync-report.md) — the full archive sync from genesis and its checks.
- [Benchmark](docs/benchmark.md) — method and tooling against `arkiv-reth` v1.0.0; only a preliminary result so far.

| Deliverable | Where |
| --- | --- |
| Plugin and its tests | `src/Nethermind/Nethermind.Arkiv`, `src/Nethermind/Nethermind.Arkiv.Test` |
| Native shim (Rust, Arkiv's executor and GolemDB) | `src/native/arkiv-ffi` |
| Network files | `src/Nethermind/Chains/rabdi.json` (Rabdi's published genesis, also the chain spec); `src/Nethermind/Nethermind.Runner/configs/rabdi.json` (genesis by default; state sync opt-in), `rabdi_archive.json` (archive, from genesis) |
| Runnable setup | `tools/Arkiv/scripts/run-rabdi.sh` (Nethermind + Lighthouse, no Docker), `run-devnet.sh` |
| Compatibility report | [docs/compatibility.md](docs/compatibility.md) |
| Sync and validation report | [docs/sync-report.md](docs/sync-report.md) |
| Architecture | [docs/architecture.md](docs/architecture.md) |
| Validation and benchmark tools | `tools/Arkiv/tools/` |

## What Rabdi is, in one paragraph

Rabdi is **not** an OP Stack chain. It is a standalone post-merge chain — Lighthouse beacon chain (64 validators,
2 s slots, Electra at genesis) over an execution layer whose client is `arkiv-reth`
([Arkiv-Network/arkiv](https://github.com/Arkiv-Network/arkiv) v1.0.0 on a reth fork). That client runs **no EVM**:
a transaction is a plain transfer, a call to the entity engine at `0x4400…0044` (`execute(Operation[])`), or a
protocol `purgeExpired` the producer adds to every block; contract creation is refused. All state — balances,
nonces, entities and their query indexes — lives in **GolemDB** ([Arkiv-Network/golemdb](https://github.com/Arkiv-Network/golemdb)),
and the header's `stateRoot` is GolemDB's commitment, not a Merkle-Patricia root. `arkiv-op-geth`/`arkiv-op-reth` are
the older OP Stack product and are not what Rabdi runs.

## Why a native library

The state root is GolemDB's Merkle commitment over its cells, records and indexes, and gas is GolemDB's metering.
Re-implementing them in C# would mean porting roughly 100k lines of Rust byte-exactly and chasing every change
upstream. Instead `src/native/arkiv-ffi` exposes a small C ABI over the **same crates** the Rabdi client is built from,
pinned to the same tags, and the C# plugin calls it per block. Nethermind keeps everything Ethereum: blocks,
transactions, receipts, devp2p, the Engine API, the RPC server, the tx pool.

## Build

Requirements: .NET 11 SDK; for the native shim Rust 1.97 (`src/native/arkiv-ffi/rust-toolchain.toml`) and libclang.

```sh
# The Runner with the Arkiv plugin and its native library (cargo runs as part of the build).
dotnet build src/Nethermind/Nethermind.Runner -c Release -p:BuildArkivNative=true
RUNNER=src/Nethermind/artifacts/bin/Nethermind.Runner/release
```

Without `-p:BuildArkivNative=true` Nethermind builds as usual, with no Rust needed, and an Arkiv node fails at start
for want of `libarkiv_ffi.so`. A library already built in `src/native/arkiv-ffi/target/release` is picked up either way.

The plugin and its library must come from the same source. Before it opens the store, the node checks the library's
ABI version and refuses to start when it differs, or when the library predates the check; the message names the
library, the version found and the one needed. Rebuild `src/native/arkiv-ffi` from this checkout (for example with
`-p:BuildArkivNative=true`), or set `Arkiv.NativeLibrary` to a library built from it.

If bindgen cannot find `stdbool.h` (libclang installed without its resource headers), point
`BINDGEN_EXTRA_CLANG_ARGS` at a compiler's include directory, e.g. `-I/usr/lib/gcc/x86_64-linux-gnu/13/include`.

## Run a Rabdi node

Lighthouse v8.3.1 is the consensus client Rabdi's watchers run. With a checkout of db-chain-networks:

```sh
NETWORK_DIR=…/db-chain-networks/networks/testnet/rabdi \
NETHERMIND=$RUNNER LIGHTHOUSE=$(which lighthouse) tools/Arkiv/scripts/run-rabdi.sh /data/rabdi
```

Lighthouse can be the release binary. Built from source on a host without cmake, LevelDB can be left out:
`cargo build --release --bin lighthouse --no-default-features --features beacon-node-redb,slasher-redb` after setting
`default = ["redb"]` in `beacon_node/store/Cargo.toml` (and `database_manager`'s default backend to
`store::config::DEFAULT_BACKEND`). On a large shared volume Nethermind's percentage-based disk guard may refuse to
start; pass thresholds that fit through `EL_EXTRA_ARGS` (e.g. `--HealthChecks.LowStorageSpaceShutdownThreshold 1`).

It dials the watchers in `p2p.yaml` (devp2p for Nethermind, libp2p for Lighthouse), registers them as trusted beacon
peers, and syncs from genesis: every block is executed, nothing is restored from a snapshot.

## Configuration (`Arkiv.*`)

| Key | Default | |
| --- | --- | --- |
| `Enabled` | `false` | Turns the plugin on. |
| `GenesisFile` | `Init.ChainSpecPath` | The network's execution genesis (with `config.arkiv.golemdb`). Block 0 is built from it. Nethermind reads the same file as its chain spec; the plugin adds Arkiv's base-fee floor (the genesis base fee) to it. |
| `StoreDirectory` | `<db>/arkiv_golemdb` | The GolemDB store. `<db>` is `Init.BaseDbPath` resolved as Nethermind resolves its databases: a relative path from Nethermind's directory, one starting with `./` or `../` from the working directory. Its copies go beside it, to `<store>.checkpoints` and `<store>.served`. |
| `NativeLibrary` | beside the plugin, or beside the application when absent | Path of `libarkiv_ffi.so`, built from the same source as the plugin: a library of another ABI version is refused at startup, wherever it was found. |
| `EntityHistory` | `true` | Keep every entity after every block for past entity reads. If disabled, past entity lookups return `-32006` and head reads remain available. The first block imported while it is off, and every later block, stay unknown after it is turned back on (see [Prototype limits](#prototype-limits)). |
| `CheckpointInterval` | `0` | Copy the GolemDB store every N blocks so a reorg below its head can replay from a copy on the new branch. Each copy pauses block import; a longer interval makes recovery slower (see [Prototype limits](#prototype-limits)). Both Rabdi configs set 50 000. |
| `HoldHeadBlock` | `true` | Commit a block once a block builds on it, or this node builds on it. Imported competing blocks at the tip execute over the same parent and avoid a store restore ([arkiv#287](https://github.com/Arkiv-Network/arkiv/issues/287) stalls arkiv-reth there). `arkiv_*` reads stay at the committed head. An `eth_call` or estimate at the exact live held tip is accepted but runs over that committed parent until the next block arrives. |
| `ServeState` | `false` | Serve a copy of the GolemDB store to peers that state-sync (`arkiv/1`). |
| `ServedCopyAge` | `64` | The fewest blocks between two attempts to make a copy to serve; a failed attempt counts like a successful one. A new one is made, at the head, when a peer needs a newer copy than the last; none starts while one runs or for a request past the head. |

Before a checkpoint or served copy starts, the node checks that the drive has free space for the store (its size
without lock files), where the drive reports it, and refuses the copy otherwise. A copy that fails part-way leaves no
`.partial` directory behind. A failed checkpoint copy is logged, and the block it followed stays committed.

Earlier versions resolved a relative `Init.BaseDbPath` against the working directory for the store alone. This matters
for a node started without `--data-dir` from a directory other than Nethermind's. If a store is found at that former
location and none at the default, the node refuses to start and names it: set `Arkiv.StoreDirectory` to that path, or
move the store (with its `.checkpoints` and `.served` siblings) to the default. If both exist, the default is used and
a warning names the other.

Two Rabdi configurations, both with `FlatDb.Enabled=false` (the plugin needs the patricia backend) and the watchers as
static peers:

| `--config` | Sync | History |
| --- | --- | --- |
| `rabdi` | sync from genesis, then follows the head; Nethermind's default pruning | entities at the head only (`EntityHistory=false`); accounts as far back as pruning keeps them |
| `rabdi_archive` | every block from genesis | everything: accounts at every block (`Pruning.Mode=None`), every entity after every block (`EntityHistory`), the full transaction index |

`arkiv_getEntity` and `arkiv_debugEntityExists` always answer at the head. At a past block they answer from the entity
archive, and only where it is complete from genesis up to that block: on `rabdi_archive` run from genesis. On `rabdi`,
and on any node from the first block its archive lacks, they return `-32006` (see [Prototype limits](#prototype-limits)).

### Prototype limits

Native RPC reads share the execution lock because a commit invalidates their native views. An expensive query can delay block import; use a separate RPC node for public queries. A safe timeout needs native query cancellation or independent snapshots and is still outstanding.

`CheckpointInterval=0` disables recovery below the committed store head; the bundled Rabdi configurations set 50,000. Operators must choose a checkpoint interval appropriate to their reorg and disk-copy budget. A restore stages a full store beside the live store and keeps the old store as a backup during the swap. Reserve temporary disk in addition to the checkpoint copy.
Creating a checkpoint copies the live MDBX and immutable files while holding the execution lock, so native writes cannot interleave and produce a mixed-state copy; the pinned store exposes no atomic backup primitive for these files. Block import therefore pauses for the whole copy every `CheckpointInterval` blocks, on the Rabdi configurations too: the slowest block of the [benchmark](docs/benchmark.md)'s full-chain run, 2.4 s, was such a copy of a store of about 4 GB.

Recovery costs more than a copy and also runs under the execution lock. A restore copies the checkpoint into staging; it then rewrites the entity archive back to the checkpoint's block in one pass over the whole `arkiv` database, with `EntityHistory` on holding the cached results of the blocks it restores in memory for one write; then it replays the new branch from the checkpoint. The pass grows with the database; the held results and the replay grow with the distance from the checkpoint, so with `CheckpointInterval`. A shorter interval means more pauses for copies; a longer one, slower recovery.

Validating a side-branch payload whose parent is below the committed GolemDB head restores a checkpoint on that ancestry and replays forward before validation, because the pinned store cannot open a writable branch from an older commit. This happens even if the side branch is never selected, and the store is then on that branch: the next block of the canonical branch restores a checkpoint and replays again. Each replay starts at the restored copy's block, so its length depends on how far behind the head that copy is and has no fixed bound. Without a copy on the needed ancestry the block fails with "no store copy lies on the new branch": GolemDB cannot rewind, so following that branch needs the Arkiv store resynced from a known-good copy or from genesis.

With `HoldHeadBlock=true`, local payload construction commits the held parent before building, even if the payload is discarded. A later competing tip at that same height can require checkpoint restore and replay. Without a checkpoint on that ancestry, GolemDB cannot rewind. Resync the Arkiv store from a known-good copy or start again from genesis.

Historical entity gaps are deliberate. With each committed head the node records the first block from which its entity
history is unknown: the first block imported with `EntityHistory=false`, the first block a state-sync install skipped
(block 1 on a new node), or the first block a checkpoint replay found no cached result for. Past `arkiv_getEntity` and
`arkiv_debugEntityExists` calls at that block or later return `-32006`; the latest state remains readable. Turning
`EntityHistory` back on and importing later blocks do not reconstruct that unknown past. A canonical checkpoint restore
followed by replay from a fully known prefix can clear the gap when all replay results are available. For complete
history, use a fresh genesis archive or a matching backup of both the native store and managed archive. A raw native
store copy cannot seed managed entity history. The node logs the block once, when it first becomes unknown or moves
earlier, with these ways to regain complete history.

Any unstamped non-genesis database, including one created by peer sync or an older local run, is treated as legacy and
fails closed from block 1: its past entity reads return `-32006` even where its history was complete. Rebuild from
genesis or restore a verified matching native store and managed archive to recover complete history.

Local account-trie roots are now indexed by block hash rather than by GolemDB root. Existing experimental plugin databases need replay or resync to rebuild historical local-root mappings.

### Joining by state sync

State sync installs GolemDB files that a peer supplies, so **enabling it trusts that peer with the node's state**:

- The plugin's native code opens and parses the downloaded files before anything is checked. The files must be safe
  to parse.
- After that open, the node checks only that the copy was made from this network's genesis, that its head commit is
  tagged with the expected block's hash and carries the GolemDB root of that block's header, and that each account
  record it lists has the expected length.
- These checks do not authenticate the records, and executing later blocks cannot either: a record no later block
  reads is never checked, and the balances and nonces that seed the local account trie are taken from the copy before
  any block runs. The records must be accurate.

State sync is therefore off by default. Enable `Arkiv.AllowUnverifiedStateSync=true` only for peers you trust this
far, and list their authenticated public keys in `Init.TrustedNodesPath`: the node downloads only from peers whose
keys are listed (a static peer or a matching IP alone is not trusted). Otherwise the plugin disables fast/snap sync and
executes from genesis. Serving a copy also requires `Arkiv.ServeState=true`. `Arkiv.MaxStateSyncBytes` bounds the
total accepted manifest size (64 GiB by default), and downloads require enough free disk space.

With trusted peers, `--config rabdi --Arkiv.AllowUnverifiedStateSync=true --Sync.FastSync=true --Sync.SnapSync=true --Init.TrustedNodesPath=/path/to/trusted-nodes.json` fetches headers, and in place of snap's state phase fetches a
GolemDB store copy from a trusted peer running this plugin, over the `arkiv/1` devp2p capability. It makes the checks
above and builds its local account trie from the store's accounts. Then it executes blocks from there on, as after any
state sync. The node has no entity history for the blocks it did not execute (from block 1 on a new node), so past
entity lookups at those blocks and later ones return `-32006`; later imports do not fill it (see
[Prototype limits](#prototype-limits)). arkiv-reth
watchers do not speak `arkiv/1`, so at least one peer must run Nethermind with this plugin; a synced node serves only when `Arkiv.ServeState=true`, and the node uses whichever of its trusted peers does.

Finding such a peer: Rabdi's own nodes run with discovery off and are reached through the enodes the network publishes
(the configs' static peers), so there is no discovery network to find a Nethermind node through yet. Until Nethermind
nodes for Rabdi are published (as bootnodes or static peers), add one with `--Network.StaticPeers` and add its authenticated
enode to `--Init.TrustedNodesPath`; without both the node
waits and says so, and `--config rabdi_archive` syncs from genesis instead.

## Tests

```sh
dotnet test --project src/Nethermind/Nethermind.Arkiv.Test -c Release -p:BuildArkivNative=true
(cd src/native/arkiv-ffi && cargo test --release)
```

The C# suite executes Rabdi blocks 1–700 over a GolemDB store on disk and checks every state root, receipts
root, gas figure and mirrored account against the headers and the store, plus restart, store-behind, reorg,
entity-history, store-copy, transaction-processor and RPC-argument behaviour, and rebuilds all 700 purge transactions to their
hashes, and serves a store copy that a fresh node installs only at its own block (state sync). It also runs a node
composed as the Runner composes it over the Engine API, for block production, import and the cases in
[Block admission](docs/compatibility.md#block-admission), and checks that a native library of another ABI version is
refused. The native suite checks the live genesis, that a block reports every account it wrote, and that
building Rabdi's blocks chooses the same purge keys and reaches the same state roots, that a store lists all its
accounts, and which status each kind of failure returns.

Block production against the reference client, on a devnet:

```sh
tools/Arkiv/scripts/run-devnet.sh /tmp/arkiv-devnet          # Nethermind + arkiv-reth on Arkiv's dev genesis (see the script)
(cd src/native/arkiv-ffi && cargo run --release --example devtx -- 1337 0 0 create 3)  # a signed tx for eth_sendRawTransaction
JWT=/tmp/arkiv-devnet/jwt.hex tools/Arkiv/tools/devnet_build.py 5      # build from the pool, import into both
```

Against the live network: `tools/Arkiv/tools/differential.py --node URL --vectors samples.jsonl` (see the sync report).
