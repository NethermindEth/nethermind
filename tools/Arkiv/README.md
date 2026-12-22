# Arkiv (GolemDB) for Nethermind

Runs Nethermind as an execution node of an [Arkiv](https://docs.arkiv.network) database chain — **Rabdi**
(chain id 7794095) and the other GolemDB networks published in
[db-chain-networks](https://github.com/Arkiv-Network/db-chain-networks) — following the chain from genesis with
Lighthouse, archive mode, and the `arkiv_*` RPC namespace.

The plugin hooks into Nethermind through existing services (it decorates the Engine API's forkchoice-update handler,
its advertised capabilities, its witness methods and its SSZ-REST endpoints, the testing namespace and the full-state
finder, from its own project). Outside its own projects it adds only its registration, the Rabdi chain spec and presets,
cases for those presets in the Runner's tests, CI jobs for the plugin's tests, and one condition in `ResultWrapper`: a
JSON-RPC error marked as the request's fault is not answered with HTTP 503.

In the testing namespace, `testing_buildBlockV1` builds from the pool (a null transaction list). An explicit list is
refused (error `-32000`), since every Arkiv block starts with the protocol's own transaction, and so is
`testing_commitBlockV1` (error `-32601`), since the store follows a block only when it is imported.

It is off unless `Arkiv.Enabled` is set (`--config rabdi` sets it).

- [Architecture](docs/architecture.md) — what Rabdi is, where the plugin plugs in, the storage model.
- [Compatibility](docs/compatibility.md) — the differences from `arkiv-reth`, the reference client, each marked as
  measured, read from its source, expected or not compared.
- [Sync and validation report](docs/sync-report.md) — the full archive sync from genesis and its checks.
- [Benchmark](docs/benchmark.md) — method, tooling and results against `arkiv-reth` v1.0.0: a full-chain series and
  shorter early-block runs, measured on earlier builds of this plugin.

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

That is the host's build, for a build or publish without a runtime identifier. A publish for `-r linux-x64` or
`-r linux-arm64` takes the library built for that runtime's Cargo target instead, from
`target/x86_64-unknown-linux-gnu/release` or `target/aarch64-unknown-linux-gnu/release`, and with
`-p:BuildArkivNative=true` cargo builds it with `--target`. For the other architecture that needs the Rust target and a
cross C toolchain and linker, set through cargo's and the `cc` crate's environment variables. Other runtimes get no
library, and refuse `-p:BuildArkivNative=true`.

`-p:ArkivNativeLibrary=<file>` packages that file instead of the one the build would choose (with
`-p:BuildArkivNative=true` too, after cargo has run), as it is: its architecture is not checked. It is therefore
accepted only for a build or publish without a runtime identifier, and one with `-r` refuses it: without the property,
such a build takes its library from its Cargo target directory as above.

The plugin and its library must come from the same source. Before it opens the store, the node checks the library's
ABI version and refuses to start when it differs, or when the library predates the check; the message names the
library, the version found and the one needed. Only the ABI version is checked: a library of the same version built
from other source is not detected. Rebuild `src/native/arkiv-ffi` from this checkout (for example with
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
peers (each is posted again until Lighthouse's API takes it, every `REGISTER_DELAY` seconds, 5, up to
`REGISTER_ATTEMPTS` times, 120; `cl.log` says whether all were registered or which were given up on), and syncs from
genesis: every block is executed, nothing is restored from a snapshot. It writes the start time to
`DATA_DIR/started.txt` at the first start; `tools/Arkiv/tools/sync_monitor.sh DATA_DIR [INTERVAL]` appends a
timestamped sample of the node to `DATA_DIR/monitor.csv` every INTERVAL seconds (30 when omitted or empty; a supplied
interval is a decimal such as 0.5, .5 or 1.) until stopped (it stops with an error if a sample cannot be written),
and `python3 tools/Arkiv/tools/sync_report.py DATA_DIR` summarises the sync from both files, with the head reached at
the first sample in which Lighthouse reports distance 0, not syncing and not optimistic (the execution height at that
point is null if Nethermind did not answer in that sample).

## Configuration (`Arkiv.*`)

| Key | Default | |
| --- | --- | --- |
| `Enabled` | `false` | Turns the plugin on. |
| `GenesisFile` | `Init.ChainSpecPath` | The network's execution genesis (with `config.arkiv.golemdb`). Block 0 is built from it. Nethermind reads the same file as its chain spec; the plugin adds Arkiv's base-fee floor (the genesis base fee) to it. |
| `StoreDirectory` | `<db>/arkiv_golemdb` | The folder of the GolemDB store: the store itself in `store` (`<store>` below), and beside it its copies in `<store>.checkpoints` and `<store>.served` and the directories a restore or a state-sync install swaps it with. The node renames only what is inside this folder, so it can be a volume's mount point or a symbolic link. `<db>` is `Init.BaseDbPath` resolved as Nethermind resolves its databases: a relative path from Nethermind's directory, one starting with `./` or `../` from the working directory. |
| `NativeLibrary` | beside the plugin, then the application's base directory, then beside the executable, then the loader's search | Path of `libarkiv_ffi.so`, built from the same source as the plugin. A set path is the only file loaded: a relative one, a bare file name included, names the file under the working directory at startup and is not searched for by name; one with no file there is refused at startup, and one that does not load fails the start with the loader's reason. When it is unset, the first of the three directories that holds a file of that name is used, whether or not it loads (one that does not fails the start with the loader's reason, and the next directory is not tried), and only when none does, the loader's search by name (`LD_LIBRARY_PATH`, the ld cache, the system directories). A single-file release can extract the plugin elsewhere, as its bundle says: the first two are then that directory, and the third is beside the `nethermind` executable. The first configuration that succeeds selects the library for the plugin assembly as loaded (a copy of the plugin loaded in another load context selects its own). Startup refuses a library of another ABI version, or one without a version, wherever it was found, and checks nothing else: use one built from the same source as the plugin. |
| `EntityHistory` | `true` | Keep every entity after every block for past entity reads. If disabled, past entity lookups return `-32006`; reads at the recorded head stay available under the conditions below (the canonical head or its held parent, nothing applied but not yet recorded). The first block imported while it is off, and every later block, stay unknown after it is turned back on (see [Prototype limits](#prototype-limits)). |
| `CheckpointInterval` | `0` | Copy the GolemDB store every N blocks, so that a reorg below its head can replay from a copy on the new branch (see [Prototype limits](#prototype-limits)). Both Rabdi configs set 50 000. The copy is made in the background and named after the block the store holds when it is complete, which can be a few blocks later; a block that is due one while the last is still being made gets none. Disk: two copies are kept under `<store>.checkpoints`, the new one and the newest one below it, and a third exists while the next one is made or a restore stages one beside the live store. Plan three store sizes besides the live store. |
| `HoldHeadBlock` | `true` | Commit a block once a block builds on it, or this node builds on it. Imported competing blocks at the tip execute over the same parent and avoid a store restore ([arkiv#287](https://github.com/Arkiv-Network/arkiv/issues/287) stalls arkiv-reth there). While the held block is the canonical head, the `arkiv_*` state reads that name no block answer at its committed parent, and one that names the held block's number answers `-32006` until that block is committed; `arkiv_getBlockTiming` reads the canonical head's header. An `eth_call` or estimate at the exact live held tip is accepted but runs over that committed parent until the next block arrives. With `false`, each block is committed while it is imported, and until forkchoice makes it the canonical head the `arkiv_*` state reads answer `-32006` (see [Reads at the head](docs/compatibility.md#reads-at-the-head)). |
| `ServeState` | `false` | Serve the state of a recent block to peers that [join by state sync](#joining-by-state-sync) (`arkiv/1`). A request that the newest state file cannot answer has a new one made in the background, at most one per ten minutes whatever peers ask, and only while the head is past genesis; the peer asks again. A file is offered while its block is on the chain the node follows. Disk: the two newest files stay under `<store>.served`, and making one needs room for a copy of the store's data file and the new file beside them. A start removes what an earlier run served. |
| `StateSync` | `false` | [Join by state sync](#joining-by-state-sync): a node whose store is at genesis takes the state of a recent block from a peer and checks it against that block's header, instead of executing every block. Turns `Sync.FastSync` and `Sync.SnapSync` on; those two without it are refused at startup. Needs `Arkiv.EntityHistory=false`. |
| `MaxStateSyncBytes` | `68719476736` (64 GiB) | The largest state file the node takes from a peer. |

A start refuses a missing store (no `mdbx.dat` in `<store>`) while the `arkiv` database records progress or a restore's
directories remain, and a store past genesis beside an `arkiv` database that holds nothing: restore the two together, or
remove both so that the store is made again from genesis.

Before the node copies its store, for a checkpoint or a state file, it checks that the drive reports enough free space,
and makes no copy otherwise. The check reserves nothing. A copy that fails is logged and removed, and block import goes
on.

Two Rabdi configurations, both with `FlatDb.Enabled=false` (the plugin needs the patricia backend) and the watchers as
static peers:

| `--config` | Sync | History |
| --- | --- | --- |
| `rabdi` | sync from genesis, then follows the head; in-memory pruning (`Pruning.Mode=Memory`) | entities at the head only (`EntityHistory=false`); accounts as far back as pruning keeps them |
| `rabdi_archive` | every block from genesis | everything: accounts at every block (`Pruning.Mode=None`), every entity after every block (`EntityHistory`), the full transaction index |

Full pruning cannot run on an Arkiv node: the full pruner walks the account trie from the header's state root, which on
Arkiv is GolemDB's root, not the local account trie's. An Arkiv node therefore refuses to start with `Pruning.Mode`
`Full` or `Hybrid`, Nethermind's default when the mode is not set. `rabdi` sets `Memory` and `rabdi_archive` keeps
`None`; a configuration of your own needs one of the two.

`Merge.SimulateBlockProduction=true` is refused at startup as well, with exit code 103: a stress-testing setting under
which a forkchoice update without payload attributes can start building a payload once the stock handler has not already
answered it (syncing, invalid, or a head that is a canonical ancestor of the finalized block), the update Arkiv applies
before it refuses attributes that carry withdrawals included. It is off by default, and neither Rabdi preset sets it.
Like the pruning mode, it is checked as the node is composed, before the synchronizer chooses its feeds.

The `arkiv_*` state methods (every one except `arkiv_getBlockTiming`, which reads the canonical head's header) answer,
for valid parameters, only while the head the `arkiv` database records is the canonical head or, with `HoldHeadBlock`,
the canonical head's parent: while forkchoice names another block, or while the store may have applied a block the
`arkiv` database has not recorded yet (until the recovery that the next import, build or start runs resolves it), they
return `-32006`. The check compares the recorded head, not the store's
files: a store chosen with `Arkiv.StoreDirectory` that holds another block passes it. `arkiv_getEntity` and
`arkiv_debugEntityExists` answer at the recorded head, and at a past block they answer from the entity archive, and
only where the node knows it is complete from genesis up to that block: on `rabdi_archive` run from genesis. A gap in
that history leaves reads at the head available. On `rabdi`, and on any node from the first block its archive lacks,
past reads return `-32006` (see [Prototype limits](#prototype-limits)).

### Prototype limits

A native read (an `arkiv_*` state read at the head, `eth_call`, `eth_estimateGas`) takes the execution lock only while it is admitted and then runs beside block import. A read whose block the store has moved past is admitted again over the new head, and runs under the lock if that happens twice. At most 32 `arkiv_*` state reads run at once; the others wait for up to `JsonRpc.Timeout`. A running read cannot be cancelled, and whatever closes the store (a restore for a reorg, a state-sync install, a shutdown) waits for it to end, so serve public queries from a separate RPC node.

Execution witnesses are not supported. A witness proves state against the header's state root, which on Arkiv is
GolemDB's commitment, not a trie the node keeps (the local account trie's root is not in any header). An Arkiv node
answers `engine_newPayloadWithWitnessV4`, `V5` and `V6`, `debug_executionWitness` and `proof_call` with error `-32601`
and the message "Execution witnesses are not supported for Arkiv blocks: a block's state root is GolemDB's commitment,
which no account-trie witness proves"; the engine methods refuse before they touch the payload, so they import nothing.
It does not advertise those engine methods or the SSZ witness endpoints in `engine_exchangeCapabilities`, nor the SSZ
witness resources (`payloads/witness`, `payloads/{payloadId}/witness`) in the SSZ-REST `GET /engine/v1/capabilities`.
Over SSZ-REST an authenticated request to either witness endpoint, at a fork the endpoint serves, answers HTTP 404 with
the method-not-found problem and the same message, the payload witness `GET` before it looks the payload up; a request
whose fork header names a fork the endpoint does not serve gets the middleware's HTTP 400 unsupported-fork answer
first, as on any node. It captures no witness as it processes blocks. Plain `engine_newPayload` is unchanged.

`CheckpointInterval=0` stops the node from making checkpoints, so a reorg below the committed store head can recover only from usable copies already on disk; the bundled Rabdi configurations set 50,000. Operators must choose a checkpoint interval appropriate to their reorg and disk-copy budget. A restore stages a full copy of a checkpoint beside the live store and keeps the old store as a backup during the swap. Both sit beside the store directory and are swapped in by renaming, so the staging copy takes space on the filesystem of the store directory's parent, and the store directory itself can be neither a mount point nor a symbolic link (a start refuses both, see [Configuration](#configuration-arkiv)). Reserve temporary disk in addition to the checkpoint copies.
A checkpoint, and the copy a state file is made from, are taken in two passes: the first copies the store's files while blocks are imported, the second reads them again under the execution lock and rewrites only the parts that changed. Block import waits for the second pass, so for as long as it takes to read the store once.

A restore runs under the execution lock. A `.restore-backup` an earlier swap could not remove refuses it once the copies on the new branch's ancestry are found, before any of them is sized, staged, opened or swapped in (see [the steps of a swap](docs/architecture.md#when-the-process-stops-part-way)). A restore takes the newest usable checkpoint on the new branch's ancestry: it skips one too large for the reported free space (reserving nothing), or one that cannot be read or does not validate, for the next older one. It stops when it cannot write its own staging copy, or when a failed staging copy cannot be removed (removal is attempted and a failure logged). It also stops when opening the staged copy fails for a reason other than invalid data and a 64 KiB test file then cannot be created, written and flushed in a staged directory, or the staging cannot be listed (the open creates the store's lock files there); its error names the step that failed with that step's error, and keeps the open's error as its cause. That check is evidence about its own step only, and the native open reports no OS error: a local failure of the open that leaves the directories writable, such as descriptor pressure, is still taken as the copy's, and the next older copy is tried (once every copy was tried this way, the import fails, and the same import succeeds once the pressure ends). It copies the checkpoint into staging; on Unix each file asks for its source's read, write and execute bits and each directory for its source's plus its owner's, the process umask can narrow either, and special bits are not copied. It then repairs the entity archive in one pass over the whole `arkiv` database and publishes the restored head; with `EntityHistory` on, that write holds in memory the entity snapshots of the blocks from the common ancestor of the old and the new branch up to the head of the copy restored, with the repair writes the pass finds. Then it replays the new branch from the copy's head to the new block's parent. These are two ranges: the pass grows with the database, the held snapshots with the distance from the common ancestor to the copy's head, and the replay with the distance from the copy's head to the new block's parent. `CheckpointInterval` only schedules copies: when later copies failed (for space, say) or are unusable, the copy restored is older than the interval suggests, and changing the interval does not shorten a replay from the copies already on disk. A longer interval means longer replays from the newest copy.

Validating a side-branch payload whose parent is below the committed GolemDB head restores a checkpoint on that ancestry and replays forward before validation, because the pinned store cannot open a writable branch from an older commit. This happens even if the side branch is never selected, and the store is then on that branch: the next block of the canonical branch restores a checkpoint and replays again when the two branches part below the store's then committed head. Each replay starts at the restored copy's block, so its length depends on how far behind the head that copy is and has no fixed bound. Without a copy on the needed ancestry the block fails with "no store copy lies on the new branch"; when copies exist but none can be used, it fails with the error of the last copy that could not be read, prepared or validated (even when older copies were then skipped for space), or, when every copy was skipped for space, with the space the smallest needs. GolemDB cannot rewind, so following that branch needs the Arkiv store resynced from a known-good copy or from genesis.

With `HoldHeadBlock=true`, local payload construction commits the held parent before building, even if the payload is discarded. A later competing tip at that same height can require checkpoint restore and replay. Without a checkpoint on that ancestry, GolemDB cannot rewind. Resync the Arkiv store from a known-good copy or start again from genesis.

Historical entity gaps are deliberate. With each committed head the node records the first block from which its entity
history is unknown: the first block imported with `EntityHistory=false`, the first block a state-sync install skipped
(block 1 on a new node), the first block a checkpoint replay found no cached result for, or block 1 when the store is
past genesis but the `arkiv` database records no head past it. Past `arkiv_getEntity` and `arkiv_debugEntityExists`
calls at that block or later return `-32006`; the gap alone leaves reads at the recorded head available. Turning
`EntityHistory` back on and importing later blocks do not reconstruct that unknown past. A canonical checkpoint restore
followed by replay from a fully known prefix can clear the gap when all replay results are available. For complete
history, use a fresh genesis archive or a matching backup of both the native store and managed archive. A raw native
store copy cannot seed managed entity history. The node logs the block once, when it first becomes unknown or moves
earlier, with these ways to regain complete history: at Info for a block imported, or a restore or install made, with
`EntityHistory=false`, and at Warn otherwise.

### Joining by state sync

A new node can take the state of a recent block from any peer that runs this plugin with `Arkiv.ServeState=true`, instead
of executing the chain from genesis:

```sh
nethermind --config rabdi --Arkiv.StateSync=true
```

No peer has to be trusted. A header's state root commits to every cell of GolemDB's state, and everything else in a
GolemDB store follows from the cells. So only the cells travel, in one file; the node builds a store from them with
GolemDB's own code, beside its own, and compares the root it computes with the one in that block's header, which it has
from the chain its consensus client follows. A peer whose file leads to another root is not asked again for an hour, and
the next one is.

The steps, each logged at Info:

1. The node fetches headers, as any fast-syncing node, and asks its `arkiv/1` peers for a state past the sync pivot.
2. It takes an offer whose block is on the chain it follows, whose file is at most `Arkiv.MaxStateSyncBytes`, and which
   fits on the drive together with the store built from it. It downloads the file to `<store>.incoming`.
3. It builds the store and computes its state root, then builds its local account trie from the state's accounts.
4. It puts the store in place of its genesis store and executes the blocks after it.

A node stopped before step 4 is done starts again at genesis; one stopped after it goes on from the installed block
([the steps](docs/architecture.md#when-the-process-stops-part-way)). The switch can stay on.

- **Only a new node state-syncs.** The switch is refused on a node that has executed blocks from genesis: turn it off, or
  remove the node's databases, the store included, to join again.
- **No history before the installed block.** The node has no entity history (`Arkiv.EntityHistory` is refused with the
  switch, and past entity reads answer `-32006`), and system-contract storage written before that block is not there. For
  history, sync from genesis (`--config rabdi_archive`).
- **Finding a peer.** arkiv-reth does not speak `arkiv/1`, and Rabdi's nodes run without discovery. Until Nethermind nodes
  are among the network's published enodes, add one with `--Network.StaticPeers`; without one the node waits and says so.

## Tests

```sh
dotnet test --project src/Nethermind/Nethermind.Arkiv.Test -c Release -p:BuildArkivNative=true
(cd src/native/arkiv-ffi && cargo test --release)
```

The C# suite executes Rabdi blocks 1–700 over a GolemDB store on disk and checks each block's state root, receipts
root and gas used against its header, and the sender and recipient of block 409's transfer against the store (the
block reports both with the store's values); on a development genesis, it checks that the account trie holds every
account one produced block reports. It also covers restart, store-behind, reorg, entity-history, store-copy,
transaction-processor and RPC-argument behaviour, rebuilds all 700 purge transactions to their hashes from the keys
each one named, and joins a fresh node by state sync from what another one serves. It also runs a
node composed as the Runner composes it over the Engine API, for block production, import and the cases in
[Block admission](docs/compatibility.md#block-admission), and checks that a native library of another ABI version is
refused. The native suite checks the live genesis; that each block with user transactions reports their senders with
the store's balances and nonces; that building each of Rabdi's blocks whose purge named keys chooses those keys and
reaches the header's state root and gas used; that a store lists all its accounts; and which status each kind of
failure returns, except a state-root mismatch, which the C# suite checks.

The Runner's Rabdi smoke cases start a node on each preset. Each case expects the node to start when the plugin would
find its library, and the missing-library error otherwise. It decides that by checking that a file exists where
`Arkiv.NativeLibrary` (or the `NETHERMIND_ARKIVCONFIG_NATIVELIBRARY` variable) names it, beside the plugin, in the
application's directory or beside the executable, and else that the loader loads the name (`LD_LIBRARY_PATH`, the ld
cache, the system directories); a file found there that does not load counts as found, and the start then fails with
the loader's reason. With `ARKIV_REQUIRE_NATIVE` set, a library the plugin would not find fails the case instead, and
with `ARKIV_REQUIRE_NO_NATIVE` set, one it would find does:

```sh
dotnet build src/Nethermind/Nethermind.Runner.Test -c Release -p:BuildArkivNative=true
ARKIV_REQUIRE_NATIVE=1 src/Nethermind/artifacts/bin/Nethermind.Runner.Test/release/Nethermind.Runner.Test \
  --filter 'FullyQualifiedName~EthereumRunnerTests&FullyQualifiedName~rabdi'
```

The Arkiv workflow (`.github/workflows/arkiv-tests.yml`) runs them with the library it built: beside the plugin in the
build's own folder, then, in a copy of that folder without the library, by name and at `Arkiv.NativeLibrary`, each
required to start; and once in that copy with nothing set and `ARKIV_REQUIRE_NO_NATIVE`, where every case must give
the missing-library error. The main test workflows build no library: there `Nethermind.Arkiv.Test` skips the cases
that need it, and the Runner's Rabdi cases expect the missing-library error.

Block production against the reference client, on a devnet:

```sh
tools/Arkiv/scripts/run-devnet.sh /tmp/arkiv-devnet          # Nethermind + arkiv-reth on Arkiv's dev genesis, config from this checkout's rabdi_archive preset
(cd src/native/arkiv-ffi && cargo run --release --example devtx -- 1337 0 0 create 3)  # a signed tx for eth_sendRawTransaction
JWT=/tmp/arkiv-devnet/jwt.hex tools/Arkiv/tools/devnet_build.py 5      # build from the pool, import into both; exits 1 unless both answer VALID
```

Against the live network: `python3 tools/Arkiv/tools/differential.py --node URL --vectors samples.jsonl` (see the sync
report). It exits 1 when anything mismatched or failed (a call that failed on either side, a failed fetch of the blocks
it takes addresses from, a node error against a recorded result), or when a section it ran compared nothing;
`--no-live` drops the live section. Recorded error objects are compared as data, and a vector call whose node reply
holds no valid response, or whose recorded response is not one (a JSON-RPC 2.0 response whose id is an integer no
other entry of its sample has, with exactly one of result and error), fails. For each request, the sampler writes one
entry per reply member whose id matches that request's id (under jq equality: 4.0 matches 4), as it came, so each
recorded member is checked; a member whose id matches no request (a string, no id, or one no request has) is not
written, and a request with no matching member has no entry and is not replayed. A query vector with a valid recorded
response that the node answers -32006 below its head is skipped, as neither client keeps past query state. A node
holding its head block pairs at the committed parent; the entityNonce `eth_call`, which the node serves at its chain
head only, is then skipped. Block hashes are
used only when they are well formed (0x and 64 hex digits) and are compared in lowercase, so another spelling of the
paired block's hash is that block; only a different block hash in the node's head reply counts as another head. Every
call the tool sends needs exactly one response for its id: a JSON-RPC 2.0 response (`"jsonrpc": "2.0"`) with exactly
one of result and error, an error being an object with an integer code and a string message; anything else (no
response, two, another version, both or neither, an error of another shape) is the tool's own error for that call,
never one of its answers, and never a sign that a side moved on: only an endpoint's error object (-32006, or the
plugin's "chain head only" text) is. A head lookup that gives no block hash (an error, no block, a malformed hash, or
no answer after the tool's retries) is retried, never taken for a held block, and so is an attempt whose pairing reads
or rereads give an error or a malformed hash, or whose compared calls, the chain-head calls included, got no valid
response on either side; if no attempt gets past them, the run fails and still writes its report. For compared calls
the report names the last one left without a valid response (its side, method and request id); when a pairing read
gave an error, a malformed hash or a reference head without a block number, it names the read and quotes the last
such observation, and a block absent in every attempt leaves only the failure saying that no block was found. The
report holds at most 200 failure details, all of them counted; past that, the live section's own are kept and the
others fill the remaining places in the order found (history and discovery failures can precede the live ones, proof
failures follow them). A starting head (`eth_blockNumber` on either side) is decided by the first value that decodes,
checked once: an error, the tool's own included, or a result that is not a minimal hex quantity (`0x0`, or `0x` and a
nonzero first digit; `0x01` is not one) fails startup at once; transport errors and JSON decoder exceptions are
retried within the tool's retries and fail startup once they run out (Python's decoder takes `NaN` and `Infinity`,
so such a reply is checked, not retried). No section then runs, and the report is written. Besides the starting
heads, only the node's head lookup is retried when its transport gives up: a reference that stops answering later,
and a result of the wrong type, can still stop the tool without a report. `tools/Arkiv/tools/test_differential.py`
checks the batch validator directly and runs the whole script through a stub `curl`, and `test_record_corpus.py`
runs the corpus recorder through one (`python3 <file>` from the checkout; the stub runs need a POSIX shell, the
recorder's also jq); the Arkiv workflow runs both on both of its runners.
