# Arkiv (GolemDB) for Nethermind

Runs Nethermind as an execution node of an [Arkiv](https://docs.arkiv.network) database chain — **Rabdi**
(chain id 7794095) and the other GolemDB networks published in
[db-chain-networks](https://github.com/Arkiv-Network/db-chain-networks) — following the chain from genesis with
Lighthouse, archive mode, and the `arkiv_*` RPC namespace.

The plugin hooks into Nethermind through existing services (it decorates the Engine API's forkchoice-update handler,
its advertised capabilities, its witness methods and its SSZ-REST endpoints, and the full-state finder, from its own
project). Outside its own projects it adds its registration, the Rabdi chain spec and presets, and these changes:

- `BlockValidator` gains an overridable per-transaction step; the stock validator passes it the same arguments as
  before, so its behaviour is unchanged.
- `BlockToProduce` carries two optional properties, `MandatoryPrefix` and `Settle`, which a stock producer leaves unset.
- Both testing methods of the Merge plugin (`testing_buildBlockV1`, `testing_commitBlockV1`) compare an explicit
  transaction list with the built block transaction by transaction, so a stock node now also refuses a list of the
  right length that carries another transaction. To a producer that asks for it (Arkiv's does), they report once
  whether the block was kept, also when processing or the commit fails: after a commit that threw, as the chain has
  the block by then, or as kept when the chain cannot tell. The commit's own error still reaches the caller.
- The Runner's tests gain cases for the Rabdi presets, and CI gains jobs for the plugin's tests.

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
| `StoreDirectory` | `<db>/arkiv_golemdb` | The GolemDB store (`<db>/arkiv/golemdb` while an early build's store is there: its data file `mdbx.dat`, or a restore's `.restore-staging` or `.restore-backup` directory beside it). `<db>` is `Init.BaseDbPath` resolved as Nethermind resolves its databases: a relative path from Nethermind's directory, one starting with `./` or `../` from the working directory. Its copies go beside it, to `<store>.checkpoints` and `<store>.served`. It must be a plain directory, not a symbolic link or a mount point (a swap renames it beside itself), and hold the store or nothing; a start refuses it otherwise (see below the table). To keep the store on its own volume, mount the volume at the parent directory, or point this inside the volume. |
| `NativeLibrary` | beside the plugin, then the application's base directory, then beside the executable, then the loader's search | Path of `libarkiv_ffi.so`, built from the same source as the plugin. A set path is the only file loaded: a relative one, a bare file name included, names the file under the working directory at startup and is not searched for by name; one with no file there is refused at startup, and one that does not load fails the start with the loader's reason. When it is unset, the first of the three directories that holds a file of that name is used, whether or not it loads (one that does not fails the start with the loader's reason, and the next directory is not tried), and only when none does, the loader's search by name (`LD_LIBRARY_PATH`, the ld cache, the system directories). A single-file release can extract the plugin elsewhere, as its bundle says: the first two are then that directory, and the third is beside the `nethermind` executable. The first configuration that succeeds selects the library for the plugin assembly as loaded (a copy of the plugin loaded in another load context selects its own). Startup refuses a library of another ABI version, or one without a version, wherever it was found, and checks nothing else: use one built from the same source as the plugin. |
| `EntityHistory` | `true` | Keep every entity after every block for past entity reads. If disabled, past entity lookups return `-32006`; reads at the recorded head stay available under the conditions below (the canonical head or its held parent, nothing applied but not yet recorded). The first block imported while it is off, and every later block, stay unknown after it is turned back on (see [Prototype limits](#prototype-limits)). |
| `CheckpointInterval` | `0` | Copy the GolemDB store every N blocks so a reorg below its head can replay from a copy on the new branch. Each copy pauses block import; the interval schedules copies, while a restore's replay runs from the copy it could use (see [Prototype limits](#prototype-limits)). Both Rabdi configs set 50 000. A copy holds the store's last durable commit, which after blocks that changed nothing is an earlier block's with the same state root; a restore validates it as such. Disk: two finished copies are kept under `<store>.checkpoints`, the new one and the newest one below it (of several at that height, one per branch, the one on the new copy's ancestry, else the one with the greatest name); a third, unfinished, exists while the next one is made (also when it replaces a copy of the same name, which stays until the new one is complete), or a restore stages one beside the live store. A stop after a new copy took its name and before the older ones were removed leaves a third finished copy, through restarts, until the next copy removes it before its space check. Plan three store sizes besides the live store. |
| `HoldHeadBlock` | `true` | Commit a block once a block builds on it, or this node builds on it. Imported competing blocks at the tip execute over the same parent and avoid a store restore ([arkiv#287](https://github.com/Arkiv-Network/arkiv/issues/287) stalls arkiv-reth there). While the held block is the canonical head, the `arkiv_*` state reads that name no block answer at its committed parent, and one that names the held block's number answers `-32006` until that block is committed; `arkiv_getBlockTiming` reads the canonical head's header. An `eth_call` or estimate at the exact live held tip is accepted but runs over that committed parent until the next block arrives. With `false`, each block is committed while it is imported, and until forkchoice makes it the canonical head the `arkiv_*` state reads answer `-32006` (see [Reads at the head](docs/compatibility.md#reads-at-the-head)). |
| `ServeState` | `false` | Serve a copy of the GolemDB store to peers that state-sync (`arkiv/1`). Any peer that negotiated `arkiv/1`, trusted or not, can ask for a copy and download it: at most one copy is started per `ServedCopyAge` blocks, and one at a time. Making a copy holds the execution lock for the whole copy, as a checkpoint does (see [Prototype limits](#prototype-limits)), so block import and the RPC reads served by the store wait for it, and a shutdown waits for a copy in progress. A copy is made only if, as it starts, the head the `arkiv` database records is the canonical head (or, with `HoldHeadBlock`, its parent), no block the store may have applied is unrecorded, and the block the store's files hold is at or past the one the peer asked for, on the chain the node follows and at its header's state root. That block is the recorded head, or, after blocks that changed nothing (the store commits nothing for them), an earlier one; when the checks fail, none is made at that head, and one can be once they pass and `ServedCopyAge` allows it (another block, a forkchoice change, a returned header, or a restart that realigns the recorded head). The copy is named after that block (`<12-digit height>-<block hash>`) and gets a label file once it was opened and shown to hold that block; a labelled copy already there under that name, with its directory, is published again instead of made again. Each publication writes the copy's label with the block hash and the number of that publication, in full under `<copy>.label.partial`, and renames it over the old label, so a stop leaves the old label or the new one. A forkchoice change while a copy is made neither stops nor relabels it, and it is offered only while its block stays on the chain the node follows. Two copies are kept: the one published last and, of the others, the one published most recently, which after a reorg can be of a higher block. A request is offered the one published last if it is at or past the block it asks for and on that chain, else the other if that one is, or none. The first serving request after a start finds the labelled copies on disk and keeps the two published last by the numbers in their labels, whatever their heights, in that order; it removes older labelled ones (a stop between a new copy's label and the rotation leaves three), unlabelled and unfinished ones, the labels of missing copies, and new labels a stop left beside the old ones. A label without a number (one an earlier version wrote) counts as published before every numbered one, by name among such labels; while one is there, the start removes no labelled copy, and the next copy attempt removes the extra ones as it starts, before its checks, whether or not it then makes a copy. Before each copy attempt, the labels of missing copies (but the two kept copies') and new labels a stop left are removed too. A copy or label that cannot be removed is logged as a warning, the copies kept are still offered, and its removal is tried again before the next copy. Only names of that form, and the labels of finished copies, are touched, so other entries under `<store>.served` stay; a copy at block 10^12 or above would get a longer name, which a start, that cleanup and the rotation do not recognize (the node can still offer such a copy it made until it restarts). Disk: the two copies published last are kept (the earlier one for peers still fetching it) and a new one is made beside them, so plan three store sizes under `<store>.served`. With `ServeState=false`, the node removes the copies it made there, finished or not, with their labels, when it starts. |
| `ServedCopyAge` | `64` | The fewest blocks between two attempts to make a copy to serve. An attempt counts at the head it was queued at. One that the head checks (see `ServeState`) admit then counts at the block it copied or tried to copy instead, whether it succeeded or failed, even when a reorg took that block below the queued head; a free-space refusal counts there too: it copies no store data, though preparing the target can already have removed an unfinished copy under its name and created `<store>.served`. One refused because the recorded head is neither the canonical head nor the parent of a held one counts nothing: the count before it stays, the same recorded head and canonical tip are not checked again, and once either has moved the next request can start one, if the other conditions here allow it. Any other refusal by the head checks keeps the queued head. A new one is made, at the head, when a peer needs a newer copy than the last; none starts while one runs or for a request past the head, and none is made if a reorg has taken the head below the request by the time it runs. After a restart the count starts from the copy published last, by the numbers in the labels, which after a reorg can be the lower of the two kept. |
| `AllowUnverifiedStateSync` | `false` | Allow state sync from GolemDB store copies that peers supply, whose records are not verified against the state root: the plugin's native code parses the downloaded files before the node's checks, and only the copy's head commit is checked, so this trusts the supplying peers with the node's state (see [Joining by state sync](#joining-by-state-sync)). The node downloads only from peers whose authenticated public keys are listed in `Init.TrustedNodesPath`. With it off, `Sync.FastSync` or `Sync.SnapSync` on is refused at startup (exit code 103) and the chain syncs from genesis; with it on and both on, the node waits for a trusted peer that serves a copy. An install published before the node stopped is settled when state sync runs again, which needs this and `Sync.FastSync` still on. `arkiv/1` is advertised only while this or `ServeState` is on. |
| `MaxStateSyncBytes` | `68719476736` (64 GiB) | The largest total size of the files a peer's state-sync manifest lists that the node accepts. With `AllowUnverifiedStateSync` on it must be positive: 0 or less admits no copy and is refused at startup (exit code 107). |

A restore and a state-sync install swap the store by renaming the store directory to `<store>.restore-backup` beside it
and `<store>.restore-staging` into its place, so a start refuses, before it opens or changes anything, a store
directory that cannot be swapped that way:

- a symbolic link, which the rename would move, leaving the store off the disk the link points to: set
  `Arkiv.StoreDirectory` to a directory that is not a link, such as the link's target;
- a directory a filesystem is mounted at, which refuses the rename, so every restore and install would fail: mount the
  volume at the parent directory instead, or set `Arkiv.StoreDirectory` to a directory inside the volume and move the
  store's files there. The node finds mount points in `/proc/self/mountinfo`, for the store's path with each link
  along it followed as the filesystem follows it, links inside a link's target included, so on Linux; where that file
  cannot be read, only links are refused, and a mount point fails at its first swap. After forty links, the rest of the
  path is taken as it is; a loop, or an acyclic chain longer than the filesystem's limit, is refused by the filesystem
  when the store is opened.

Then, after the start has recovered any earlier restore (which may already have removed that restore's staging
directory beside the store), it refuses a store directory that holds other entries but no store data file
(`mdbx.dat`), such as a new volume's `lost+found`, rather than create a store among them (and, when the `arkiv`
database records progress, reset it to genesis), and leaves the entries as they are: restore the store's files there,
or set `Arkiv.StoreDirectory` to the directory that holds them; an empty directory is an option only while the `arkiv`
database records no progress, since with progress a missing store is refused too. And it refuses a store past genesis
beside an `arkiv` database that holds nothing at all, as when the node's databases were removed to sync again and the
store was kept, since no import could bring that store back to block 1; it opens that store only to read its head, and
closes it again: restore the `arkiv` database kept with the store, or remove the store directory with the databases so
that the store is made again from genesis. These checks create no store and write no block data. The start's recovery
of an earlier restore comes in two phases around these checks: a pending restore is undone before them (its backup put
back in the store's place, its staging removed, its journal cleared in the `arkiv` database); a published one keeps its
journal and its backup through them, and once the store opens at the head the `arkiv` database records, the node tries
to remove the backup and clears the journal, also when the removal fails: a Warn names the backup, which then refuses
every later restore and install until it is removed. A reopen after a failed swap runs the same recovery and the same
checks, in the same order. A start or reopen that finds a genesis store checks the last install's record before it
takes the head back to genesis, so one that fails there leaves the head and the entity history as they were. The
rewind then writes the head, the removal of the entity history above genesis and the history-tracking stamp in one
batch, after every read it needs. A read that fails writes none of them, and on RocksDB, whose batch is applied only
when it completes, neither does a write that fails; a database whose batch writes each change at once can keep part of
the rewind. A later step of the open that fails leaves the whole rewind written, with its stamp. Recovery that
completed before the check (of a restore's journal, of an unrecorded adoption) keeps its effects.

Before a checkpoint or served copy copies any store data, the node checks that the drive has free space for the store
(its size without lock files), where the drive reports it, and refuses the copy otherwise; preparing the copy, which
removes an unfinished copy left under its name and creates the copies' directory, comes first. The check reserves
nothing: a copy that passes it can still run out of space. A restore checks each checkpoint it
would stage the same way and skips one that does not fit (see [Prototype limits](#prototype-limits)). When a copy fails
part-way the node removes its unfinished directory, and logs a warning naming it if that fails. A failed checkpoint
copy is logged, and the block it followed stays committed.

Earlier versions resolved a relative `Init.BaseDbPath` against the working directory for the store alone. This matters
for a node started without `--data-dir` from a directory other than Nethermind's, with `Arkiv.StoreDirectory` unset.
The node then looks at both default layouts under that former base, `arkiv_golemdb` and the early `arkiv/golemdb`. One
counts when it holds the store's data file (`mdbx.dat`), or when a restore left its `.restore-staging` or
`.restore-backup` directory beside it; an empty directory, or one holding other files, does not. If any counts, the
node refuses to start, whatever the default location holds, and decides this from the files alone: before it opens,
creates or recovers either store location, and before the `arkiv` database is created or its restore journal changed.
Nethermind's other databases are created before the plugin checks. The message names each path found, the default
path and `Arkiv.StoreDirectory`. Set it to the store you mean to keep, or move that store (with its
`.checkpoints` and `.served` siblings) to the default and clear the former location. If a `.restore-staging` or
`.restore-backup` directory is among what it names, move nothing yet: set `Arkiv.StoreDirectory` to that location and
start the node once, so that it finishes or undoes the restore there, and only then relocate the store and its copies.
Moving the listed directories while a restore is unfinished changes what the recovery finds: the node can then open an
older store than the one the `arkiv` database records. An unfinished restore the `arkiv` database records is finished
or undone at the location set.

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

Two block-building settings are refused at startup as well, with exit code 103: `Blocks.BuildBlocksOnMainState=true`,
since a block built on the main state that the node never imports would keep its local root mapping staged for as long
as the node runs, and `Merge.SimulateBlockProduction=true`, a stress-testing setting under which a forkchoice update
without payload attributes can start building a payload once the stock handler has not already answered it (syncing,
invalid, or a head that is a canonical ancestor of the finalized block), the update Arkiv applies before it refuses attributes that carry
withdrawals included. Both are off by default, and neither Rabdi preset sets them. Like the pruning mode, they are checked as the
node is composed, before the synchronizer chooses its feeds.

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

Native RPC reads share the execution lock because a commit invalidates their native views. An expensive query can delay block import; use a separate RPC node for public queries. A safe timeout needs native query cancellation or independent snapshots and is still outstanding.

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
Creating a checkpoint copies the live MDBX and immutable files while holding the execution lock, so native writes cannot interleave and produce a mixed-state copy; the pinned store exposes no atomic backup primitive for these files. Block import therefore pauses for the whole copy every `CheckpointInterval` blocks, on the Rabdi configurations too: in the [benchmark](docs/benchmark.md)'s full-chain run the slowest `newPayload`, 2.449 s, included such a copy of a store of about 4 GB.

Recovery costs more than a copy and also runs under the execution lock. A `.restore-backup` an earlier swap could not remove refuses it once the copies on the new branch's ancestry are found, before any of them is sized, staged, opened or swapped in (see [the steps of a swap](docs/architecture.md#when-the-process-stops-part-way)). A restore takes the newest usable checkpoint on the new branch's ancestry: it skips one too large for the reported free space (reserving nothing), or one that cannot be read or does not validate, for the next older one. It stops when it cannot write its own staging copy, or when a failed staging copy cannot be removed (removal is attempted and a failure logged). It also stops when opening the staged copy fails for a reason other than invalid data and a 64 KiB test file then cannot be created, written and flushed in a staged directory, or the staging cannot be listed (the open creates the store's lock files there); its error names the step that failed with that step's error, and keeps the open's error as its cause. That check is evidence about its own step only, and the native open reports no OS error: a local failure of the open that leaves the directories writable, such as descriptor pressure, is still taken as the copy's, and the next older copy is tried (once every copy was tried this way, the import fails, and the same import succeeds once the pressure ends). It copies the checkpoint into staging; on Unix each file asks for its source's read, write and execute bits and each directory for its source's plus its owner's, the process umask can narrow either, and special bits are not copied. It then repairs the entity archive in one pass over the whole `arkiv` database and publishes the restored head; with `EntityHistory` on, that write holds in memory the entity snapshots of the blocks from the common ancestor of the old and the new branch up to the head of the copy restored, with the repair writes the pass finds. Then it replays the new branch from the copy's head to the new block's parent. These are two ranges: the pass grows with the database, the held snapshots with the distance from the common ancestor to the copy's head, and the replay with the distance from the copy's head to the new block's parent. `CheckpointInterval` only schedules copies: when later copies failed (for space, say) or are unusable, the copy restored is older than the interval suggests, and changing the interval does not shorten a replay from the copies already on disk. A shorter interval means more pauses for copies; a longer one, longer replays from the newest copy.

Validating a side-branch payload whose parent is below the committed GolemDB head restores a checkpoint on that ancestry and replays forward before validation, because the pinned store cannot open a writable branch from an older commit. This happens even if the side branch is never selected, and the store is then on that branch: the next block of the canonical branch restores a checkpoint and replays again when the two branches part below the store's then committed head. Each replay starts at the restored copy's block, so its length depends on how far behind the head that copy is and has no fixed bound. Without a copy on the needed ancestry the block fails with "no store copy lies on the new branch"; when copies exist but none can be used, it fails with the error of the last copy that could not be read, prepared or validated (even when older copies were then skipped for space), or, when every copy was skipped for space, with the space the smallest needs. GolemDB cannot rewind, so following that branch needs the Arkiv store resynced from a known-good copy or from genesis.

With `HoldHeadBlock=true`, local payload construction commits the held parent before building, even if the payload is discarded. A later competing tip at that same height can require checkpoint restore and replay. Without a checkpoint on that ancestry, GolemDB cannot rewind. Resync the Arkiv store from a known-good copy or start again from genesis.

Historical entity gaps are deliberate. With each committed head the node records the first block from which its entity
history is unknown: the first block imported with `EntityHistory=false`, the first block a state-sync install skipped
(block 1 on a new node), the first block a checkpoint replay found no cached result for, or the lowest block an older
database's rebuild could not prove (see below). Past `arkiv_getEntity` and `arkiv_debugEntityExists` calls at that
block or later return `-32006`; the gap alone leaves reads at the recorded head available. Turning
`EntityHistory` back on and importing later blocks do not reconstruct that unknown past. A canonical checkpoint restore
followed by replay from a fully known prefix can clear the gap when all replay results are available. For complete
history, use a fresh genesis archive or a matching backup of both the native store and managed archive. A raw native
store copy cannot seed managed entity history. The node logs the block once, when it first becomes unknown or moves
earlier, with these ways to regain complete history: at Info for a block imported, or a restore or install made, with
`EntityHistory=false`, and at Warn otherwise.

An `arkiv` database written by an earlier version, before the node tracked entity history, is rebuilt once when it
records a head past genesis, the store's head commit is past genesis too, and `EntityHistory=true`. Opening such a
database only arms the rebuild; a start itself rebuilds nothing. The rebuild runs synchronously under the execution
lock at the first of three points: just before the node first attempts to commit an executed block to the store,
before that block's intent is written (an imported block with `HoldHeadBlock=false`, a held block that a child or a
build adopts, or a replayed block), even if that commit then fails; right after a store copy is restored; or at the
first registered `arkiv_*` state read that the canonical-head check above admits. That call, and every other call that
needs the execution lock meanwhile (block processing included), waits for the whole one-time walk; the read can still
answer with an error. While a failed swap has left the store closed, a read that needs the native store first tries the
store's reopen, unless a read for a request or a copy made in the background for a peer failed its try less than 5 s
before, when it returns that try's failure: a reopen that fails again is returned as the read's error, and the
rebuild does not run; before a later step of it fails, the reopen may still have written the recovery of a restore's
journal (moving that restore's directories or clearing its journal, as at a start) or of an unrecorded adoption, or
the rewind to a genesis store, whole with its history-tracking stamp when a later step fails (on RocksDB a failure
within the rewind writes none of it). Reads of a past entity, which the `arkiv` database answers alone, do not
reopen the store. A read the check refuses, `arkiv_getBlockTiming`, a cached import result, a read-only run, a build
preparation over the current head, and a call refused before any of the three points (no known ancestry, no
usable copy, no body for the first block to replay, or a block Arkiv's executor refuses before any block was
committed) rebuild nothing. A replay that commits some blocks and then finds a later body missing keeps those blocks
and the rebuild it ran before the first of them, certified once that block was recorded. A rebuild run for a commit is
certified, with the stamp described below, only once that block is committed and recorded: if the commit or its record
fails, or the process stops before the stamp, nothing is certified, the rebuild stays armed, and the next eligible
operation, in the same run or after a restart, rebuilds again. One run after a restore or for a read is certified at
once. Past entity reads are refused
until a rebuild is certified. It deletes every entity-history row, walks the headers reached by parent hash from the
recorded head down to block 1, and records again the entities of the blocks below the lowest one whose cached result
is missing or does not reach its header's state root (none when a header is missing). Without such a block the
archive is complete and answers past reads as before; otherwise entity history stays unknown from that block (from
block 1 when a header is missing).

The rebuild checks the database in three separate steps. Its deletion scan finds the old rows, and it reads back the
first one it removed (with none, no deletion is shown). Its later snapshot scan, for which it requests key order, has
each key compared with the one before (fewer than two keys show no order). It writes the unknown height alone and
reads it back, and only then writes the stamp, in a batch of its own. A failed check logs one warning, writes no stamp,
and leaves past entity reads unavailable while that instance runs. A reopen of the still unstamped database arms
another attempt, which the next eligible read or change runs; past reads resume, to the extent certified, only if that
attempt passes the rebuild's checks. Reads at the committed head are unaffected by this refusal, and rows written
before the check can still be visible. The read-only overlay
`Init.DiagnosticMode=ReadOnlyDb` gives, which keeps every write in memory over the rows on disk, is refused that way
before any work. Its cost: a scan that deletes the old history rows; the header walk, decoding each cached result
there; one write per recorded snapshot; and a second scan,
of the snapshot keys, that prunes the rows at or above the unknown height and builds each entity's index in one pass.
Writes go in batches of at most 4,096 rows, which bounds the rows per batch, not their bytes; the index pass holds the
recorded heights of one entity at a time, so memory grows with the most often changed entity, plus what each ordered
scan of the database needs (RocksDB iterates in order; an in-memory database sorts all its keys for each scan). The
rebuild logs at Info when it starts and every 100,000 blocks; once certified, at Info when the archive is complete, and
at Warn, naming the block, when a gap remains. A rebuild that stops at any point before the stamp leaves none (a stop
between the height and the stamp, which for a commit comes after the block is recorded, leaves the new height
unstamped): the next eligible operation, in the same run or after a restart, deletes the rows again, recomputes the
height and starts over. With `EntityHistory=false` such a database is not rebuilt: its entity history is unknown from
block 1, with a warning when the start newly sets that height, or moves it down, to block 1 (one already there is kept
without a message). When the store is past genesis but the `arkiv` database records no head past genesis (one that
holds nothing at all is refused at the start instead, see [Configuration](#configuration-arkiv)), entity history is
unknown from block 1 too, whatever the setting, with a warning that names the missing head under the same condition:
only when the start newly sets that height or moves it down to block 1. To recover complete history, rebuild from
genesis or restore a verified matching native store and managed archive.

Local account-trie roots are now indexed by block hash rather than by GolemDB root. Existing experimental plugin databases need replay or resync to rebuild historical local-root mappings.

### Joining by state sync

State sync installs GolemDB files that a peer supplies, so **enabling it trusts that peer with the node's state**:

- The node first checks the peer's identity (it must be trusted, see below) and the manifest's limits. The plugin's
  native code then opens and parses the downloaded files before the checks below can establish their consistency. The
  files must be safe to parse.
- After that open, the node checks only that the copy was made from this network's genesis, that its head commit is
  tagged with the expected block's hash and carries the GolemDB root of that block's header, and that each account
  record it lists has the expected length.
- These checks do not authenticate the records, and executing later blocks cannot either: a record no later block
  reads is never checked, and the balances and nonces that seed the local account trie are taken from the copy before
  any block runs. The records must be accurate.

State sync is therefore off by default. Enable `Arkiv.AllowUnverifiedStateSync=true` only for peers you trust this
far, and list their authenticated public keys in `Init.TrustedNodesPath`: the node downloads only from peers whose
keys are listed (a static peer or a matching IP alone is not trusted). Without that setting a node with
`Sync.FastSync` or `Sync.SnapSync` on is refused at startup (exit code 103, naming the three settings), so it executes
every block from genesis, as both Rabdi presets do; with it, `Sync.FastSync` and `Sync.SnapSync` on make the node wait
for a trusted peer that serves a copy. Serving a copy requires `Arkiv.ServeState=true`, and `arkiv/1` is advertised only
by a node that serves or may download copies. `Arkiv.MaxStateSyncBytes` bounds the total accepted manifest size (64 GiB
by default); with state sync allowed, a value of 0 or less admits no copy and is refused at startup (exit code 107).
Downloads require enough free disk space. A download goes to `<store>.incoming` beside the store; one that a stopped
node left there is removed at the next start, as the node is composed, whatever the sync settings (a failure to remove
it is logged as a warning).

A copy is used only when its block is past the sync pivot, its header is known and its block is on the chain the node
follows. The node checks that chain before the download, as the install starts, once the install has gathered its
writes just before it publishes them, and before it finishes syncing; the chain can move in between, and a store
published at a block that has left it stays until a copy of a block on the followed chain replaces it. An empty chunk
is asked for up to 3 times, 2 s apart (the peer replaced its copy, each request expired in its queue, or the serving
node could not read the file, which it logs as a warning) before the copy is given up. A copy that failed or was given
up is not fetched from the same peer again for up to 5 minutes, unless the peer names another copy, and the node tries
its other trusted peers meanwhile; it remembers the last 64 such failures, so many others can end that wait early.
However a file's transfer ends, its outstanding requests are cancelled and awaited before the node moves on. A copy
dropped because its block left the chain the node follows does not count as failed. A copy is fetched and installed
only while the node is in state-sync mode: one in flight when the node leaves that mode is abandoned, its requests are
cancelled and awaited, the store stays as it was, nothing is recorded as failed, and the copy is fetched again once
the node is back in that mode. Nor is a copy taken while the store's recorded head is on the chain the node follows
past the copy's block (a store on which the node adopted blocks, or that it installed and finished, whose branch it
follows again), unless
that head is the block of a published install and the open store is another store, its own head of another block: the
recorded head then names that install, not the store open there, and a copy of any followed block replaces that store,
even one below its own head. A store that cannot be told from the install's own (closed after a failed swap, or at the
install's block with no record of being the installed store, as an earlier build leaves it) keeps the protection of
the install's block while that block is followed; once it leaves the chain the node follows, a copy of any followed
block replaces the store. When state sync checks the identity of a store that a failed swap
left closed, it first tries to reopen it, and so to check it, each time, without the 5 s pause
that holds back reads for requests and copies made in the background for a peer. Nor is a copy
taken once the recorded head moves after the node decided to fetch it (the node processed a
block), when it would replace an install that was the open store, once that install's block is followed again, or,
when it was asked for while the store could not be told, once the store is checked to be the install's (the install
reopens it before the swap); that install is then decided again, and finished if it still reads as it did and its
block is followed. These checks run before
the download,
as each chunk arrives and around the local trie; the last comes as the install publishes, after the stores were
swapped and the archive scanned and just before its batch, under the execution lock: a change found there rolls the
swap back and keeps the old store, again without counting as failed. When a copy is not taken for one of these
reasons, when an offered copy is behind such a head, or when the recorded head moved while the node asked a peer for a
manifest (checked however the request ended, short of a shutdown: answered, failed or timed out), the node decides
again: it finishes an install followed again, or, when no
install still waits or needs replacing, leaves state sync if it now reports synced state. A change after the last
check is not seen, and a store published as the node leaves the mode is still finished
if its block is on the chain the node follows.

State sync does not end on a failure of its own outside a copy's handling (reading the block tree or the `arkiv`
database, say): the node logs `Arkiv state sync failed, and starts over in <n> s` at Error and starts it over, after 2 s
and then twice as long after each further failure, up to a minute. Only shutdown ends it unfinished.

A node that stops after an install was published but before it finished syncing from it settles that install when its
state sync runs again, which needs `Sync.FastSync` and `Arkiv.AllowUnverifiedStateSync` still on. Before it looks for
synced state or waits for state-sync mode, it waits for the block's header, and then finishes the install, without
downloading again, if that block is on the chain it follows and the open store is that install's (the record of the
installed store, the store's own head and the recorded head name the block). Each decision on a published install
checks the open store first and reads the install's record again after that check; a store closed after a failed swap
is reopened by that check, which can rewind it to a genesis store or let an import's acceptance hide the install. A
reopen that succeeds in that decision gives the same result whichever use of the store reopened it. A failed reopen
leaves the store's identity unknown: the install waits if its header is missing or at another height, and is otherwise
to be replaced. The runner keeps the install record and the store's identity its decision was taken on, and checks
both again (which can reopen the store) before it asks each peer for a manifest: an install that no longer reads as
decided (rewound, or hidden by an import's root accepted for its block), or a store now known to be the install's, is
decided again, and with no install left the runner looks for the node's own state. A reopen by another use of the
store after that check can still let one manifest be asked. For a store the runner could not tell, the copy is then
refused before the download, as each chunk arrives and before publication, if the store is now identified as the
install's or the install's record changed; a reopen that leaves the store unidentified and the record unchanged can
still lead to installation. When the decision found no install, the copy is refused at the same points once a
published install reads again (one hidden by an import's root reads again once its block is accepted with the
install's own root). Either way the install is then decided again. After identification as the installed store,
its record, its header at the recorded height and its followed block are checked before it is finished. If the block
is not on that chain, or the open store is another store or cannot be told to be the install's, the store stays and a
copy of a block on that chain replaces it (one below the installed block, while that block is followed, only when
another store is open), as in a first sync: the copy is fetched and installed only while the node is in state-sync
mode, and a transfer is abandoned when the node leaves that mode. If the installed block returns to the chain the
node follows while the node waits for state-sync mode, during a transfer or as the replacement publishes (its swap
is then rolled back), and that install's store is the open one, the node decides again, and finishes that install if
it still reads as it did. An acceptance of the install's block with another root before the record is dropped hides
and keeps it; one with the install's own root leaves it to be dropped. Finishing does not look for the block's local
account
trie; only the report of synced state below does. At a start the install is taken as waiting only while the root
written for its block equals the install's: an import of that block accepted after the install with another root hides
the record. The node then does not finish that install; when Nethermind's search for synced state finds the block it
ends state sync as with any state of its own (near the head that search can read a root only staged for the block).
It records the block as the oldest with state, so `eth_capabilities` reports state available, only when no oldest
block is on record yet, the trie of the root written for the block last is served by the node (looked up by that root
through the node's state reader, so the trie store's cache counts) and is in the node's database, and the installed
store is still the open one at that block on the followed chain. The node persists the trie store's cache for a served
root missing from its database, and records the block only after confirming the root there and rechecking the
installed store, the followed block and the empty floor. The flush holds the pruning lock. A new processing scope can
use an active commit buffer; with no available buffer it can wait for persistence. A trie in an active commit buffer
(during memory pruning) reaches the cache as a scope ends, as memory pruning finishes or as a later scope starts. The
runner then looks again, after state sync has ended, up to six times, after 2, 4, 8, 16, 30 and 30 seconds. Each
attempt checks the followed block before the trie lookup, again just before persisting the cache, and with the store
and the oldest block after it, and stops at the first check that fails; if the check after the flush sees the block
off the chain, the sync store is not finalized. A fork after that check can still race the finalization's own
storage flush and its write of the oldest block with state. If the root remains outside storage through all
six, the runner stops looking; a later eligible start can try again. Cancellation stops the pauses and is checked
before the cache flush and before the sync store is finalized. A flush already entered may wait for the pruning lock
and persist queued sealed commit sets before the trie store sees the cancellation. An oldest block already on record
is kept (it is read before the trie and identity checks and again just before the block is recorded; a writer that
records a lower oldest block after that second read is overwritten, as an oldest block is only ever refused a move back; full pruning, the other writer, is refused on an
Arkiv node), and a later start records nothing again. Writing the install's root for the block again can make the record read again. The settlement right after
an install publishes is apart from this: it checks only that the block is on the chain the node follows. A store
installed by an earlier version has no install record: such a node starts as any other, so it downloads again unless
Nethermind's own search for synced state finds the store's block. If an earlier build left an install waiting to be
finished but no record of the installed store, the node does not take that store as the install: in state-sync mode a
copy replaces it, but while the installed block is on the chain the node follows and the store's own head is of that
block, only a copy of that block or a later one, even when Nethermind's own search finds the store's block (a store
whose own head is of another block is another store, which a copy of any followed block replaces, with or without that
record). The node stays in state sync until such a copy is
offered or the block leaves that chain.

With trusted peers, `--config rabdi --Arkiv.AllowUnverifiedStateSync=true --Sync.FastSync=true --Sync.SnapSync=true --Init.TrustedNodesPath=/path/to/trusted-nodes.json` fetches headers, and in place of snap's state phase fetches a
GolemDB store copy from a trusted peer running this plugin, over the `arkiv/1` devp2p capability. It makes the checks
above and builds its local account trie from the store's accounts. Then it executes blocks from there on, as after any
state sync. The installed block counts as the node's synced state however far its headers moved on during the download
(a cold search of Nethermind's own finder checks 128 candidate headers down from each of the head and the best known
header, and a warm one can also reach back to the height it found last), so the node leaves state sync once the store
is installed. The node records the installed block, and the plugin's own answer counts the block only while that
store is the open one at that block (its own head and the recorded head name it, until a block is adopted on it; a
block executed and held is not yet adopted) and the node holds the local account trie whose root was written for that
block last (the install's, or that of an import of the same block accepted after it). A root only staged for the
block cannot give that answer, and a trie staged for it meanwhile does not take it away while the written one is held;
Nethermind's own search, whose answer stands when it reaches the block, looks blocks up as usual and can count a staged
trie near the head. The chain sets the installed block's identity under its staging lock; the finder reads it without
that lock, looks the trie up and reads it again, so its answer follows the writes completed before it, and a lookup
that overlaps a write can be answered as of before it. At a restart on that store, an install still waiting to be
finished whose record still reads (above) is finished without a download and without looking its trie up, as long as
that block is still on the chain the node follows and all of that still reads so once the open store has been checked;
otherwise the restart fetches nothing only if it finds synced state
as described here, and fetches a copy if it does not. Once the install is finished, another store at that
location, a store an earlier version installed and a store on which a block was adopted are left to Nethermind's
own search. The node has no entity
history for the blocks it did not execute (from block 1 on a new node), so past entity lookups at those blocks and
later ones return `-32006`; later imports do not fill it (see [Prototype limits](#prototype-limits)). arkiv-reth
watchers do not speak `arkiv/1`, so at least one peer must run Nethermind with this plugin; a synced node serves only
when `Arkiv.ServeState=true`, and the node uses whichever of its trusted peers does.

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

The C# suite executes Rabdi blocks 1–700 over a GolemDB store on disk and checks each block's state root, receipts
root and gas used against its header, and the sender and recipient of block 409's transfer against the store (the
block reports both with the store's values); on a development genesis, it checks that the account trie holds every
account one produced block reports. It also covers restart, store-behind, reorg, entity-history, store-copy,
transaction-processor and RPC-argument behaviour, rebuilds all 700 purge transactions to their hashes from the keys
each one named, and serves a store copy that a fresh node installs only at its own block (state sync). It also runs a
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
