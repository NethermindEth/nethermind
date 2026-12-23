# Arkiv plugin

`Nethermind.Arkiv` runs Nethermind as an execution client of an [Arkiv](https://github.com/Arkiv-Network/arkiv) database
chain, today the Rabdi testnet (chain ID 7794095). Such a chain runs no EVM for its users' transactions, and the state
root in its headers is the commitment of GolemDB, Arkiv's own store. The plugin runs Arkiv's executor and store from the
package [`Nethermind.Arkiv.Bindings`](https://github.com/NethermindEth/arkiv-bindings); everything else is Nethermind.

The plugin does nothing unless `Arkiv.Enabled` is set, which the two Rabdi presets do.

- [Architecture](docs/architecture.md): how it works, and why
- [Compatibility](docs/compatibility.md): where it differs from arkiv-reth, the reference client

## Platforms

Linux on x64 and arm64 with glibc 2.35 or later, and macOS 15 or later. There is no native library for Windows, where
Arkiv's crates do not build: an Arkiv node does not start there.

## Run a Rabdi node

Build Nethermind as usual. The commands below run its executable, `nethermind`, from the output directory:

```sh
dotnet build src/Nethermind/Nethermind.Runner -c Release
cd src/Nethermind/artifacts/bin/Nethermind.Runner/release
```

| Preset | Accounts at past blocks | Entities at past blocks | Transaction index |
| --- | --- | --- | --- |
| `rabdi` | as far back as in-memory pruning keeps them | no | Nethermind's default |
| `rabdi_archive` | all | all | all |

Both sync from genesis, executing every block, and dial the network's published nodes. The node also needs a consensus
client on its Engine API, port 8551. Rabdi's own nodes run Lighthouse v8.3.1.

### From genesis

With a checkout of [db-chain-networks](https://github.com/Arkiv-Network/db-chain-networks) and Lighthouse, one script, run
from the root of this repository, starts an archive node and its consensus client:

```sh
NETWORK_DIR=../db-chain-networks/networks/testnet/rabdi \
NETHERMIND=src/Nethermind/artifacts/bin/Nethermind.Runner/release \
LIGHTHOUSE=$(which lighthouse) \
tools/Arkiv/scripts/run-rabdi.sh /data/rabdi
```

The logs are `/data/rabdi/el.log` and `/data/rabdi/cl.log`. The script's header lists its other variables. To run only
the execution client:

```sh
./nethermind --config rabdi --JsonRpc.JwtSecretFile=/data/jwt.hex
```

### By state sync

A new node can take the state of a recent block from a peer instead of executing every block. The same script starts one
when it is given two addresses:

```sh
STATE_PEER=enode://...@10.0.0.5:30303 CHECKPOINT_URL=http://10.0.0.5:5052 \
NETWORK_DIR=../db-chain-networks/networks/testnet/rabdi \
NETHERMIND=src/Nethermind/artifacts/bin/Nethermind.Runner/release \
LIGHTHOUSE=$(which lighthouse) \
tools/Arkiv/scripts/run-rabdi.sh /data/rabdi
```

- `STATE_PEER` is a Nethermind node that [serves its state](#serving-state); its log names its enode at the start, as
  `This node`. arkiv-reth does not speak the protocol, `arkiv/1`.
- `CHECKPOINT_URL` is the API of a beacon node in step with the network: the new consensus client starts at the block it
  gets there, so it has to be a node you trust. A node started by this script answers on `127.0.0.1` only: forward its
  port.
- Set both at every start. Without them the script would start an archive node from genesis, so it refuses a directory in
  which a node has joined.

What to expect:

- Without a peer that serves its state the node waits, and logs what for: also why it did not take a state it was offered.
- No peer is trusted. The node computes the state root from what it downloaded and uses the state only if that is the
  root in the block's header.
- It needs free space of seven times the state file, which had about 650 MiB on Rabdi in December 2026.
- Once the state is in place the node follows the head, and downloads the older blocks and receipts beside it. Until it
  has them, about ten minutes on Rabdi, `eth_syncing` is not `false`, reads of those blocks answer
  `Pruned history unavailable`, and an old transaction or receipt asked for by its hash is `null`.
- A node stopped before the state is in place starts over; afterwards `Arkiv.StateSync` does nothing. The peer it was
  connected to can refuse it when it is back within five minutes, because Nethermind limits how often one address
  connects. The node then waits and joins by itself.
- Only a node at genesis can join this way. On one that executed blocks the setting has no effect, and the log says so: to
  take a peer's state, stop the node and start it once with `--force-resync`, which deletes its databases and its store.

To run only the execution client, name the peer in `static-nodes.json`, a JSON array of enodes in the data directory
(`--data-dir`, by default the directory of the executable):

```sh
./nethermind --config rabdi --Arkiv.StateSync=true --JsonRpc.JwtSecretFile=/data/jwt.hex
```

Its consensus client has to start near the head too. One that syncs from genesis hands the node block 1 first, and the
node then executes every block.

### Serving state

```sh
./nethermind --config rabdi --Arkiv.ServeState=true
```

This is off by default; a node started by the script takes it as `EL_EXTRA_ARGS=--Arkiv.ServeState=true`. Once on, any
peer may ask. The node makes a state file when a peer needs a newer one than it has, at most one every ten minutes, and
keeps the two newest in `store.served` beside the store until the next start. Making one needs free space of twice the
store's `mdbx.dat`, and the import of one block can wait a few seconds while the file is synced to the disk.

## Settings

| `Arkiv.*` | Default | What to know |
| --- | --- | --- |
| `Enabled` | `false` | |
| `CheckpointInterval` | `0` | Blocks between [checkpoints](#checkpoints). Both presets set 50000. |
| `HoldHeadBlock` | `true` | Keeps the newest block uncommitted until another is built on it, so that a competing block at the same height needs no checkpoint. See [Building blocks](#building-blocks). |
| `EntityHistory` | `true` | Entities at past blocks, for `arkiv_getEntity` and `arkiv_debugEntityExists`. `rabdi` turns it off. |
| `StateSync` | `false` | [Joins by state sync](#by-state-sync). |
| `MaxStateSyncBytes` | 64 GiB | The largest state file to download. |
| `ServeState` | `false` | [Serves state](#serving-state) to joining nodes. |
| `StoreDirectory` | `arkiv_golemdb` in `Init.BaseDbPath` | The store is in `store` inside it, with its copies beside it. The directory may be a mount point or a link. |

A configuration of your own also needs `Init.ChainSpecPath` set to the network's genesis file, the one with
`config.arkiv.golemdb`, `Pruning.Mode` set to `Memory` or `None`, and `FlatDb.Enabled=false`. The node
refuses to start with a setting it cannot run with, and says which one to change. Set `Blocks.PreWarming=None` too, as the
presets do: with another value the node works, but drops its caches at every block.

## What an operator must know

### Checkpoints

GolemDB cannot rewind. A reorg below the last committed block is followed by restoring a copy of the store, a checkpoint,
taken on the new branch, and executing the blocks after it.

- **Without a checkpoint on the new branch the node cannot follow a deep reorg.** Its imports fail until it is synced again
  or a store saved on that branch is put back.
- **Disk:** two checkpoints are kept. A third exists while the next is made, and a restore, which can run meanwhile, copies
  one more. Reserve free space for four stores besides the live one. A checkpoint that does not fit is not made, and the
  log says so. The `arkiv` database grows as well: it keeps the result of every block for good, whatever
  `Arkiv.EntityHistory` is. That is about 1.2 KB a block on Rabdi's recorded blocks, 54 MB a day at a block every 2
  seconds.
- **Time:** after a restore the node executes every block since the checkpoint, 30 to 40 a second on a busy disk: up to
  about half an hour with the presets' 50000, in which `engine_newPayload` answers `SYNCING` and reads wait, those above
  the limit of concurrent reads only up to `JsonRpc.Timeout`; a node killed meanwhile goes on where it was. A smaller
  `Arkiv.CheckpointInterval` shortens this but copies the store more often, which matters most while a new node executes
  the whole chain.
- **Import:** a checkpoint is copied in the background. Block import waits only while the copy's last step reads the
  store once more.
- A block on a branch below the committed head causes a restore even if that branch never becomes the chain. A child of a
  competing tip, even an invalid one, commits that tip.
- If the log says that `store.restore-backup` could not be removed, remove it: later restores are refused while it is there.

### Building blocks

Building a block commits the held block it builds on, even if the built block is discarded. A competing block at the held
block's height then needs a checkpoint, or the node has to sync again.

### Reads and block import

Reads run beside block import, at most 32 `arkiv_*` reads at once. The store answers only at its head, so a read that new
blocks overtake twice runs once more under the execution lock: a query slower than the block interval can delay an import.
Give a public endpoint a node of its own.

While the newest block is held, `eth_call` and the `arkiv_*` reads of state that name no block answer from the state
before it. An `eth_call` that names the block before it is answered too, so a call is not refused because a new block
arrived. An `arkiv_*` read of state that names the held block's number answers `-32006`. `arkiv_getBlockTiming` reads the
held block's header.

### History after state sync

A node that joined by state sync has no entity history from before the block it joined at, so `Arkiv.StateSync` and
`Arkiv.EntityHistory` exclude each other. Its reads of entities at past blocks answer `-32006`. On any node they do so from
the first block imported with `EntityHistory` off. For the full history, sync from genesis with `rabdi_archive`.

### The store and the databases belong together

Back up and restore the store's directory together with Nethermind's databases. Past genesis, the node refuses to start
when one is there without the other. `--force-resync` deletes both, but not a store that `StoreDirectory` puts elsewhere:
remove that one by hand.

### Upgrades of the network

The plugin follows the rules of Arkiv v1.0.0, which Rabdi runs. Later releases change which blocks are valid, so a
network that upgrades needs a new version of the plugin.

## Tests

```sh
dotnet test --project src/Nethermind/Nethermind.Arkiv.Test -c Release
```

The tests execute recorded Rabdi blocks and need no network.

To build blocks and check them against arkiv-reth, start a private network of the two clients, without a consensus
client. This needs a checkout of Arkiv, its `arkiv-reth` binary and `jq`:

```sh
ARKIV_DEV_GENESIS=../arkiv/genesis/dev.json \
NETHERMIND=src/Nethermind/artifacts/bin/Nethermind.Runner/release \
ARKIV_RETH=$(which arkiv-reth) \
tools/Arkiv/scripts/run-devnet.sh /tmp/arkiv-devnet
JWT=/tmp/arkiv-devnet/jwt.hex tools/Arkiv/tools/devnet_build.py 5
```

The second script builds five blocks on Nethermind, gives each to both clients, and fails unless both answer `VALID`. Send
transactions to `http://127.0.0.1:38545` with `eth_sendRawTransaction` to have them in the blocks.
