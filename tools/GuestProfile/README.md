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

`collect` follows the head until stopped unless `--to` is given, and saves the statistics every `--save-every` blocks, so it can be stopped and resumed.

## Building the guest with a profile

```bash
cd src/Nethermind/Nethermind.Stateless.ZiskGuest
make build GUEST_PROFILE=<path to the profile>
```

The build generates the compiled traces and the known-code table from the profile, and links the known-code bytes from `known-codes.bin` through `known-codes.S`. Check the ROM with `ziskemu -X`: `ROM USAGE` must stay below 100%.

## The budget

The guest's ROM holds about 4.19 million rows. The base guest takes about 1.57 million of them, and grows as the client does.

- **Known codes:** 32 bytes take one row.
- **Traces:** `--rows` is the selector's estimate, which runs about 1.5 times the rows the traces take.

The defaults, `--rows 2720000 --known-bytes 25000000`, fill about 98.7% of the ROM. Measure any other split on held-out blocks: moving the budget between traces and known codes changed the cost by less than 0.5%.

The guest cost benchmark in CI fails once the guest takes the whole ROM. Select the profile again with a smaller budget then.

Measure the profile on blocks later than its statistics, as `--keep-every` keeps them. Blocks the statistics include overstate the gain.
