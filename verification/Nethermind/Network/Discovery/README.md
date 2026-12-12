# Discovery

Proofs about the checks that every received discv4 packet and every ENR passes in
`Nethermind.Network.Discovery` and `Nethermind.Network.Enr`, against EthLib's
`EthLib.Networking.Discv4` and `EthLib.Networking.Enr.Record`.

## What is proved

LeanCIL cannot extract any method of `Nethermind.Network.Discovery` or `Nethermind.Network.Enr`
yet (see "Not covered"), so the checks are transcribed into Lean, line by line, and proved
against EthLib. Nothing here is gated.

`Discv4.lean`:

- `acceptsLayout` is the size check of `DiscoveryConnectionsPool` on each datagram (1 to 1280
  bytes) followed by `DiscoveryMsgSerializerBase.PrepareForDeserialization` (at least the hash,
  the signature and the type byte, and the hash equal to Keccak-256 of the bytes after it).
  - `layout_rejects`: a datagram it rejects, EthLib's `Discv4.decode` rejects too.
  - `decode_ok_layout`: a packet that EthLib decodes passes it.
  - `layout_accepts`: after it, EthLib reads the body from the same hash, signature, type byte
    and data as the C#.
- `acceptsExpiry` is `DiscoveryHandler.ValidateMsg` on the expiration, `ExpirationTime - now` in
  `long` arithmetic.
  - `acceptsExpiry_iff`: for any `long` expiration and a clock below 2^62 seconds, it takes exactly
    the expirations from now to an hour from now. The subtraction can wrap only when the expiration
    is far below now, and the wrapped difference is then far above an hour, so it is rejected.
  - `acceptsExpiry_spec`: on a packet's expiration, it holds exactly when EthLib's
    `Packet.expired` is false and the expiration is at most an hour away. An expiration equal to
    now has not expired, in both.
  - `acceptsExpiry_wire`: the same for any expiration below 2^64, read through `DecodeLong`'s
    unchecked `(long)` cast. From 2^63 the cast makes it negative, which the C# rejects as expired
    and EthLib as more than an hour ahead.

`Enr.lean`:

- `recordTooLarge` is `NodeRecordSigner.DeserializeCore`'s `recordRlpLength > 300`, on the length
  of the whole record item, prefix included.
  - `decode_tooLarge`: a record it rejects, EthLib's `Enr.decode` rejects for its size.
  - `decode_ok_size`: a record that EthLib decodes passes it.

Axioms: `propext`, `Classical.choice`, `Quot.sound`.

## Assumed contracts

| Native | Called through | Contract |
| --- | --- | --- |
| Keccak-256 | `ValueKeccak.Compute` | EthLib's `keccak256` |

The signature, the packet bodies and the ENR entries are not modelled.

## Transcription

| C# | Lean |
| --- | --- |
| `DiscoveryConnectionsPool`: `receivedBytes is 0 or > MaxPacketSize` | the first test of `acceptsLayout` |
| `PrepareForDeserialization`: `msg.Length < DataOffset`, `mdc != computedMdc` | the other two |
| `DiscoveryHandler.ValidateMsg`: `timeToExpire < 0`, `timeToExpire > MaxFutureExpirationOffset.TotalSeconds` | `acceptsExpiry`, with `wrapSub` for `long` subtraction |
| `NodeRecordSigner.DeserializeCore`: `recordRlpLength > 300` | `recordTooLarge` |
| `MaxPacketSize`, `DataOffset`, `MaxFutureExpirationOffset`, the 300 | `maxPacketSize` (`maxPacketSize_eq`), `dataOffset` (`dataOffset_eq`), `maxFutureExpiration`, `maxRecordSize` (`maxRecordSize_eq`) |

The transcriptions are bound to the C# by reading and by `Vectors.cs`, which CI does not run: a
later change to these methods leaves the proofs green until they are extracted or `Vectors.cs` is
rerun.

## Vectors

`Vectors.cs -- --write` builds 11 vectors and writes `Vectors.txt` and the `#guard` lines of
`Vectors.lean`: a Ping signed by Nethermind's `PingMsgSerializer`, the same with its hash or its
data changed in one bit, datagrams of 0, 32, 97, 98, 1280 and 1281 bytes with their hash set, and
records of 300 and 301 bytes.

```bash
dotnet run Vectors.cs              # runs the compiled code on Vectors.txt
dotnet run Vectors.cs -- --write   # rebuilds Vectors.txt and the #guard lines
```

`Vectors.lean` checks `acceptsLayout` on every datagram, EthLib's `decode` on each one it rejects
and on the Ping, `recordTooLarge` and EthLib's `Enr.decode` on the records, `acceptsExpiry` on edge
values, and negative controls. `Vectors.cs` runs the datagrams through the size check of
`DiscoveryConnectionsPool` and `PrepareForDeserialization`, and the records through
`NodeRecordSigner.TryDeserialize`; changing one expected value fails it.

## Not covered

`leancil blockers` admits no method of these assemblies:

| Method | Blockers |
| --- | --- |
| `DiscoveryMsgSerializerBase.PrepareForDeserialization` | `ValueHash256`, `ValueKeccak.Compute`, `PublicKey`, the `NetworkingException` constructor, the virtual call on `INodeIdResolver` |
| the `Ping`, `Pong`, `FindNode`, `Neighbors`, `EnrRequest`, `EnrResponse` serializers | the static constructors of `DiscoveryMsgSerializerBase` and `NeighborsMsgSerializer`, `IPEndPoint`, `RlpReader` and its extension calls, the message classes, `Nullable<ulong>` |
| `DiscoveryHandler.ValidateMsg` | the message classes, `ITimestamper`, `EndPoint.Equals` |
| `NodeRecordSigner.DeserializeCore` | `RlpReader`, `NodeRecord` and the static constructor chain of its entries, the `Signature` constructor, exception types |

## Todo

- Gate the layout, expiration and size checks once LeanCIL admits these methods.
- The packet bodies of each type against EthLib's `Packet.ofItems`.
- The ENR entries.
