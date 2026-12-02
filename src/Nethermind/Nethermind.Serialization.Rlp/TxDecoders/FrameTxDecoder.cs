// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp.TxDecoders;

/// <summary>Decodes the EIP-8141 frame transaction payload <c>[chain_id, nonce, sender, frames, fees,
/// blob_versioned_hashes]</c>, where <c>fees = [max_fee, max_priority_fee_per_gas]</c>,
/// with EIP-8250's <c>nonce_keys, nonce_seq</c> in place of <c>nonce</c>.</summary>
/// <remarks>The sender is explicit, so there is no envelope signature or recovery. The payload carries every proof frame
/// without <c>PROOF_READ_FLAG</c> elided, as <see cref="FrameProofForm.Segregated"/>, so its hash, the transaction id, holds
/// whether or not the proofs travel with it. The mempool form is the pooled wrapper
/// <c>[tx_payload, wrapper_version, proofs, blob_sidecar...]</c>, which carries the elided proofs in frame order and,
/// for a blob-carrying transaction, the blob sidecar's fields as the EIP-7594 wrapper lists them after its payload. The wrapper and plain forms are disjoint: a
/// wrapper opens with a list, a plain payload with the <c>chain_id</c> scalar.</remarks>
public sealed class FrameTxDecoder(Func<Transaction>? transactionFactory = null)
    : BaseTxDecoder(TxType.FrameTx, transactionFactory)
{
    private static readonly RlpLimit FramesCountLimit = RlpLimit.For<Transaction>(Eip8141Constants.MaxFrames, nameof(Transaction.Frames));
    private static readonly RlpLimit ProofRlpLimit = RlpLimit.For<TxFrame>((int)30.MiB, nameof(TxFrame.Proof));

    // Decode-side allocation guard only — EIP-7594's per-tx blob limit is far tighter and is
    // enforced by the transaction validator.
    private static readonly RlpLimit BlobVersionedHashesCountLimit = RlpLimit.For<Transaction>(ShardBlobNetworkWrapperRlp.BlobCountLimit, nameof(Transaction.BlobVersionedHashes));

    public override void Decode(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
        ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        try
        {
            DecodeFrameTransaction(ref transaction, transactionSequence, ref reader, source, rlpBehaviors);
        }
        catch (RlpReaderException e) when (e.Message == RlpReader.TruncatedMessage)
        {
            throw new RlpReaderException("RLP data is truncated: frame transaction payload is incomplete.", e);
        }
    }

    private void DecodeFrameTransaction(ref Transaction? transaction, ReadOnlySpan<byte> transactionSequence,
        ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors)
    {
        // The zkEVM guest decodes block bodies only, so it compiles no pooled form.
        if (!ZkEvmFlag.IsActive && (rlpBehaviors & RlpBehaviors.InMempoolForm) != 0)
        {
            bool isWrapper = rlpBehaviors.IsTrustedInput()
                ? DecodeIfPooledWrapper<OffFlag>(ref transaction, ref reader, source, rlpBehaviors)
                : DecodeIfPooledWrapper<OnFlag>(ref transaction, ref reader, source, rlpBehaviors);
            if (isWrapper) return;

            DecodeTransaction<Payload>(ref transaction, transactionSequence, ref reader, source, rlpBehaviors);
            // Only a transaction with nothing to segregate may travel without the pooled wrapper.
            if (transaction is not null && (transaction.CarriesBlobs || FrameTxValidation.HasStrippedProof(transaction))) ThrowMissingWrapper();
            return;
        }

        DecodeTransaction<Payload>(ref transaction, transactionSequence, ref reader, source, rlpBehaviors);
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowShortFeeList() =>
        throw new RlpReaderException($"{nameof(TxType.FrameTx)} fees must hold two items");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowMissingWrapper() =>
        throw new RlpReaderException($"{nameof(TxType.FrameTx)} with segregated proofs or blobs in mempool form must carry the pooled wrapper");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowUnknownWrapperVersion(byte version) =>
        throw new RlpReaderException($"Unknown {nameof(TxType.FrameTx)} pooled wrapper version {version}");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowProofCountMismatch() =>
        throw new RlpReaderException($"{nameof(TxType.FrameTx)} pooled wrapper must carry exactly one proof per elided proof frame");

    [DoesNotReturn, StackTraceHidden]
    private static TxFrame ThrowProofMismatch(int index) =>
        throw new RlpReaderException($"{nameof(TxType.FrameTx)} pooled wrapper proof {index} does not match its elided frame's length or digest");

    private bool DecodeIfPooledWrapper<TCanonicalChecks>(ref Transaction? transaction, ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors)
        where TCanonicalChecks : struct, IFlag
    {
        RlpReader wrapper = reader.EnterSequence<TCanonicalChecks>(out int wrapperLength);
        if (!wrapper.HasNext || !wrapper.IsNextSequence) return false;

        RlpReader peek = wrapper;
        ReadOnlySpan<byte> transactionSequence = peek.ReadEncodedItem<TCanonicalChecks>();

        DecodeTransaction<Payload>(ref transaction, transactionSequence, ref wrapper, source,
            (rlpBehaviors | RlpBehaviors.ExcludeHashes) & ~RlpBehaviors.InMempoolForm);

        byte version = wrapper.DecodeByte<TCanonicalChecks>();
        if (version != Eip8141Constants.PooledWrapperVersion) ThrowUnknownWrapperVersion(version);

        JoinProofs<TCanonicalChecks>(transaction!, ref wrapper);
        if (wrapper.HasNext)
        {
            transaction!.NetworkWrapper = ShardBlobNetworkWrapperRlp.Decode<TCanonicalChecks>(ref wrapper, rlpBehaviors);
        }

        reader.ExitSequence(in wrapper, wrapperLength, rlpBehaviors);

        if ((rlpBehaviors & RlpBehaviors.ExcludeHashes) == 0)
        {
            transaction!.Hash = NetworkPayloadFormHash.Calculate(TxType.FrameTx, transactionSequence);
        }

        return true;
    }

    /// <summary>Re-joins each elided proof frame of <paramref name="transaction"/> with its proof from the wrapper's
    /// <c>proofs</c>, which list them in frame order.</summary>
    private static void JoinProofs<TCanonicalChecks>(Transaction transaction, ref RlpReader wrapper)
        where TCanonicalChecks : struct, IFlag
    {
        RlpReader proofs = wrapper.EnterSequence<TCanonicalChecks>(out int proofsLength);
        TxFrame[] frames = transaction.Frames!;
        TxFrame[]? joined = null;
        for (int i = 0; i < frames.Length; i++)
        {
            if (!frames[i].IsProofStripped) continue;
            if (!proofs.HasNext) ThrowProofCountMismatch();

            ReadOnlySpan<byte> proof = proofs.DecodeByteArraySpan<TCanonicalChecks>(ProofRlpLimit);
            (joined ??= (TxFrame[])frames.Clone())[i] = frames[i].WithProof(proof) ?? ThrowProofMismatch(i);
        }

        if (proofs.HasNext) ThrowProofCountMismatch();
        wrapper.ExitSequence(in proofs, proofsLength);
        if (joined is not null) transaction.Frames = joined;
    }

    private static void DecodePayload<TCanonicalChecks>(Transaction transaction, ref RlpReader reader, Memory<byte> source,
        RlpBehaviors rlpBehaviors) where TCanonicalChecks : struct, IFlag
    {
        // The frames never took the other behaviors.
        RlpBehaviors itemBehaviors = rlpBehaviors & RlpBehaviors.TrustedInput;

        // EIP8141-DEVIATION: the spec allows chain_id < 2^256; decoded as u64, the codebase-wide ChainId width.
        transaction.ChainId = reader.DecodeULong<TCanonicalChecks>();
        transaction.NonceKeys = reader.IsNextSequence ? FrameTxNonceCalldata.DecodeKeys<TCanonicalChecks>(ref reader) : null;
        transaction.Nonce = DecodeNonce<TCanonicalChecks>(ref reader);
        transaction.SenderAddress = reader.DecodeAddress();
        transaction.Frames = DecodeFrames<TCanonicalChecks>(ref reader, source, itemBehaviors);
        RlpReader fees = reader.EnterSequence<TCanonicalChecks>(out int feesLength);
        transaction.MaxFee = fees.DecodeUInt256<TCanonicalChecks>();
        if (!fees.HasNext) ThrowShortFeeList();
        transaction.GasPrice = fees.DecodeUInt256<TCanonicalChecks>(); // max_priority_fee_per_gas
        transaction.DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(transaction.MaxFee, FrameTxValidation.TotalGasLimit(transaction.Frames));
        transaction.MaxFeePerBlobGas = null;
        reader.ExitSequence(in fees, feesLength);
        transaction.BlobVersionedHashes = DecodeVersionedHashes<TCanonicalChecks>(ref reader, BlobVersionedHashesCountLimit);

        // A frame transaction has no gas_limit field; GasLimit carries the sum of frame gas limits so pre-execution
        // consumers reading it do not see ~0 gas. The processor derives the real tx_gas_limit.
        transaction.GasLimit = FrameTxValidation.TotalGasLimit(transaction.Frames);

        if (transaction.NonceKeys is not null)
        {
            transaction.FrameCalldataStats = FrameTxNonceCalldata.Measure(transaction);
        }
    }

    private static TxFrame[] DecodeFrames<TCanonicalChecks>(ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors)
        where TCanonicalChecks : struct, IFlag
    {
        RlpReader items = reader.EnterSequence<TCanonicalChecks>(out int itemLength);
        TxFrame[] frames = new TxFrame[items.CountItems<TCanonicalChecks>(FramesCountLimit)];
        for (int i = 0; i < frames.Length; i++)
        {
            if (items.IsNextItemEmptyList()) ThrowNullArrayElement(i);
            frames[i] = TxFrameDecoder.Decode<TCanonicalChecks>(ref items, source, rlpBehaviors);
            // The payload has one form, FrameProofForm.Segregated, so the transaction id is unique. The zkVM guest's
            // input carries every proof inline instead, as a block's proofs are not part of it.
            if (!ZkEvmFlag.IsActive && frames[i].IsProofStripped != frames[i].IsProofSegregated) ThrowNonSegregatedFrame(i);
        }

        reader.ExitSequence(in items, itemLength);
        return frames;
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowNonSegregatedFrame(int index) =>
        throw new RlpReaderException($"Frame {index} must elide its proof exactly when it is a PROOF frame without PROOF_READ_FLAG");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowNullArrayElement(int index) =>
        throw new RlpReaderException($"Unexpected null array element at index {index}");

    public override void Encode(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors = RlpBehaviors.None,
        bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0) =>
        EncodeTransaction(transaction, ref writer, rlpBehaviors, forSigning);

    public override int GetLength(Transaction transaction, RlpBehaviors rlpBehaviors, bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0) =>
        GetTransactionLength(transaction, rlpBehaviors, forSigning);

    /// <summary>Whether <paramref name="transaction"/> encodes as the pooled wrapper under <paramref name="rlpBehaviors"/>.</summary>
    /// <remarks>Only in mempool form, and only with something to carry: a transaction whose proofs were elided, as one
    /// taken out of a block whose dependency proof was not kept, still serialises, to the plain form that Decode refuses.</remarks>
    private static bool UsesPooledWrapper(Transaction transaction, RlpBehaviors rlpBehaviors, FrameProofForm form) =>
        !ZkEvmFlag.IsActive
        && form == FrameProofForm.Segregated
        && rlpBehaviors.HasFlag(RlpBehaviors.InMempoolForm)
        && !FrameTxValidation.HasStrippedProof(transaction)
        && (transaction.NetworkWrapper is ShardBlobNetworkWrapper || FrameTxValidation.HasSegregatedProof(transaction));

    internal static void EncodeTransaction(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors, bool forSigning) =>
        EncodeTransaction(transaction, ref writer, rlpBehaviors, forSigning ? FrameProofForm.Elided : FrameProofForm.Segregated);

    internal static void EncodeTransaction(Transaction transaction, ref RlpWriter writer, RlpBehaviors rlpBehaviors, FrameProofForm form)
    {
        int payloadContentLength = GetContentLength(transaction, form);
        int payloadSequenceLength = Rlp.LengthOfSequence(payloadContentLength);

        if (!UsesPooledWrapper(transaction, rlpBehaviors, form))
        {
            StartTypedTransaction(ref writer, TxType.FrameTx, payloadSequenceLength, rlpBehaviors);
            RlpSequence sequence = writer.StartSequence(payloadContentLength);
            EncodePayload(transaction, ref writer, form);
            writer.EndSequence(sequence);
            return;
        }

        ShardBlobNetworkWrapper? blobs = transaction.NetworkWrapper as ShardBlobNetworkWrapper;
        int proofsContentLength = GetProofsContentLength(transaction);
        int wrapperContentLength = GetWrapperContentLength(payloadSequenceLength, proofsContentLength, blobs, rlpBehaviors);
        StartTypedTransaction(ref writer, TxType.FrameTx, Rlp.LengthOfSequence(wrapperContentLength), rlpBehaviors);

        RlpSequence wrapperSequence = writer.StartSequence(wrapperContentLength);
        RlpSequence payloadSequence = writer.StartSequence(payloadContentLength);
        EncodePayload(transaction, ref writer, form);
        writer.EndSequence(payloadSequence);
        writer.Encode((ulong)Eip8141Constants.PooledWrapperVersion);
        RlpSequence proofsSequence = writer.StartSequence(proofsContentLength);
        foreach (TxFrame frame in transaction.Frames!)
        {
            if (frame.IsProofSegregated) writer.Encode(frame.Proof.Span);
        }

        writer.EndSequence(proofsSequence);
        if (blobs is not null) ShardBlobNetworkWrapperRlp.Encode(ref writer, blobs, rlpBehaviors);
        writer.EndSequence(wrapperSequence);
    }

    internal static int GetTransactionLength(Transaction transaction, RlpBehaviors rlpBehaviors, bool forSigning) =>
        GetTransactionLength(transaction, rlpBehaviors, forSigning ? FrameProofForm.Elided : FrameProofForm.Segregated);

    internal static int GetTransactionLength(Transaction transaction, RlpBehaviors rlpBehaviors, FrameProofForm form)
    {
        int payloadSequenceLength = Rlp.LengthOfSequence(GetContentLength(transaction, form));

        // GetLength is the pool's sizing call, so it must stay total and Encode must agree with it.
        int bodyLength = UsesPooledWrapper(transaction, rlpBehaviors, form)
            ? Rlp.LengthOfSequence(GetWrapperContentLength(payloadSequenceLength, GetProofsContentLength(transaction),
                transaction.NetworkWrapper as ShardBlobNetworkWrapper, rlpBehaviors))
            : payloadSequenceLength;

        return GetTypedTransactionLength(bodyLength, rlpBehaviors);
    }

    private static int GetWrapperContentLength(int payloadSequenceLength, int proofsContentLength, ShardBlobNetworkWrapper? blobs, RlpBehaviors rlpBehaviors) =>
        payloadSequenceLength
        + Rlp.LengthOf((ulong)Eip8141Constants.PooledWrapperVersion)
        + Rlp.LengthOfSequence(proofsContentLength)
        + (blobs is null ? 0 : ShardBlobNetworkWrapperRlp.GetFieldsLength(blobs, rlpBehaviors));

    private static int GetProofsContentLength(Transaction transaction)
    {
        int length = 0;
        foreach (TxFrame frame in transaction.Frames ?? [])
        {
            if (frame.IsProofSegregated) length += Rlp.LengthOf(frame.Proof.Span);
        }

        return length;
    }

    private static void EncodePayload(Transaction transaction, ref RlpWriter writer, FrameProofForm form)
    {
        writer.Encode(transaction.ChainId ?? 0);
        FrameTxNonceCalldata.Encode(transaction, ref writer);
        writer.Encode(transaction.SenderAddress);
        TxFrameDecoder.Instance.EncodeArray(ref writer, transaction.Frames, form);
        RlpSequence fees = writer.StartSequence(GetFeesContentLength(transaction));
        writer.Encode(transaction.MaxFee);
        writer.Encode(transaction.GasPrice);
        writer.EndSequence(fees);
        EncodeVersionedHashes(ref writer, transaction.BlobVersionedHashes);
    }

    private static void EncodeVersionedHashes(ref RlpWriter writer, byte[]?[]? blobVersionedHashes)
    {
        RlpSequence sequence = writer.StartSequence(GetVersionedHashesContentLength(blobVersionedHashes));
        if (blobVersionedHashes is not null)
        {
            for (int i = 0; i < blobVersionedHashes.Length; i++)
            {
                writer.Encode(blobVersionedHashes[i]);
            }
        }

        writer.EndSequence(sequence);
    }

    private static int GetVersionedHashesLength(byte[]?[]? blobVersionedHashes) =>
        Rlp.LengthOfSequence(GetVersionedHashesContentLength(blobVersionedHashes));

    private static int GetVersionedHashesContentLength(byte[]?[]? blobVersionedHashes)
    {
        if (blobVersionedHashes is null)
        {
            return 0;
        }

        int contentLength = 0;
        for (int i = 0; i < blobVersionedHashes.Length; i++)
        {
            contentLength += Rlp.LengthOf(blobVersionedHashes[i] ?? throw new RlpReaderException($"{nameof(Transaction.BlobVersionedHashes)} contains a null versioned hash."));
        }

        return contentLength;
    }

    private static int GetFeesContentLength(Transaction transaction) =>
        Rlp.LengthOf(transaction.MaxFee) + Rlp.LengthOf(transaction.GasPrice);

    private static int GetContentLength(Transaction transaction, FrameProofForm form) =>
        Rlp.LengthOf(transaction.ChainId ?? 0)
        + FrameTxNonceCalldata.Length(transaction)
        + Rlp.LengthOf(transaction.SenderAddress)
        + TxFrameDecoder.Instance.GetArrayLength(transaction.Frames, form)
        + Rlp.LengthOfSequence(GetFeesContentLength(transaction))
        + GetVersionedHashesLength(transaction.BlobVersionedHashes);

    private readonly struct Payload : ITxPayloadDecoder
    {
        static void ITxPayloadDecoder.DecodePayload<TCanonicalChecks>(Transaction transaction, ref RlpReader reader, Memory<byte> source, RlpBehaviors rlpBehaviors) =>
            FrameTxDecoder.DecodePayload<TCanonicalChecks>(transaction, ref reader, source, rlpBehaviors);

        /// <remarks>A frame transaction carries no envelope signature and no element after its blob versioned hashes.</remarks>
        static void ITxPayloadDecoder.DecodeTrailing<TCanonicalChecks>(Transaction transaction, ref RlpReader reader, RlpBehaviors rlpBehaviors) =>
            ThrowTrailingElement();
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowTrailingElement() => throw new RlpReaderException("frame transaction must not carry a trailing element");
}

/// <summary>
/// <see href="https://eips.ethereum.org/EIPS/eip-8250">EIP-8250</see>'s <c>nonce_calldata</c> —
/// <c>rlp(nonce_keys) || rlp(nonce_seq)</c>, the key sequence being absent on a plain-nonce transaction.
/// </summary>
/// <remarks>Shared by the payload encoder and the intrinsic-gas path, so the charge is priced off exactly the bytes
/// the wire form carries.</remarks>
public static class FrameTxNonceCalldata
{
    private static readonly RlpLimit KeysCountLimit = RlpLimit.For<Transaction>(Eip8250Constants.MaxNonceKeys, nameof(Transaction.NonceKeys));

    public static void Encode(Transaction transaction, ref RlpWriter writer)
    {
        if (transaction.NonceKeys is { } nonceKeys)
        {
            EncodeKeys(nonceKeys, ref writer);
        }

        writer.Encode(transaction.Nonce);
    }

    /// <summary>Writes <c>nonce_keys</c> as a list of integers.</summary>
    public static void EncodeKeys(UInt256[] nonceKeys, ref RlpWriter writer)
    {
        RlpSequence sequence = writer.StartSequence(KeysContentLength(nonceKeys));
        foreach (UInt256 nonceKey in nonceKeys)
        {
            writer.Encode(nonceKey);
        }

        writer.EndSequence(sequence);
    }

    /// <summary>Reads <c>nonce_keys</c> as a list of integers.</summary>
    /// <remarks>Not <c>DecodeArray</c>: it substitutes the default for an empty-list element, turning the wire bytes
    /// <c>c1 c0</c> into the key set <c>[0]</c> instead of rejecting them.</remarks>
    public static UInt256[] DecodeKeys(ref RlpReader reader) => DecodeKeys<OnFlag>(ref reader);

    /// <inheritdoc cref="DecodeKeys(ref RlpReader)"/>
    /// <typeparam name="TCanonicalChecks"><see cref="OnFlag"/> to check the canonical form; <see cref="OffFlag"/> to skip it, for trusted input only.</typeparam>
    [SkipLocalsInit]
    public static UInt256[] DecodeKeys<TCanonicalChecks>(ref RlpReader reader) where TCanonicalChecks : struct, IFlag
    {
        RlpReader items = reader.EnterSequence<TCanonicalChecks>(out int itemLength);
        Span<UInt256> buffer = stackalloc UInt256[Eip8250Constants.MaxNonceKeys];
        int count = 0;
        while (items.HasNext)
        {
            if (count == buffer.Length)
            {
                Rlp.GuardLimit(count + 1, items.Remaining + count + 1, KeysCountLimit);
            }

            buffer[count++] = items.DecodeUInt256<TCanonicalChecks>();
        }

        // An element may not overrun the list's declared content length: without this the under-declared
        // header c1 82 01 2c decodes as [300] just like canonical c3 82 01 2c — two hashes, one signature.
        reader.ExitSequence(in items, itemLength);

        return buffer[..count].ToArray();
    }

    /// <summary>Length in bytes of what <see cref="Encode"/> writes for <paramref name="transaction"/>.</summary>
    public static int Length(Transaction transaction) =>
        (transaction.NonceKeys is { } nonceKeys ? KeysLength(nonceKeys) : 0)
        + Rlp.LengthOf(transaction.Nonce);

    /// <summary>Length in bytes of what <see cref="EncodeKeys"/> writes for <paramref name="nonceKeys"/>.</summary>
    public static int KeysLength(UInt256[] nonceKeys) => Rlp.LengthOfSequence(KeysContentLength(nonceKeys));

    private static int KeysContentLength(UInt256[] nonceKeys)
    {
        int contentLength = 0;
        foreach (UInt256 nonceKey in nonceKeys)
        {
            contentLength += Rlp.LengthOf(nonceKey);
        }

        return contentLength;
    }

    /// <summary>Zero and non-zero byte counts of the priced part of what <see cref="Encode"/> writes,
    /// measured off the encoded bytes so the EIP-8141 calldata charge cannot drift from the wire form.</summary>
    /// <remarks>A non-empty key set with <see cref="Eip8250Constants.MaxNonceSeq"/> prices only the keys: the
    /// single-use sequence is encoded and signed but exempt from data pricing.</remarks>
    public static (int ZeroBytes, int NonZeroBytes) Measure(Transaction transaction)
    {
        bool isSequencePriced = transaction.NonceKeys is not { Length: > 0 } || transaction.Nonce != Eip8250Constants.MaxNonceSeq;
        int length = isSequencePriced ? Length(transaction) : KeysLength(transaction.NonceKeys!);
        // A dynamic stackalloc turns an out-of-range length into an uncatchable stack overflow, and this is
        // public: the keys can reach it from an RPC-built transaction the decoder never bounded.
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, MaxCalldataLength);
        Span<byte> calldata = stackalloc byte[length];
        RlpWriter writer = RlpWriter.ContentWriter(calldata);
        if (isSequencePriced)
        {
            Encode(transaction, ref writer);
        }
        else
        {
            EncodeKeys(transaction.NonceKeys!, ref writer);
        }

        int zeros = calldata.CountZeros();
        return (zeros, length - zeros);
    }

    /// <summary>Upper bound on <c>nonce_calldata</c>: a full set of 32-byte keys (33 bytes each) behind a three-byte
    /// long-form sequence header, plus a nine-byte sequence number.</summary>
    private const int MaxCalldataLength = 3 + Eip8250Constants.MaxNonceKeys * 33 + 9;
}
