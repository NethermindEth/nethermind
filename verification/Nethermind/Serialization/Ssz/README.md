# SSZ basic types

Proofs about the unsigned-integer readers in `Nethermind.Serialization.Ssz.SszBasicTypeConverters`
against EthLib's SSZ codec (`EthLib.Serialization.Ssz`).

## What is proved

| Gate | Method | Theorem |
| --- | --- | --- |
| `SszUInt16FromSpan-scalar` | `UInt16SszBasicTypeConverter::FromSpan(ReadOnlySpan<byte>)` | `SszProof.UInt16FromSpan.correctness` |
| `SszUInt32FromSpan-scalar` | `UInt32SszBasicTypeConverter::FromSpan(ReadOnlySpan<byte>)` | `SszProof.UInt32FromSpan.correctness` |
| `SszUInt64FromSpan-scalar` | `UInt64SszBasicTypeConverter::FromSpan(ReadOnlySpan<byte>)` | `SszProof.UInt64FromSpan.correctness` |

For a read-only span over the 2, 4 or 8 readable bytes of a field, the method returns without fault
and without changing memory the bytes read little-endian (`byteNumber`). `Spec.lean` proves that
this is the `uintN` EthLib's `deserialize` gives for the same bytes (`deserialize_toSsz`), and each
gate's `returns_deserialize` states it for the value the gate returns.
`Vectors.lean` checks the spec on fixed vectors, with big-endian negative controls. Axioms:
`propext`, `Classical.choice`, `Quot.sound`.

## Assumptions

`BinaryPrimitives.Read*LittleEndian` is LeanCIL's model of it (`binaryTransferInstruction`). The
span holds exactly the field; callers slice it.

## Not covered

- `ToSpan` (the writers), `Int32`/`Int64`, `Byte`, `Boolean` and `UInt128`.
- The array overloads (`FromSpan(span, values)`, `ToSpan(span, values)`).
- Spans longer than the field: `BinaryPrimitives` reads their leading bytes, but the gates take
  a span of exactly the field.
- The generated container codecs for the Engine API and block access list types.
