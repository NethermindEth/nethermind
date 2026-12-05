# Native RollupX devnet replay

This window was captured by the live CI from a native RollupX devnet (0x45 system transactions, 0x46 history
imports). It holds the L1 and L2 genesis files, the registry deployment, L1 blocks 0..25, the registry logs, the
four posting transactions with their slot blobs, and the hashes of L2 blocks 0..144.

- Workflow run: `47538547589` (`eez-devnet-tests.yml`)
- Job: `rollupx / rollupx / wave-mixed`
- Artifact: `eez-live-rollupx-wave-mixed`
- Capture script: `scripts/eez/devnet/capture.py` at `df1f1c73b27`

The files are copied unchanged from the artifact. Do not edit them by hand.

To capture a new window, start the `EEZ live L1/L2 integration` workflow (`eez-devnet-tests.yml`) with
`workflow_dispatch` and `capture=true`. Copy the `capture/` folder of the `eez-live-rollupx-wave-mixed` artifact
here, then update the run, the revision above and the constants in `RollupX/NativeReplay.cs`.
