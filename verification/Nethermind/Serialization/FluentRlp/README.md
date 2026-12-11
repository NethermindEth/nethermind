# RLP

Proofs about `Nethermind.Serialization.FluentRlp` against EthLib's RLP
(`EthLib/Serialization/Rlp/`).

## What is proved

### The spec

`EthLib/Serialization/Proofs/Rlp/` is EthLib's own proofs about its RLP, imported from the
pinned EthLib dependency. They are about the spec, not about Nethermind's code:

- `RoundTrip`: `decode_encode`. Decoding undoes encoding, so the encoding is injective and
  prefix-free.
- `Canonical`: `encode_decode`, `decode_eq_ok_iff`. The decoder accepts only canonical input:
  `decode b = .ok x` exactly when `encode x = .ok b`.
- `Strict`: the decoder rejects each non-canonical form, whatever bytes follow it: a byte below
  `0x80` with the prefix `0x81`, a length with a leading zero byte, a length below 56 in the long
  form (for strings and for lists), and an input that ends early.
- `Bound`: encoding fails exactly on a payload of `2^64` bytes or more.
- `Scalar`: a scalar decodes exactly from its encoding, so a leading zero byte is rejected.

### Nethermind's code

| Gate | Method | Theorem |
| --- | --- | --- |
| `LengthOfString-scalar` | `RlpCodec.LengthOfString(int)` | `RlpProof.LengthOfPrefixed.correctness` |
| `LengthOfSequence-scalar` | `RlpCodec.LengthOfSequence(int)` | `RlpProof.LengthOfPrefixed.correctness` |
| `LengthOfBytes-scalar` | `RlpCodec.LengthOf(ReadOnlySpan<byte>)` | `RlpProof.LengthOfBytes.correctness` |
| `LengthOfLength-scalar` | `RlpWriter.LengthOfLength(int)` | `RlpProof.LengthOfLength.correctness` |

`LengthOfString` and `LengthOfSequence` forward to `LengthOfPrefixed`, whose contract
`Gates/LengthOfPrefixed/Contract.lean` proves, so one proof, `Gates/LengthOfPrefixed.lean`, serves
the two gates. It proves that for every `length` from 0 to `int.MaxValue - 5` the method returns
`length + prefixSize length`, the size of the encoding of a payload of `length` bytes, and leaves
memory unchanged. `Prefix.lean` relates `prefixSize` to EthLib: `lengthPrefix` writes exactly
`prefixSize length` bytes (`lengthPrefix_ok_size`), so `encodeBytes` of a byte string other than
a single byte below `0x80` has `prefixSize n + n` bytes (`encodeBytes_ok_size`). The ladder of
comparisons the method runs equals `prefixSize` below `2^32` (`prefixLadder_eq`).

Assumptions, as preconditions of the contract:

- `length ≤ int.MaxValue - 5`. Above it, the checked sum overflows and the method throws
  `OverflowException`. A negative length throws `ArgumentOutOfRangeException`. Neither case is
  covered.
- The caller's memory holds the string literal `"length"`, which `ThrowIfNegative` takes as its
  parameter name. LeanCIL models string literals as objects that the caller binds.

`Gates/LengthOfBytes.lean` proves that `LengthOf(ReadOnlySpan<byte>)` returns `encodedSize` of
the span's bytes for every read-only span of up to `int.MaxValue - 5` bytes, under the same literal
assumption, calling `LengthOfString` through its proved contract. `encodeBytes_ok_encodedSize`
shows that `encodedSize` is the size of EthLib's `encodeBytes`: one byte below `0x80` is its own
encoding, and any other string is its prefix and itself.

`Gates/LengthOfLength.lean` proves that `RlpWriter.LengthOfLength` returns EthLib's `byteLength`
of its argument, read as a `uint`, for every 32-bit argument, with no precondition.
`LeadingZeros.lean` relates LeanCIL's `leadingZeros` to `Nat.log2`, so that
`4 - LeadingZeroCount(x) / 8` is `byteLength x` (`lengthOfLength_eq`).

The axioms of every gate are `propext`, `Classical.choice` and `Quot.sound`.

## Spec and vectors

EthLib is [ethereum/EthLib](https://github.com/ethereum/EthLib) at `c30c67f` (CC0), the Lake
dependency pinned in `verification/README.md`. This target uses
`Serialization/Proofs/Rlp/{Bound,Bytes,Canonical,Encode,Item,Loops,RoundTrip,Scalar,Strict}` and the
modules they import, through `Specs/EthLib.lean`.

EthLib's own suite (`bindings/python/tests/rlp/`, run by its CI at `c30c67f`) checks the 28 valid
and 26 invalid RLP tests of ethereum/tests at `c67e485`, and its `RoundTrip` and `Canonical` proofs
cover the round trip. `RlpVectors.lean` adds what that suite does not run: a differential check
against `ethereum_rlp` 0.1.6, the RLP of execution-specs. `RlpVectors.py` generates 400 random
inputs, most of them mutated encodings of random items, which EthLib's `decode` must accept or reject
as `ethereum_rlp` does, with the same item. Two negative controls check that a changed expected
value makes each predicate false.

## Not covered

At the LeanCIL pin, none of `RlpReader`, the decoder of every P2P message and RPC transaction,
can be extracted:

| Method | Blocker |
| --- | --- |
| `RlpReader` instance methods (`ReadBytes`, `ReadIntegerBytes`, `ReadEncodedItem`, `SkipItem`, `EnterSequence`, `ExitSequence`, `CountItems`, `HasNext`) | the `ReadOnlySpan<byte>` field of a ref struct; generic calls over `OnFlag`'s static abstract `IsActive` |
| `RlpReader` static helpers (`ReadLongLength`, `ReadMultiByteLength`, `ReadLongBytesStart`, `ReadLongListLength`) and every throw helper | a thrown `RlpReaderException`, an exception class of Nethermind's own; messages built with `DefaultInterpolatedStringHandler` |
| `Rlp.Encode(ReadOnlySpan<byte>, Span<byte>)`, `Rlp.LengthOf*`, `Rlp.LengthOfLength` | `Nethermind.Core.Extensions.Bytes`: static initialisation in a referenced assembly, which `gates.json` cannot pin |

`RlpWriter.WriteLongPrefix` and `WriteBigEndian` extract. `WriteBigEndian` assigns its `ulong` parameter (`starg 1`) and also takes the
address of its `Span<byte>` parameter (`ldarga 0`). `bind_entry ... allocating` cannot set up a
frame whose span parameter home comes before a numeric parameter home: it rewrites numeric homes
with `makeParameterHomes_cons_of_makeLocal`, which only matches when the numeric home comes first
in the list. Without that entry, neither the loop of `WriteBigEndian` nor `WriteLongPrefix`, which
calls it, can be stepped.

So the round trip, the rejection of non-canonical input and the absence of faults are proved of
the spec only. Proving them of `RlpReader` needs those LeanCIL capabilities.
