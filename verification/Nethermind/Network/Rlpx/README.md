# RLPx

Proofs about the RLPx frame decoder and the Snappy block check of `Nethermind.Network`
(`Nethermind.Network/Rlpx/`) against EthLib's `EthLib.Networking.Rlpx.Frame` and
`EthLib.Networking.Snappy.Block`.

## What is proved

### Gated: the compiled IL

| Gate | Method | Theorem |
| --- | --- | --- |
| `CalculatePadding-scalar` | `Frame::CalculatePadding(int)` | `RlpxProof.CalculatePadding.correctness` |
| `IsWithinSizeLimit-scalar` | `SnappyDecoder::IsWithinSizeLimit(int)` | `RlpxProof.IsWithinSizeLimit.correctness` |

From any well-formed memory, without fault and without changing caller memory:

- `Frame.CalculatePadding` returns `calculatePadding` (`Frame.lean`). `calculatePadding_ofNat`: for
  a size from 0 to 2^31 - 1, that is `(16 - size % 16) % 16`, the padding that `Model.lean` uses
  and that makes EthLib's `paddedSize` (`padded_eq`).
- `SnappyDecoder.IsWithinSizeLimit` returns `isWithinSizeLimit`. `isWithinSizeLimit_eq`: 1 exactly
  when the length, as an `int`, is at most 16 MiB.

### Transcriptions

LeanCIL cannot extract the decoder or the Snappy check yet (see "Not covered"), so they are
transcribed into Lean, line by line, and proved against EthLib.

`Model.lean`, the frame decoder (`ZeroFrameDecoder`, `FrameDecoder`, `FrameMacProcessor`):

- `readFrame_eq`: on every input, the decoder is EthLib's `readFrameAt`, except that after the
  header MAC matches it rejects a size of 0 (`emptyFrame`) or above its cap (`frameTooLarge`). So:
  - the header MAC is checked before the header is decrypted, and the frame MAC before the
    payload is passed on;
  - a frame with either MAC wrong is rejected, and so is a frame whose header or payload
    ciphertext was changed;
  - the payload is read as `size` bytes zero-filled to a multiple of 16.
- `readFrame_ok`: a frame that the decoder passes on is one that EthLib reads, with the same
  payload, MAC state, cipher counter and offset, and a size from 1 to the cap.
- `readFrame_tooLarge`: a header above the cap is rejected before any of the payload is read, so
  no buffer for it is sized from the header. `defaultMaxInboundFrameSize_lt`: the default cap,
  12 MiB, is below the 2^24 - 1 that a header can give.

`Snappy.lean`, the check that runs on every compressed packet before Snappier decompresses it
(`SnappyBlockValidator.IsValid` and its helpers):

- `readLength_eq`: the preamble reader is EthLib's `readPreamble`.
- `elements_eq`: the loop over literals and copies ends with EthLib's output length, or fails
  exactly when EthLib fails.
- `isValid_iff`: `IsValid(block, n)` holds exactly when `n` is at most 16 MiB and EthLib
  decompresses the block to `n` bytes.
- `accepted_bounded`: `SnappyDecoder.TryGetUncompressedLength` passes on only such blocks, with the
  `n` that Snappier reads from the preamble. So a block that reaches Snappier is valid, decompresses
  to the length it declares, and that length is at most 16 MiB, whatever Snappier itself checks.

Axioms: `propext`, `Classical.choice`, `Quot.sound`.

## Assumed contracts

| Native | Called through | Contract |
| --- | --- | --- |
| AES-256, CTR mode (BouncyCastle `SicBlockCipher`) | `FrameCipher.Decrypt` | EthLib's `crypt`, with the stream continuing from the header into the payload |
| AES-256 on one block (BouncyCastle) and Keccak-256 (`KeccakHash`) | `FrameMacProcessor.CheckMac`, `UpdateIngressMac` | EthLib's `macStep` and `frameMacStep` |
| Snappier | `Snappy.GetUncompressedLength`, `Snappy.Decompress` | none: `accepted_bounded` holds for any length it reads, and the proofs say nothing about its output |

## Transcription

| C# | Lean |
| --- | --- |
| `ZeroFrameDecoder.DecodeFrames`, its four states and `TryDecodeInPlace`, on one frame | `readFrame` |
| `FrameDecoder.ReadHeader`: header MAC, decrypt, the 24-bit size, `ThrowZeroSizeFrame`, `ThrowFrameTooLarge` | the header part of `readFrame`, `ReadError.emptyFrame`, `ReadError.frameTooLarge` |
| `FrameDecoder.AbsorbPayload`, `CheckPayloadMac`, `DecryptPayload` | `frameMacStep`, `crypt` (EthLib) |
| the decrypted header and padded payload in the one buffer passed on | the two parts of `readFrame`'s result; `payload` keeps the `size` bytes that `FrameMerger` keeps |
| waiting for more bytes | EthLib's `tooShort` |
| `SnappyBlockValidator.IsValid` | `isValid` |
| `TryReadUncompressedLength` | `readLength` |
| `TryReadLiteral` | `readLiteral` |
| `TryApplyCopy` | `applyCopy` |
| `Frame.BlockSize`, `SnappyParameters.MaxSnappyLength`, `ZeroFrameDecoder.DefaultMaxInboundFrameSize` | `blockSize` (`blockSize_eq`), `maxSnappyLength` (`maxSnappyLength_le`), `defaultMaxInboundFrameSize` |

The transcriptions are bound to the C# by reading and by `Vectors.cs`, which CI does not run: a
later change to these classes leaves the proofs green until they are extracted or `Vectors.cs` is
rerun.

## Vectors

`Vectors.cs -- --write` builds 58 vectors and writes `Vectors.txt` and the `#guard` lines of
`Vectors.lean`:

- 11 frames, encrypted with Nethermind's `FrameCipher` and `FrameMacProcessor` as
  `ZeroFrameEncoder` writes them: padded and whole-block payloads, a payload at the cap, each
  MAC and each ciphertext changed in one bit, two truncations, an empty frame and one over the
  cap, each decoded whole (decrypted in place) and in 16-byte chunks (copied block by block);
- 28 Snappy blocks: three from Snappier, literals with each length width and copies of each offset width by hand, a 1-byte offset
  with high bits in its tag, and
  malformed ones (truncated, trailing bytes, wrong length, literal or copy past the end or the
  declared length, copy offset 0 or before the start, unfinished or out-of-range preambles, a
  declared length over 16 MiB);
- `Frame.CalculatePadding` and `SnappyDecoder.IsWithinSizeLimit` on edge values.

```bash
dotnet run Vectors.cs              # runs the compiled code on Vectors.txt
dotnet run Vectors.cs -- --write   # rebuilds Vectors.txt and the #guard lines
```

`Vectors.lean` checks EthLib and the transcriptions on all of them, and negative controls that must
fail. `Vectors.cs` runs them through the compiled decoder in a DotNetty `EmbeddedChannel` with a
cap of 64 bytes, `SnappyBlockValidator.IsValid`, `Frame.CalculatePadding` and
`SnappyDecoder.IsWithinSizeLimit`; changing one expected value fails it.

## Not covered

`leancil blockers` admits `Frame::CalculatePadding(Int32)`, `SnappyDecoder::IsWithinSizeLimit(Int32)`,
and `SnappyBlockValidator`'s `IsValid`, `TryReadUncompressedLength`, `TryReadLiteral` and
`TryApplyCopy`. The last four are transcribed here rather than gated: their proofs over spans are
still to write. The rest:

| Method | Blockers |
| --- | --- |
| `SnappyDecoder.TryGetUncompressedLength` | `ReadOnlyMemory<byte>`, the `ILogger` parameter, the call into Snappier, the `InvalidFrameException` constructor, `DebugInterpolatedStringHandler` |
| `FrameDecoder.ReadHeader`, `CheckPayloadMac` | virtual calls on `IFrameMacProcessor` and `IFrameCipher` |
| `FrameMacProcessor.CheckMac`, `UpdateIngressMac` | the `KeccakHash` type, BouncyCastle's `IBlockCipher` |
| `ZeroFrameDecoder.DecodeFrames` | DotNetty's `IByteBuffer` and `IChannelHandlerContext`, class instance fields |
| `FrameHeaderReader.ReadFrameHeader`, `ReadHeaderBody`, `ValidateTotalPacketSize` | `Nullable<int>`, `RlpReader` from another assembly, an exception filter, `DefaultInterpolatedStringHandler`, throw helpers |
| `FrameMerger.Read`, `DecodePacketType`, `Reset` | a `Nullable` field address on a class instance, `rethrow`, `RlpReader` |

## Todo

- Gate `SnappyBlockValidator.IsValid` and its helpers on the compiled IL against `isValid`.
- `FrameHeaderReader` and `FrameMerger`: the header data, the context id and the 16 MiB total
  packet size of chunked messages.
- The MAC state across several frames of one stream: `readFrame_ok` gives the state after one
  frame, which is the state the next one starts from.
