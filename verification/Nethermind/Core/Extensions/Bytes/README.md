# Bytes.AreEqual32

A proof about `Nethermind.Core.Extensions.Bytes.AreEqual32`, the 32-byte comparison behind
`ValueHash256`'s equality. Snap sync decides with it whether a rebuilt trie root is the expected one.

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `AreEqual32-scalar` | `Bytes::AreEqual32(byte&,byte&)` | `BytesProof.AreEqual32.correctness` |

For any well-formed memory in which each reference has 32 readable bytes (`ValidCall`), the method
returns without fault and without writing to memory, and its result is `areEqual32` of the two
byte strings (`Model.lean`): `1` when the two `Vector256` values read from them are equal, `0`
otherwise. `areEqual32_eq_one_iff` shows that this is `1` exactly when the 32 bytes at the two
references are equal. Axioms: `propext`, `Classical.choice`, `Quot.sound`.

## Assumed contracts

`Bytes` is assumed initialized (`initializedTypes` in `gates.json`): its static constructor, which
sets static constants and tables this method never reads, is outside the extraction. Beyond that, only the
precondition, which the gate proves satisfiable on two 32-byte fixture buffers.

## Spec

The statement is equality of byte strings, so there is no external spec. `wordBytes_eq` ties the
width, 32, to EthLib's `DIGEST_LEN_256`. The example at the end of `Model.lean` shows that the
length hypotheses of `areEqual32_eq_one_iff` are needed: strings of other lengths can read as equal
vectors.

## Not covered

`ValueHash256.op_Equality` and `op_Inequality` reach this method through `Unsafe.As` from the
struct's `Vector256<byte>` field. LeanCIL admits them, but they are not yet gated.

The zkEVM build compiles `Bytes.zkevm.cs` instead, whose `AreEqual32` compares four `ulong` words;
that variant is not extracted.
