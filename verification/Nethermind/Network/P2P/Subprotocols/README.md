# eth and snap wire messages

Proofs about the eth and snap message serializers in
`Nethermind.Network.P2P.Subprotocols`, against EthLib's `EthLib.Execution.Network`
(`Message`, `Status`, `Blocks`, `Snap`).

LeanCIL extracts none of these serializers yet (see "Not covered"), so nothing here is gated. The
proofs are about a Lean transcription of each serializer, written over EthLib's RLP items, and the
transcription is bound to the C# by reading and by `Vectors.cs`.

## What is proved

| Message | C# | Transcription |
| --- | --- | --- |
| Status, eth/64 to eth/68 (0x00) | `Eth.V62.Messages.StatusMessageSerializer` | `status` |
| Status, eth/69 on (0x00) | `Eth.V69.Messages.StatusMessageSerializer69` | `status69` |
| BlockRangeUpdate (0x11) | `Eth.V69.Messages.BlockRangeUpdateMessageSerializer` | `blockRangeUpdate` |
| NewBlockHashes (0x01) | `Eth.V62.Messages.NewBlockHashesMessageSerializer` | `newBlockHashes` |
| GetBlockBodies (0x05) | `Eth.V66.Messages.GetBlockBodiesMessageSerializer` | `getBlockBodies` |
| GetPooledTransactions (0x09) | `Eth.V66.Messages.GetPooledTransactionsMessageSerializer` | `getPooledTransactions` |
| GetReceipts (0x0f), eth/66 to eth/69 | `Eth.V66.Messages.GetReceiptsMessageSerializer` | `getReceipts` |
| GetBlockAccessLists (0x12) | `Eth.V71.Messages.GetBlockAccessListsMessageSerializer` | `getBlockAccessLists` |
| snap GetAccountRange (0x00) | `Snap.V1.Messages.GetAccountRangeMessageSerializer` | `getAccountRange` |

Each message is a Lean structure of its C# field types (`byte`, `ulong`, `UInt256`, hashes). For
each one:

- Exactly what is read (`status_eq_ok_iff`, `status69_eq_ok_iff`, `blockRangeUpdate_eq_ok_iff`,
  `newBlockHashes_eq_ok_iff`, `getBlockBodies_eq_ok_iff` and the other requests,
  `getAccountRange_eq_ok_iff`): the deserializer reads a message `m` from an item if and only if
  the item is the one Nethermind writes for `m`, plus any fields after the last one where the C#
  calls `ExitSequenceIgnoringRest` (Status, its fork id, BlockRangeUpdate and GetAccountRange).
  NewBlockHashes entries and the eth/66 request envelope take no extra field. So every malformed
  item is rejected: a wrong field count, a byte string for a list or a list for a byte string, a
  hash that is not 32 bytes, a non-canonical scalar, or one too long for its C# type.
- Round trip (`status_serializeWith`, `status69_serializeWith`, `blockRangeUpdate_serializeWith`,
  `request_hashList_serialize`, `getAccountRange_serialize`): the deserializer reads back what the
  serializer writes. GetAccountRange reads it back with its defaults written out: a missing limit
  as `Keccak.MaxValue`, and a `ResponseBytes` of 0 as 1,000,000 (`normalize`).
- The serializer writes EthLib's item (`serialize_eq`, `announcements_eq`, `serializeRequest_eq`).
- Agreement with EthLib: Nethermind reads every message EthLib reads whose fields fit the C# types,
  as the same message (`status_of_spec`, `status69_of_spec`, `blockRangeUpdate_of_spec`,
  `newBlockHashes_eq_ok_iff`, the request iffs); and EthLib reads what Nethermind writes
  (`spec_status`, `spec_status69`, `spec_getAccountRange`). For GetAccountRange,
  `getAccountRange_spec_toItem` says Nethermind reads EthLib's item of every request whose budget
  fits 64 bits; that EthLib reads no other item as the request is EthLib's own theorem, in a module
  that does not build at the pin (see below).
- Limits before allocation (`listOf_over_limit`, `request_hashList_over_limit`,
  `length_le_of_listOf`): a sequence of more items than its limit is rejected by its count alone,
  before any item is decoded and before the array is allocated, and every list returned fits the
  limit. The limits are `MaxBodyHashesPerRequest` (1,024) for GetBlockBodies,
  `GethSyncLimits.MaxBodyFetch` (128) for GetBlockAccessLists, and `MaxHashesFetch` (16,384) for
  NewBlockHashes, GetPooledTransactions and GetReceipts. EthLib sets no limit, so these are the
  only messages EthLib reads that Nethermind rejects within the C# types.
- `deserialize_of_encode`: on bytes, a deserializer reads the RLP encoding of an item as it reads
  the item; `CheckEnd` rejects any byte after it.

Status on eth/68 without a fork id: `StatusMessageSerializer` reads five fields as a Status with no
fork id, which EthLib rejects; `ProtocolValidator` then disconnects the peer. `status_eq_ok_iff`
states it.

Axioms: `propext`, `Classical.choice`, `Quot.sound`.

## EthLib modules

EthLib's network proofs (`EthLib.Execution.Proofs.Network.Message`, `.Snap`, `.Blocks`) do not
build at the pinned EthLib on Lean 4.35: they import `EthLib.Serialization.Proofs.Rlp.Encodings`,
which needs Batteries, and `EthLib.Execution.Proofs.Trie.Root`. So these proofs import EthLib's
network definitions, its RLP codec proofs and its Status proofs, and prove again the three EthLib
lemmas they need from the rest: the envelope round trip and its converse (`envelope_readEnvelope`,
`readEnvelope_eq_ok_iff`), the lawful codec of `BlockAnnouncement`, and GetAccountRange reading
back (`ofItem_getAccountRange`).

## Model of the reader

The deserializers read with `FluentRlp.RlpReader` and `RlpReaderExtensions`; `Reader.lean` models
each primitive by the EthLib codec that accepts the same items (the table at its head). The model
rejects with `ReadError`: `rlp` for `RlpReaderException`, `limit` for its subclass
`RlpLimitException`. Which exception and message is not modelled.

`RlpReader`'s byte-level parsing is not modelled either: `deserialize` stands for it with EthLib's
`decode`, which is not proved equal to it. The two differ on items that `ExitSequenceIgnoringRest`
skips. That call reads only their headers, so the C# accepts a skipped item whose payload is not
RLP (such as `c28101`), which `decode` rejects. `deserialize` is stricter there, and
`deserialize_of_encode` goes in one direction only. The vector `status69_trailing_invalid_payload`
pins the C# behaviour.

The transcription is bound to the C# by reading and by `Vectors.cs`, which CI does not run: a
later change to a serializer leaves the proofs green until it is extracted or `Vectors.cs` is
rerun.

## Vectors

`Vectors.py` writes `Vectors.txt` and `Vectors.lean`: 47 messages, valid and malformed, each with
the bytes Nethermind and EthLib write back for what they read from it, or `-` for a rejection.

```bash
python3 Vectors.py              # writes Vectors.txt and Vectors.lean
python3 Vectors.py --nethermind # also runs Vectors.cs
```

`Vectors.lean` checks both columns against the transcription and EthLib with `#guard` (for
`status69_trailing_invalid_payload`, the transcription's stricter rejection instead), each count
limit at its bound and one past it, and six negative controls that must fail. `Vectors.cs` runs
the compiled serializers on every vector, requires every rejection to be an `RlpReaderException`,
and checks what they write back; changing one expected column fails it.

## Not covered

`leancil blockers` on the Release `Nethermind.Network.dll` admits none of the 221 serializer
methods of `Eth` and `Snap`. The blockers, with the number of those methods each affects:

| Blocker | Methods |
| --- | --- |
| message classes derive from `MessageBase` in `Nethermind.Network.Core`, an unsupported class instance type; its constructor | 176; 57 |
| calls into `Nethermind.Serialization.Rlp.Rlp` | 95 |
| `callvirt` without an adjacent concrete constrained receiver | 94 |
| the `RlpReader` ref struct: as an imported aggregate local without a pinned typed interface, as an imported byref layout `RlpReader&`, and calls to it and `RlpReaderExtensions` | 64; 54; 63 and 63 |
| `RlpLimit`, and `Nullable<RlpLimit>` and its constructor | 52; 14 and 48 |
| calls to `RlpWriter` and `RlpWriterExtensions`; `RlpWriter` locals | 41 and 40; 29 |
| `RlpSequence` | 37 |
| `Hash256`, `ValueHash256` (type, locals, arrays) | 37; 12, 22 and 11 |
| `ldind.ref` | 32 |
| `IByteArrayList` | 28 |
| the virtual `SnapMessageBase.get_RequestId` | 26 |
| `rethrow` | 25 |
| `System.Random` fields and its virtual `Next` | 23 |
| members of an open generic type | 18 |
| `DefaultInterpolatedStringHandler`; the `RlpReaderException(string)` constructor | 17; 17 |
| `Memory<byte>` and `Memory.get_Span` | 17 and 15 |
| `IDisposable.Dispose` called virtually; `IOwnedReadOnlyList<T>` of `ValueHash256`, `Hash256` and `TxReceipt[]` | 16; 16, 13 and 14 |
| static constructors of `ReceiptsMessageSerializer` and `TransactionsMessageSerializer` | 15 and 14 |
| `IMemoryOwner<byte>` | 14 |
| `UInt256` locals; `NetworkBlockReceipts`; calls to `ForkId` | 13 each |
| the assembly reference `Nethermind.Serialization.Rlp`, not pinned | 12 |

`RlpReader` itself does not extract: a `ReadOnlySpan<byte>` field of a ref struct, generic
`OnFlag.IsActive` calls, and `RlpReaderException`s thrown with interpolated messages.

Other eth and snap messages, and the transactions, headers, bodies and receipts inside them, are
not covered here.
