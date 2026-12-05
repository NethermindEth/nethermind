# EEZ recorded fixtures

This folder holds only recordings that have no upstream file. Tests read upstream vectors directly from the
`eez-association/eez-rollup0` and `eez-association/eez-rollupX` checkouts at the revisions pinned in
`scripts/eez/devnet/upstream-revisions.txt`: set `EEZ_UPSTREAM_ROLLUP0_DIR` and `EEZ_UPSTREAM_ROLLUPX_DIR` to the
checkout roots. Without them those tests are ignored; with `EEZ_REQUIRE_UPSTREAM_VECTORS=true` they fail instead.

| Directory | Content | Expected values |
| --- | --- | --- |
| `captured-devnet-window-468` | the mined postBatch calldata of window 463..468, with outbound calls and an inbound delivery, and the devnet chain configuration, chain id 6290 | the mined calldata |
| `captured-devnet-anchor-402` | window 397..402 settled by an anchor-only postBatch, ordinary L2 transactions, chain id 6290 | window pre and post block hashes, the attested public inputs hash |

`captured-devnet-window-468` and `captured-devnet-anchor-402` were recorded on 2026-10-13 from an
isolated Kurtosis devnet of `eez-association/eez-rollup0` at
`fede75fc185f11a0b330de999dbffeae6d49d777`, with core protocol
`855fe0602484750861b4c31502a1a91355d33ed6`. The runtime binaries came from the successful upstream
CI run [38268479669](https://github.com/eez-association/eez-rollup0/actions/runs/38268479669).

The mixed workload completed 24 cross-chain operations in 13 accepted batches. The effect fixture has an
anchor and three effects. Its blocks used the former `0x76` system transactions, which Rollup0 no longer
decodes, so only its calldata and chain configuration are kept. The anchor-only fixture contains ordinary L2 transactions. Every oracle comes
from an independent read-back: blocks from `debug_getRawBlock`, witnesses from `debug_executionWitness`,
calldata and proofs from successful mined L1 transactions, and the public inputs hash from the signer's
`window_signed` record matching the exact pre/post block hashes. The chain configuration is copied from
that devnet's genesis, including `feeCollector`. No expected hash or proof is computed by the code under test.

`rollupx/eezdev-699069` contains independently recorded public testnet data: genesis and the first fourteen
accepted batches, including L1 headers, logs, posting transactions, blobs and 2,251 L2 hashes (genesis through
block 2,250). The follower replay compares every derived block with those recorded hashes. The stateless
checks compare selected empty, deposit and ordinary-transaction blocks with the same independent hashes.

Upstream conformance requests and expected outputs are replayed unchanged.

`rollupx/devnet-anchor` holds two anchor-only batches recorded on 2026-11-27 from a local Kurtosis devnet of
`eez-association/eez-rollupX` at `7d7e6a74` with core protocol `84a5b52`, run by
`testing/kurtosis/start.sh` with `ci-args.yaml` minus the UI and explorers. Each directory holds the raw L2 blocks
from `debug_getRawBlock` (the settled block's child through the Sync block), the mined `postAndVerifyBatch` calldata
and the physical blob from the beacon node. `sync-1380` carries two EIP-1559 transfers and `sync-1410` a legacy one.
