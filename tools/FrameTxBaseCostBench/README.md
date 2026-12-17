# EIP-8141 frame tx base cost benchmark

This measures how long a client takes to import blocks full of frame transactions, compared to blocks full of plain EIP-1559 transfers. It times `engine_newPayload` on a real node with disk-backed state. The question it answers: is a frame transaction with a 9000 base cost priced fairly against a 21000 gas transfer?

The blocks are fixed and public, so any client can replay exactly the same blocks and compare.

## The blocks

Data: https://gist.github.com/AnkushinDaniil/f921b50e8c19023d57a721dea9c2a8dc (URLs and sha256 in `data.json`).

- `genesis.json.gz`: geth-style genesis, chain id 33141, 2,000,000 filler accounts plus 52,020 funded senders (about 125 MB unpacked). Every fork up to Amsterdam is active at time 0. EIP-8141 is turned on by the key `eip8141PrototypeTime: 0`, which is a Nethermind name; map it to however your client turns on EIP-8141. Expected genesis hash `0x92a82c4c9f6eaa5dc51e302cbaa05aa91891b70a88343961882ae1bd7d69b132`.
- `payloads.tar.gz`: 85 `engine_newPayloadV5` requests (params exactly as sent), one file per block. All blocks are siblings on top of genesis, so they can be replayed in any order.
- `blocks.json`: name, hash, tx count and gas used of every block.
- `txs.tar.gz`: the raw signed transactions of every block, in case your client cannot import our blocks and you want to build your own blocks from the same transactions.

There are 17 rounds (`_r00` to `_r16`). Each round has five blocks:

| kind | txs | gas per tx | what each tx does |
|---|---|---|---|
| `legacy` | 1000 | 21000 | EIP-1559 transfer of 1 wei |
| `frame` | 1000 | 27681 | frame tx: secp256k1 proof frame, VERIFY frame with the default code calling APPROVE, SENDER frame sending 1 wei |
| `approve` | 1000 | 12584 | frame tx with no signature: one VERIFY frame, the account code just calls APPROVE |
| `touch` | 60 | 323373 | control: each tx reads the balance of 100 cold filler accounts |
| `empty` | 0 | 0 | baseline |

Every tx has its own sender that appears nowhere else, so nothing is cached from an earlier block. Gas numbers are with the 12000 frame base cost the blocks were built with; with 9000 the frame and approve txs pay 3000 less.

The blocks were built by Nethermind (`master` at e88bacead5 plus this tool) with frame tx type 6 and the secp256k1 verifier at `0x…81a1`. A client that follows a different revision of EIP-8141 may compute a different block hash or state root; in that case use `txs.tar.gz` to build your own blocks and keep the rest of the method.

## Running it on your client

You need python3 (standard library only) and your client.

```
python3 replay.py fetch --data /tmp/ftb/data

python3 replay.py prepare --data /tmp/ftb/data --jwt /tmp/ftb/jwt.hex \
  --node-cmd "<start your client with datadir {datadir}>" \
  --pristine /tmp/ftb/pristine --rpc http://127.0.0.1:8545

python3 replay.py run --data /tmp/ftb/data --jwt /tmp/ftb/jwt.hex \
  --node-cmd "<same command>" --pristine /tmp/ftb/pristine --datadir /tmp/ftb/run \
  --drop-cache --label allcores --client <name> --out /tmp/ftb/allcores.json

python3 replay.py run ... --cpus 1 --label 1core --out /tmp/ftb/1core.json

python3 replay.py analyze /tmp/ftb/allcores.json /tmp/ftb/1core.json
```

- `--node-cmd` is any shell command; `{datadir}` is replaced with the data dir. If your client needs an init step, chain it: `geth init --datadir {datadir} genesis.json && geth --datadir {datadir} ...`. The node must serve the engine API on `--engine` (default `http://127.0.0.1:8551`) with the JWT secret from `--jwt`.
- `prepare` starts the client once on an empty data dir so it writes the genesis state to disk, then stops it. With `--rpc` it checks the genesis hash.
- `run` copies the pristine data dir, drops the page cache (needs root; the result file records whether it worked), starts a fresh node, and sends every block with `engine_newPayload`. Each reply must be VALID. The order of the five kinds inside a round is shuffled with `--seed`. The first `--warmup` rounds (default 2) are not counted.
- `--cpus 1` pins the whole node to one core with `taskset`. That is the sequential case, where signature recovery cannot run in parallel.
- Without `--node-cmd`, `run` just sends the blocks to a node you started yourself.
- `analyze` prints per-tx cost and the ratio to a plain transfer, per round: (block time − empty block time of the same round) / tx count, then the median over rounds with IQR and a bootstrap 95% CI.

`run-nethermind.sh` does all of this for Nethermind from a checkout of this branch.

## Our numbers (Nethermind)

3 GCP c2-standard-4 VMs, 15 counted rounds each, 45 rounds in total. Ratio to a plain transfer, median:

| | all cores | one core |
|---|---|---|
| ECDSA frame | 1.107 (95% CI 1.05–1.21) | 1.386 (95% CI 1.36–1.41) |
| frame without signature | 0.576 (95% CI 0.54–0.66) | 0.762 (95% CI 0.74–0.78) |
| control, 100 cold accounts | 12.0 | 11.9 |

The control costs 15.4x the gas of a transfer and measures about 12x, so the setup does see state access cost.

## Generating the blocks yourself

`ci.sh` builds Nethermind and `Program.cs`, generates the genesis and transactions, writes the genesis state, builds the blocks with `testing_buildBlockV1` and replays them. The keys and transactions are derived from the group names, so the output is the same every time: a rebuild from this branch gives the same 85 block hashes as `blocks.json`.
