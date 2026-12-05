# Native RollupX devnet replay

This window was captured by the live CI from a native RollupX devnet (0x45 system transactions, 0x46 history
imports). It holds the L1 and L2 genesis files, the registry deployment, L1 blocks 0..25, the registry logs, the
four posting transactions with their slot blobs, and the hashes of L2 blocks 0..144.

- Workflow run: `47538547589` (`eez-devnet-tests.yml`)
- Job: `rollupx / rollupx / wave-mixed`
- Artifact: `eez-live-rollupx-wave-mixed`
- Capture script: `scripts/eez/devnet/capture.py` at `df1f1c73b27`

The files are copied unchanged from the artifact, except `replay.json`. Do not edit them by hand.

`replay.json` keeps only the keys that `RollupX/NativeReplay.cs` reads. A script deleted the other keys and wrote
the file again with the capture's own formatting (`json.dumps(doc, indent=1)` and a final newline). It changed no
value. The deleted keys are:

- top level: `settledHead`, `window`, `beaconGenesis`, `beaconSpec`, `beaconGenesisTime`, `secondsPerSlot`,
  `historyImports`, `nativeTransactions`;
- `logs[]`: `blockTimestamp`, `removed`;
- `l1Blocks[]`: `transactions`, `uncles`, `withdrawals`, `size` (the header fields stay, so each block hash still
  verifies);
- `batches[]`: every key except `l1Number`, `blobFile` and `transactions`;
- `batches[].transactions[]`: every key except `hash`, `to`, `input`, `blobVersionedHashes`, `transactionIndex`.

`l1-genesis.json` stays complete: the L1 rules compute the genesis hash from all of it, `alloc` included.

To capture a new window, start the `EEZ live L1/L2 integration` workflow (`eez-devnet-tests.yml`) with
`workflow_dispatch` and `capture=true`. Copy the `capture/` folder of the `eez-live-rollupx-wave-mixed` artifact
here, delete the same keys from `replay.json`, then update the run, the revision above and the constants in
`RollupX/NativeReplay.cs`.
