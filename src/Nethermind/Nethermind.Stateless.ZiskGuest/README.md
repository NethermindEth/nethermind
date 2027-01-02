# Stateless Nethermind

For all three zkVM hosts, see the [shared guest guide](../Nethermind.Stateless.Guest/README.md),
including the standard-block commands, expected outputs, and GPU proving limitations.
`make run` executes the guest; it does not generate a cryptographic proof.

Building these projects requires Docker and a Linux environment with .NET installed.

### Projects

- [Nethermind.Stateless.ZiskGuest](./) : The Nethermind guest app intended to run exclusively on Zisk
- [Nethermind.Stateless.Executor](../Nethermind.Stateless.Executor/) : The core stateless execution and data serialization

### Build

To build an ELF binary for Zisk, run the following:

```bash
make build
```

The resulting binary can be found at `Nethermind.Stateless.ZiskGuest/bin/nethermind`.

This guest runs every contract in the interpreter. The released guest, and every guest CI builds, is compiled with the [guest profile](../../../tools/GuestProfile/README.md), which costs fewer steps and has another verification key. To build that one, which takes longer and more memory:

```bash
make build GUEST_PROFILE=mainnet
```

It downloads the profile the `Makefile` pins from [nethermind-profiles](https://github.com/NethermindEth/nethermind-profiles).

To execute the Nethermind guest on Zisk, run the following:

```bash
make run INPUT=input.bin
```

There's also a combined command:

```bash
make build-run INPUT=input.bin
```

The `INPUT` variable must point to a file in the `Nethermind.Stateless.ZiskGuest/bin` directory. For details, see the [Makefile](./Makefile).

### Input serialization

The input data is a version-prefixed SSZ as specified [here](https://github.com/ethereum/execution-specs/blob/projects/zkevm/src/ethereum/forks/amsterdam/stateless_ssz.py): `schema: u16be | ssz_bytes`, where `schema` is a fork index followed by a schema revision. Revision 1 defines two schemas: `0x0001` for a block of the chain's currently deployed fork, and `0x1501` for an Amsterdam block.

Starting from Zisk v0.16.0, the input data (`input.bin`) must be framed as follows when specified with the `--inputs` option:

```
len: u64le | bytes[len] | zero-padding
```

Zero-padding is required when the data length isn't a multiple of 8.

For the old behavior, use the `--legacy-inputs` option.
