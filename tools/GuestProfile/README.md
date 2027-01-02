# GuestProfile

Builds the profile the ZisK guest is compiled with. The profile names the contracts mainnet runs most and holds:

- **Traces:** hot paths through their bytecode. `Nethermind.Stateless.AotGenerator` compiles each one into a dispatch handler that keeps the stack words in registers.
- **Known codes:** bytecode the guest links in, so a witness code that matches one takes its hash from the table instead of hashing it with keccak.

The guest's input and output do not change. A guest built without a profile is the same as before.

## Commands

```bash
# Run blocks from a node as the guest does and add what ran to the statistics.
# Every 50th block is kept as a ZisK input and left out of the statistics, for testing the profile.
dotnet run -c Release --project tools/GuestProfile -- collect \
  --url <rpc with the debug namespace> --stats mainnet.stats --keep-every 50 --keep-dir test

# Choose the traces and known codes for the ROM budget and write the profile.
dotnet run -c Release --project tools/GuestProfile -- select \
  --stats mainnet.stats -o mainnet.nmgp

# Report how much of what the kept blocks run the profile's traces cover.
dotnet run -c Release --project tools/GuestProfile -- coverage --profile mainnet.nmgp --inputs test
```

`collect` follows the head until stopped unless `--to` is given, and saves the statistics every `--save-every` blocks. The statistics record which blocks they hold, and a later run leaves those out, so it can be stopped and resumed over the same range. `--keep-every` needs `--keep-dir`. A run with `--to` fails if it could neither profile nor keep any block of its range, as on a node without `debug_getRawBlock` or `debug_executionWitness`, or if it is interrupted; what it collected is saved.

## Building the guest with a profile

```bash
cd src/Nethermind/Nethermind.Stateless.ZiskGuest
make build GUEST_PROFILE=<path to the profile>
```

Without `GUEST_PROFILE` the guest is built without a profile, except in CI, which builds it with `GUEST_PROFILE=mainnet`: the profile the guest's `Makefile` pins. A profile changes the ELF, and so the guest's verification key: rebuilding a released guest takes the profile pinned at its tag.

The pinned profile is a release of [nethermind-profiles](https://github.com/NethermindEth/nethermind-profiles), next to the statistics it was selected from. To update it, publish a new release there, never replacing an old one, and change `MAINNET_PROFILE_VERSION` and `MAINNET_PROFILE_SHA256` in the `Makefile`. `select` gives the same bytes for the same statistics and options, so anyone can check a release against its statistics.

The build generates the compiled traces and the known-code table from the profile, and links the known-code bytes from `known-codes.bin` through `known-codes.S`. Check the ROM with `ziskemu -X`: `ROM USAGE` must stay below 4,194,304 rows. Compare the row count, not the percentage, which is rounded up to 100.00% before the ROM is full.

## The budget

The guest's ROM holds 4,194,304 rows. The base guest takes about 1.66 million of them, and grows as the client does.

- **Known codes:** 32 bytes take one row.
- **Traces:** `--rows` is the selector's estimate, which runs about 1.5 times the rows the traces take.

The defaults, `--rows 2350000 --known-bytes 21500000`, fill about 92.4% of the ROM, which leaves room for the client to grow. Measure any other split on held-out blocks: filling the ROM to 100.8% instead gained 0.3%.

Both halves are needed. On 33 held-out blocks, against the guest without a profile:

| Profile | ROM | Steps | Cost |
|---|---:|---:|---:|
| Traces and known codes, the defaults | 92.4% | −11.49% | −15.19% |
| Known codes only | 55.7% | −1.39% | −9.38% |
| Traces only, the same `--rows` | 76.3% | −10.10% | −5.81% |
| Traces only, in the same ROM (`--rows 3376000`) | 92.2% | −11.02% | −6.33% |

The guest cost benchmark in CI warns once the guest takes 97% of the ROM, and fails once it takes all of it. Select the profile again with a smaller budget at the warning.

`select` reports the share of the dispatches the traces save, each counted once. A trace ends before the start of a trace chosen earlier in its code, so runs through both enter the second by dispatch.

Measure the profile on blocks later than its statistics, as `--keep-every` keeps them. Blocks the statistics include overstate the gain.
