# Stateless Nethermind on Airbender

The guest targets ZKsync Airbender v3: RV32IM, a 4 MiB ROM, and a machine that
proves only the unsigned RV32M instructions. It publishes the Keccak-256 of the
validation result, as Airbender's public output is the eight words in x10-x17.
The full result is printed on the UART.

## Toolchain

`make build` compiles the guest in the bflat image with the riscv32 target
(`BFLAT_IMAGE`), against the Airbender platform and libairbender of a
[bflat-airbender](https://github.com/NethermindEth/bflat-airbender) release
(`AIRBENDER_VERSION`), which it downloads to `obj/`. libairbender holds the
precompiles, the input and output, and the exit protocol. `AIRBENDER_LIB_DIR`
names another libairbender build (its `output/airbender`) instead.

```bash
make build
```

bflat fails the build on an F, D, C or A instruction in the image, as
Airbender decodes RV32IM only, and on an image that does not fit the ROM,
its packed unwind tables included.

The build writes `bin/nethermind` (ELF), `bin/nethermind.bin` (the ROM image) and
`bin/nethermind.text` (the instructions).

## Run

`make run` executes the guest on the Airbender CLI of the zksync-airbender
revision with the 4 MiB ROM, in the image that bflat-airbender publishes
(`AIRBENDER_RUNNER`). `AIRBENDER_CLI` names another CLI instead.

```bash
make run INPUT=<fixture>.ssz
```

The CLI prints the output words as `Result:`. The run does not generate or verify
a proof.

For a fixture pinned in `Nethermind.Stateless.ZiskGuest/inputs.json`, `make verify`
also checks the public digest and fails on a mismatch. Block `11962427.ssz`
exercises an unaligned fused PUSH2 jump target, which must work on RV32:

```bash
make verify INPUT=11962427.ssz
```

## Record division hints

Place an unhinted trusted fixture in `bin/` and run:

```bash
make record-division INPUT=25532382.nti
```

The target records the quotient and remainder at each division in the guest, then
replays the block with the same binary. It writes `bin/25532382-divisions.nti`
after every hint is accepted and the public result matches. The normal trusted
guest can run the resulting input. Regenerate it when the guest arithmetic changes.

## Run on each trie provider

```bash
make build-scope-guests
make verify GUEST_NAME=nethermind-trusted-fallback INPUT=25532382.nti GUEST_INPUT=Trusted EXPECTED_DIGEST=<digest>
```

`EXPECTED_DIGEST` is the digest that `StatelessInputGen convert` prints for the input. Both guests print
`SCOPE: native` or `SCOPE: managed` for the trie provider the block runs on. `nethermind-trusted-scope` chooses it
as production does. `nethermind-trusted-fallback` refuses libairbender's tries, so the block runs on the managed
witness nodes, which it decodes from the input on first use.

## Notes

- The image keeps its unwind tables, so an exception is caught by the
  executor's own handlers, which publish the failure result. The runtime has no
  GC info in its EH tables (`IlcZkNoGcInfo`), which keeps the image in the
  4 MiB ROM.
- The unwind tables live in the ROM packed with LZ4 (`patch_elf --pack-eh`, about
  a sixth of their size), and libairbender unpacks them into RAM on the first
  throw. A block that throws pays that once, about 2.5M cycles; a block that
  does not throw pays nothing.
- The guest carries a frame's gas in 32 bits. A transaction with a gas limit of
  2^31 or more, possible only before EIP-7825 on a chain whose block gas limit
  is that high, stops the guest, which then publishes the failure result for a
  valid block.
