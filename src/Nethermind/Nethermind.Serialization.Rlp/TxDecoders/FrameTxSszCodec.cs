// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp.TxDecoders;

/// <summary>The SSZ serialization of the EIP-8141 <c>Transaction</c> of EIPs#12845, the frame transaction's
/// EIP-2718 <c>TransactionPayload</c>.</summary>
/// <remarks>
/// A proof frame keeps <c>key || msg || proof</c> as its <see cref="TxFrame.Data"/>; on the wire its data is
/// <c>key || msg || len(proof)</c> and its proof lies in <c>tx.proofs</c>, in frame order. No target is the zero address.
/// The reader accepts only canonical serializations, so a decoded transaction encodes back to the same bytes.
/// </remarks>
public static class FrameTxSszCodec
{
    private const int OffsetLength = sizeof(uint);
    private const int WordLength = 32;
    private const byte Selector = 0x01;
    private const int TransactionFixedLength = 2 * OffsetLength;
    private const int PayloadFixedLength = WordLength + OffsetLength + sizeof(ulong) + Address.Size + OffsetLength + 2 * WordLength + OffsetLength;
    private const int FrameFixedLength = 2 + Address.Size + 2 * sizeof(ulong) + WordLength + OffsetLength;
    private const int DataLimit = 30 * 1024 * 1024;

    /// <summary>The length of the serialization of <paramref name="transaction"/>.</summary>
    public static int GetLength(Transaction transaction)
    {
        int length = TransactionFixedLength + 1 + PayloadFixedLength
            + (transaction.NonceKeys?.Length ?? 0) * WordLength
            + (transaction.BlobVersionedHashes?.Length ?? 0) * Hash256.Size;
        foreach (TxFrame frame in transaction.Frames ?? [])
        {
            length += OffsetLength + 1 + FrameFixedLength + WireDataLength(frame);
            if (frame.HasSszProof) length += OffsetLength + frame.Proof.Length;
        }

        return length;
    }

    /// <summary>Serializes <paramref name="transaction"/>, a frame transaction, into <paramref name="destination"/>, which is
    /// <see cref="GetLength"/> bytes long.</summary>
    public static void Write(Transaction transaction, Span<byte> destination)
    {
        TxFrame[] frames = transaction.Frames ?? [];
        UInt256[] nonceKeys = transaction.NonceKeys ?? [];
        byte[]?[] blobHashes = transaction.BlobVersionedHashes ?? [];

        int framesLength = 0;
        foreach (TxFrame frame in frames) framesLength += OffsetLength + 1 + FrameFixedLength + WireDataLength(frame);
        int noncesLength = nonceKeys.Length * WordLength;
        int payloadLength = 1 + PayloadFixedLength + noncesLength + framesLength + blobHashes.Length * Hash256.Size;

        WriteOffset(destination, TransactionFixedLength);
        WriteOffset(destination[OffsetLength..], TransactionFixedLength + payloadLength);

        Span<byte> payload = destination.Slice(TransactionFixedLength, payloadLength);
        payload[0] = Selector;
        Span<byte> body = payload[1..];
        ((UInt256)(transaction.ChainId ?? 0)).ToLittleEndian(body[..WordLength]);
        WriteOffset(body[32..], PayloadFixedLength);
        BinaryPrimitives.WriteUInt64LittleEndian(body[36..], (ulong)transaction.Nonce);
        (transaction.SenderAddress ?? ThrowMissingSender()).Bytes.CopyTo(body[44..]);
        WriteOffset(body[64..], PayloadFixedLength + noncesLength);
        transaction.MaxFee.ToLittleEndian(body.Slice(68, WordLength));
        transaction.GasPrice.ToLittleEndian(body.Slice(100, WordLength));
        WriteOffset(body[132..], PayloadFixedLength + noncesLength + framesLength);

        int position = PayloadFixedLength;
        foreach (UInt256 key in nonceKeys)
        {
            key.ToLittleEndian(body.Slice(position, WordLength));
            position += WordLength;
        }

        WriteFrames(frames, body.Slice(position, framesLength));
        position += framesLength;

        foreach (byte[]? hash in blobHashes)
        {
            if (hash is not { Length: Hash256.Size }) ThrowInvalidVersionedHash();
            hash.CopyTo(body[position..]);
            position += Hash256.Size;
        }

        WriteProofs(frames, destination[(TransactionFixedLength + payloadLength)..]);
    }

    /// <summary>The serialization of <paramref name="transaction"/>.</summary>
    public static byte[] Write(Transaction transaction)
    {
        byte[] bytes = new byte[GetLength(transaction)];
        Write(transaction, bytes);
        return bytes;
    }

    /// <summary>Deserializes the frame transaction <paramref name="serialization"/> into <paramref name="transaction"/>.</summary>
    /// <exception cref="RlpReaderException">The serialization is malformed, not canonical, or past an allocation bound.</exception>
    public static void Read(Transaction transaction, ReadOnlySpan<byte> serialization)
    {
        if (serialization.Length < TransactionFixedLength) ThrowMalformed("transaction is truncated");
        if (ReadOffset(serialization) != TransactionFixedLength) ThrowMalformed("payload offset");
        int proofsOffset = ReadOffset(serialization[OffsetLength..]);
        if (proofsOffset < TransactionFixedLength || proofsOffset > serialization.Length) ThrowMalformed("proofs offset");

        TxFrame[] frames = ReadPayload(transaction, serialization[TransactionFixedLength..proofsOffset]);
        transaction.Frames = AttachProofs(frames, serialization[proofsOffset..]);
        transaction.DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(transaction.MaxFee, FrameTxValidation.TotalGasLimit(transaction.Frames));
        transaction.GasLimit = FrameTxValidation.TotalGasLimit(transaction.Frames);
        if (transaction.NonceKeys is not null) transaction.FrameCalldataStats = FrameTxNonceCalldata.Measure(transaction);
    }

    private static int WireDataLength(TxFrame frame) => frame.HasSszProof ? TxFrame.SszProofFrameDataLength : frame.Data.Length;

    private static void WriteFrames(TxFrame[] frames, Span<byte> destination)
    {
        int position = frames.Length * OffsetLength;
        for (int i = 0; i < frames.Length; i++)
        {
            TxFrame frame = frames[i];
            WriteOffset(destination[(i * OffsetLength)..], position);
            Span<byte> element = destination[position..];
            element[0] = Selector;
            Span<byte> fields = element[1..];
            fields[0] = (byte)frame.Mode;
            fields[1] = (byte)frame.Flags;
            (frame.Target ?? Address.Zero).Bytes.CopyTo(fields[2..]);
            BinaryPrimitives.WriteUInt64LittleEndian(fields[22..], frame.ExecutionGasLimit);
            BinaryPrimitives.WriteUInt64LittleEndian(fields[30..], frame.StateGasLimit);
            frame.Value.ToLittleEndian(fields.Slice(38, WordLength));
            WriteOffset(fields[70..], FrameFixedLength);
            Span<byte> data = fields[FrameFixedLength..];
            if (frame.HasSszProof)
            {
                frame.Data.Span[..TxFrame.ClaimLength].CopyTo(data);
                BinaryPrimitives.WriteUInt32BigEndian(data[TxFrame.ClaimLength..], (uint)frame.Proof.Length);
            }
            else
            {
                frame.Data.Span.CopyTo(data);
            }

            position += 1 + FrameFixedLength + WireDataLength(frame);
        }
    }

    private static void WriteProofs(TxFrame[] frames, Span<byte> destination)
    {
        int count = 0;
        foreach (TxFrame frame in frames) if (frame.HasSszProof) count++;

        int position = count * OffsetLength;
        int index = 0;
        foreach (TxFrame frame in frames)
        {
            if (!frame.HasSszProof) continue;
            WriteOffset(destination[(index++ * OffsetLength)..], position);
            frame.Proof.Span.CopyTo(destination[position..]);
            position += frame.Proof.Length;
        }
    }

    private static TxFrame[] ReadPayload(Transaction transaction, ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 1 + PayloadFixedLength) ThrowMalformed("payload is truncated");
        if (payload[0] != Selector) ThrowMalformed("payload selector");
        ReadOnlySpan<byte> body = payload[1..];

        if (body[8..WordLength].IndexOfAnyExcept((byte)0) >= 0) ThrowMalformed("chain id exceeds uint64");
        int noncesOffset = ReadOffset(body[32..]);
        int framesOffset = ReadOffset(body[64..]);
        int blobsOffset = ReadOffset(body[132..]);
        if (noncesOffset != PayloadFixedLength || framesOffset < noncesOffset || blobsOffset < framesOffset || blobsOffset > body.Length)
            ThrowMalformed("payload offsets");

        transaction.Type = TxType.FrameTx;
        transaction.ChainId = BinaryPrimitives.ReadUInt64LittleEndian(body);
        UInt256[] nonceKeys = ReadWords(body[noncesOffset..framesOffset], Eip8250Constants.MaxNonceKeys, "nonce keys");
        transaction.NonceKeys = nonceKeys.Length == 0 ? null : nonceKeys;
        transaction.Nonce = BinaryPrimitives.ReadUInt64LittleEndian(body[36..]);
        transaction.SenderAddress = new Address(body.Slice(44, Address.Size));
        transaction.MaxFee = new UInt256(body.Slice(68, WordLength));
        transaction.GasPrice = new UInt256(body.Slice(100, WordLength));
        transaction.MaxFeePerBlobGas = null;
        transaction.BlobVersionedHashes = ReadVersionedHashes(body[blobsOffset..]);

        return ReadFrames(body[framesOffset..blobsOffset]);
    }

    private static UInt256[] ReadWords(ReadOnlySpan<byte> bytes, int limit, string name)
    {
        if (bytes.Length % WordLength != 0) ThrowMalformed(name);
        int count = bytes.Length / WordLength;
        if (count > limit) ThrowMalformed($"{name} exceed {limit}");
        UInt256[] words = new UInt256[count];
        for (int i = 0; i < words.Length; i++) words[i] = new UInt256(bytes.Slice(i * WordLength, WordLength));
        return words;
    }

    private static byte[][] ReadVersionedHashes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length % Hash256.Size != 0) ThrowMalformed("blob versioned hashes");
        int count = bytes.Length / Hash256.Size;
        if (count > ShardBlobNetworkWrapperRlp.BlobCountLimit) ThrowMalformed($"blob versioned hashes exceed {ShardBlobNetworkWrapperRlp.BlobCountLimit}");
        if (count == 0) return [];
        byte[][] hashes = new byte[count][];
        for (int i = 0; i < hashes.Length; i++) hashes[i] = bytes.Slice(i * Hash256.Size, Hash256.Size).ToArray();
        return hashes;
    }

    private static TxFrame[] ReadFrames(ReadOnlySpan<byte> bytes)
    {
        int count = ReadElementCount(bytes, Eip8141Constants.MaxFrames, "frames");
        TxFrame[] frames = new TxFrame[count];
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> element = Element(bytes, i, count);
            if (element.Length < 1 + FrameFixedLength) ThrowMalformed("frame is truncated");
            if (element[0] != Selector) ThrowMalformed("frame selector");
            ReadOnlySpan<byte> fields = element[1..];
            if (ReadOffset(fields[70..]) != FrameFixedLength) ThrowMalformed("frame data offset");
            ReadOnlySpan<byte> data = fields[FrameFixedLength..];
            if (data.Length > DataLimit) ThrowMalformed($"frame data exceeds {DataLimit} bytes");

            ReadOnlySpan<byte> target = fields.Slice(2, Address.Size);
            frames[i] = new TxFrame(
                (FrameMode)fields[0],
                (FrameFlags)fields[1],
                target.IndexOfAnyExcept((byte)0) < 0 ? null : new Address(target),
                BinaryPrimitives.ReadUInt64LittleEndian(fields[22..]),
                BinaryPrimitives.ReadUInt64LittleEndian(fields[30..]),
                new UInt256(fields.Slice(38, WordLength)),
                data.IsEmpty ? ReadOnlyMemory<byte>.Empty : data.ToArray());
        }

        return frames;
    }

    private static TxFrame[] AttachProofs(TxFrame[] frames, ReadOnlySpan<byte> proofs)
    {
        int count = ReadElementCount(proofs, Eip8141Constants.MaxFrames, "proofs");
        int index = 0;
        for (int i = 0; i < frames.Length; i++)
        {
            TxFrame frame = frames[i];
            if (!frame.IsProof || frame.Data.Length < TxFrame.ClaimLength) continue;
            if (frame.Data.Length != TxFrame.SszProofFrameDataLength) ThrowMalformed("proof frame data must be key || msg || len(proof)");
            if (index == count) ThrowMalformed("one proof per proof frame");

            ReadOnlySpan<byte> proof = Element(proofs, index++, count);
            ReadOnlySpan<byte> wireData = frame.Data.Span;
            if (BinaryPrimitives.ReadUInt32BigEndian(wireData[TxFrame.ClaimLength..]) != (uint)proof.Length) ThrowMalformed("proof length mismatch");

            byte[] data = new byte[TxFrame.ClaimLength + proof.Length];
            wireData[..TxFrame.ClaimLength].CopyTo(data);
            proof.CopyTo(data.AsSpan(TxFrame.ClaimLength));
            frames[i] = new TxFrame(frame.Mode, frame.Flags, frame.Target, frame.ExecutionGasLimit, frame.StateGasLimit, frame.Value, data);
        }

        if (index != count) ThrowMalformed("one proof per proof frame");
        return frames;
    }

    /// <summary>The element count of a list of variable-size elements, checking its offsets.</summary>
    private static int ReadElementCount(ReadOnlySpan<byte> bytes, int limit, string name)
    {
        if (bytes.IsEmpty) return 0;
        if (bytes.Length < OffsetLength) ThrowMalformed($"{name} offsets");
        int first = ReadOffset(bytes);
        if (first == 0 || first % OffsetLength != 0 || first > bytes.Length) ThrowMalformed($"{name} offsets");
        int count = first / OffsetLength;
        if (count > limit) ThrowMalformed($"{name} exceed {limit}");

        int previous = first;
        for (int i = 1; i < count; i++)
        {
            int offset = ReadOffset(bytes[(i * OffsetLength)..]);
            if (offset < previous || offset > bytes.Length) ThrowMalformed($"{name} offsets");
            previous = offset;
        }

        return count;
    }

    private static ReadOnlySpan<byte> Element(ReadOnlySpan<byte> bytes, int index, int count)
    {
        int start = ReadOffset(bytes[(index * OffsetLength)..]);
        int end = index + 1 == count ? bytes.Length : ReadOffset(bytes[((index + 1) * OffsetLength)..]);
        return bytes[start..end];
    }

    private static int ReadOffset(ReadOnlySpan<byte> bytes)
    {
        uint offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes);
        if (offset > int.MaxValue) ThrowMalformed("offset");
        return (int)offset;
    }

    private static void WriteOffset(Span<byte> destination, int offset) => BinaryPrimitives.WriteUInt32LittleEndian(destination, (uint)offset);

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowMalformed(string what) =>
        throw new RlpReaderException($"Invalid {nameof(TxType.FrameTx)} SSZ encoding: {what}");

    [DoesNotReturn, StackTraceHidden]
    private static Address ThrowMissingSender() =>
        throw new ArgumentException($"{nameof(TxType.FrameTx)} must carry a sender, a fixed 20 bytes in SSZ.");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowInvalidVersionedHash() =>
        throw new ArgumentException($"{nameof(Transaction.BlobVersionedHashes)} holds a versioned hash that is not {Hash256.Size} bytes.");
}
