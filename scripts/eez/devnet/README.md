# Live EEZ integration tests

`eez-devnet-tests.yml` runs the upstream Rollup0 and RollupX suites with Nethermind in the roles that upstream
defines. It starts on pull requests that change EEZ code, these scripts or the EEZ workflows, every night, and
by manual dispatch. `Nethermind.Eez.Test` runs in the normal test workflows.

## What runs

Each profile runs as an independent call of `eez-devnet-profile.yml`. One job builds the Nethermind follower
and attester images. One job builds the upstream runtime, the upstream Rust test executables with the
Nethermind observations, the contracts and the deploy image. The test jobs share these artifacts and run in
parallel, each on its own runner:

| Suite | Profiles | Nethermind role |
| --- | --- | --- |
| `wave-*`, `recovery`, `ingress`, `faults` | both (`ingress`, `faults`: Rollup0) | Follower beside the upstream devnet; candidate prover; restart and fresh follower in `recovery`; Rollup0 streaming controls probe in `recovery` |
| `protocol` | both | Follower and prover during the full upstream protocol suite |
| `composer` | RollupX | Composer with a mixed 2-of-3 quorum (`composer.cs`) |
| `quorum` | both | One quorum member in the upstream quorum tests (`quorum.cs`) |
| `embedded-*` | both | Follower started inside the upstream integration tests; RollupX also checks snap sync |
| `contracts` | Rollup0 | Upstream contract tests |
| `r0-split` | Rollup0 | Sequencer and both composers of the upstream sequencer-and-composers lane over mutual TLS (`split.sh`) |
| `r0-split-mixed` | Rollup0 | Composer 2 beside the upstream sequencer and composer 1, on calldata settlement, in `run-composers.sh` |

Every observation compares the complete settled prefix, raw transactions and receipts with the upstream
node. A changed upstream boundary or a new upstream test without an observation fails the job.

The Nethermind Rollup0 sequencer builds each Sync block itself and its composers do not compose cross-chain txs, have no
fronts and do not gossip over devp2p. So `r0-split` runs only the deployment, join, restart and L1-derived follower checks
of the upstream lane, and checks that each composer builds the block of a pure L2 tx sent to it. `r0-split-mixed` runs
the inbound and mixed waves and ingress admission through upstream composer 1, and `verify-composers.sh` without the
devp2p, gossip and composer 2 outbound checks; the L1-derived follower check runs against composer 2.

The `conformance` job runs `Nethermind.Eez.Test` with the test vectors of the selected upstream sources.

## Publish a role executable

Run these commands from the repository root with .NET 11:

```sh
dotnet publish src/Nethermind/Nethermind.Runner -c Release -p:EezRole=Composer
dotnet publish src/Nethermind/Nethermind.Runner -c Release -p:EezRole=Sequencer
```

The output is under `src/Nethermind/artifacts/publish/<executable>/release/`.
Keep the publish directories separate. Each launcher uses the `nethermind.dll`, plugins and other files in its own directory.
Use individual data directories and configure separate ports when running multiple instances on one host.

- Run `nethermind-eez-composer --config /path/to/rollupx-composer.json` with `Eez.Enabled`, `Eez.FollowerEnabled` and
  `Eez.ComposerEnabled` enabled. The composer follows a RollupX chain sequenced by another node and settles its blocks.
- Run `nethermind-eez-sequencer --config /path/to/rollup0-sequencer.json` with `Eez.Enabled`, `Eez.FollowerEnabled` and
  `Eez.SequencerEnabled` enabled. The Rollup0 sequencer runs its composer in the same process.

For container images, pass `--build-arg EEZ_ROLE=Composer` or `--build-arg EEZ_ROLE=Sequencer` to the root Dockerfile.
Rollup0 starts sending the first proving window before `Ready`. Set `Eez.ProverEarlyWindow=false` when using older provers.

## Run it manually

```sh
gh workflow run eez-devnet-tests.yml --ref <branch>
gh workflow run eez-devnet-tests.yml --ref <branch> -f upstream_ref=main
```

`upstream_ref=main` tests the current upstream main of both repositories. The nightly run always does this.

`-f capture=true` makes the RollupX `wave-mixed` job write a native replay of the shortest settled prefix that has at
least four batches and one cross-chain batch (`capture.py`). It is in the `capture/` folder of the
`eez-live-rollupx-wave-mixed` artifact.

## Bump the upstream pins

`upstream-revisions.txt` holds the tested Rollup0 and RollupX commits. To move to newer upstream commits, change the
SHAs in a pull request. The live jobs of that pull request test the new pins.
