// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.ObjectPool;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Serialization.Rlp;

[Rlp.SkipGlobalRegistration]
public sealed partial class TxDecoder : TxDecoder<Transaction>
{
    /// <summary>Locates the signed payload inside a transaction's canonical encoding.</summary>
    /// <param name="encoded">The encoding, typed transactions left unwrapped (<see cref="RlpBehaviors.SkipTypedWrapping"/>).</param>
    /// <param name="txType">The transaction's type, whose byte prefixes a typed encoding.</param>
    /// <param name="signedPayload">The signed item bytes: everything the sequence holds before the trailing v/r/s.</param>
    /// <returns><see langword="true"/> when the encoding is a well-formed sequence holding at least the three signature items.</returns>
    /// <remarks>
    /// The signed payload is verbatim wire bytes, so a caller can hash it behind its own sequence header instead of
    /// encoding the transaction a second time. It excludes the type byte, which the caller re-emits, and the EIP-155
    /// chain id triplet a legacy signing payload carries in place of the signature.
    /// Expects bytes that already decoded as a transaction: a length prefix that runs past the end may still throw.
    /// </remarks>
    public static bool TryGetSignedPayload(ReadOnlySpan<byte> encoded, TxType txType, out ReadOnlySpan<byte> signedPayload)
    {
        signedPayload = default;

        // Only the types whose signature is the trailing v/r/s triplet. A frame transaction (EIP-8250) carries
        // per-frame signatures nested inside its payload and elides bytes there when signing, so its signed
        // bytes are not a prefix of its encoding; some custom transaction types are not signed at all.
        if (txType is not (TxType.Legacy or TxType.AccessList or TxType.EIP1559 or TxType.Blob or TxType.SetCode))
        {
            return false;
        }

        if (txType != TxType.Legacy)
        {
            if (encoded.IsEmpty || encoded[0] != (byte)txType) return false;
            encoded = encoded[1..];
        }

        if (encoded.IsEmpty || encoded[0] < Rlp.EmptyListByte) return false;

        // The bytes already decoded as a transaction, so only their extent is read here.
        RlpReader reader = new(encoded);
        RlpReader items = reader.EnterSequence<OffFlag>(out int itemLength);
        if (itemLength != encoded.Length) return false;

        int prefixLength = encoded.Length - items.Remaining;

        // Every type ends with v/y_parity, r and s, so the signed payload ends where the third item from the end begins.
        int signedEnd = -1, secondFromLast = -1, last = -1;
        while (items.HasNext)
        {
            (signedEnd, secondFromLast, last) = (secondFromLast, last, prefixLength + items.BytesRead);
            items.SkipItem<OffFlag>();
        }

        if (signedEnd < 0) return false;

        signedPayload = encoded[prefixLength..signedEnd];
        return true;
    }

    private const int MaxRetainedTransactions = 2_048;
    // Retain reusable gossip and owned block-body transactions across receive/processing threads. This caps lazy retention, not preallocation;
    // PoolPolicy clears payload references before retaining a transaction.
    public static ObjectPool<Transaction> TxObjectPool => field ??= CreateTxObjectPool(new Transaction.PoolPolicy(), MaxRetainedTransactions);

    public static TxDecoder Instance => field ??= Create();

    /// <summary>Creates an independent decoder with the built-in transaction types.</summary>
    public static TxDecoder Create() => new(static () => TxObjectPool.Get());

    private TxDecoder(Func<Transaction> transactionFactory) : base(transactionFactory) { }

    private static partial ObjectPool<Transaction> CreateTxObjectPool(Transaction.PoolPolicy policy, int maxRetained);

    /// <summary>
    /// Gets the block-format length of a pre-encoded CL-format transaction.
    /// Legacy txs use the same format; typed txs are wrapped in an RLP byte string.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int GetWrappedTxLength(TxType type, int clEncodedLength)
        => type == TxType.Legacy ? clEncodedLength : Rlp.LengthOfSequence(clEncodedLength);

    /// <summary>
    /// Writes a pre-encoded CL-format transaction in block format.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void WriteWrappedFormat(ref RlpWriter writer, TxType type, byte[] clEncoded)
    {
        if (type != TxType.Legacy)
            writer.StartByteArray(clEncoded.Length, false);
        writer.WriteEncoded(clEncoded);
    }
}

public sealed class SystemTxDecoder : TxDecoder<SystemTransaction>;
public sealed class GeneratedTxDecoder : TxDecoder<GeneratedTransaction>;

public class TxDecoder<T> : RlpDecoder<T> where T : Transaction, new()
{
    private readonly ITxDecoder?[] _decoders = new ITxDecoder?[Transaction.MaxTxType + 1];

    protected TxDecoder(Func<T>? transactionFactory = null)
    {
        Func<T> factory = transactionFactory ?? (static () => new T());
        // Each type registered here needs an arm in the Decode, EncodeTx and GetLength switches, or it falls back to interface dispatch.
        RegisterDecoder(TxType.Legacy, new LegacyTxDecoder(factory));
        RegisterDecoder(TxType.AccessList, new AccessListTxDecoder(factory));
        RegisterDecoder(TxType.EIP1559, new EIP1559TxDecoder(factory));
        RegisterDecoder(TxType.Blob, new BlobTxDecoder(factory));
        RegisterDecoder(TxType.SetCode, new SetCodeTxDecoder(factory));
        RegisterDecoder(TxType.FrameTx, new FrameTxDecoder(factory));
    }

    public void RegisterDecoder(ITxDecoder decoder) => RegisterDecoder(decoder.Type, decoder);

    public void RegisterDecoder(TxType type, ITxDecoder decoder) => _decoders[(int)type] = decoder;

    private static void ThrowIfLegacy(TxType txType)
    {
        if (txType is TxType.Legacy)
        {
            ThrowLegacyInEnvelope();
        }
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowLegacyInEnvelope() =>
        throw new RlpReaderException("Legacy transactions are not allowed in EIP-2718 Typed Transaction Envelope");

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowEmptyEnvelope() =>
        throw new RlpReaderException("EIP-2718 Typed Transaction Envelope is empty");

    /// <summary>Returns the registered decoder for this transaction type.</summary>
    public ITxDecoder GetDecoder(TxType txType) =>
        _decoders.TryGetByTxType(txType, out ITxDecoder? decoder)
            ? decoder
            : throw new RlpReaderException($"Unknown transaction type {txType}") { Data = { { "txType", txType } } };

    protected override T? DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        T? transaction = null;
        Decode(ref reader, ref transaction, rlpBehaviors);
        return transaction;
    }

    /// <summary>Decodes the next transaction of <paramref name="reader"/> into <paramref name="transaction"/>, or into a new one when it is <see langword="null"/>.</summary>
    /// <param name="source">
    /// The memory that holds the bytes of <paramref name="reader"/>. When it is not empty, the data and the bytes of the
    /// delayed hash refer to it instead of copies, so it must not change while the transaction is in use.
    /// </param>
    /// <remarks>
    /// The envelope reads choose the mode of <see cref="RlpBehaviors.TrustedInput"/> with a branch: a generic method of
    /// this shared generic class would need a run-time lookup per call. The payload decoders choose it once for their reads.
    /// </remarks>
    public void Decode(ref RlpReader reader, ref T? transaction, RlpBehaviors rlpBehaviors = RlpBehaviors.None, Memory<byte> source = default)
    {
        if (reader.TryReadEmptySequence())
        {
            transaction = null;
            return;
        }

        bool trusted = rlpBehaviors.IsTrustedInput();
        byte first = reader.PeekByte();
        bool skipTypedWrapping = (rlpBehaviors & RlpBehaviors.SkipTypedWrapping) != 0;
        if (first >= Rlp.EmptyListByte || (skipTypedWrapping && first > Transaction.MaxTxType))
        {
            RlpReader peek = reader;
            ReadOnlySpan<byte> transactionSequence = trusted ? peek.ReadEncodedItem<OffFlag>() : peek.ReadEncodedItem();
            DecodeTransaction(TxType.Legacy, transactionSequence, ref reader, ref transaction, rlpBehaviors, source);
        }
        else if (skipTypedWrapping)
        {
            TxType txType = (TxType)first;
            ThrowIfLegacy(txType);
            RlpReader rest = reader;
            ReadOnlySpan<byte> transactionSequence = rest.ReadRaw(rest.Remaining);
            reader.ReadRaw(1);
            DecodeTransaction(txType, transactionSequence, ref reader, ref transaction, rlpBehaviors, source);

            if ((rlpBehaviors & RlpBehaviors.AllowExtraBytes) == 0)
            {
                reader.CheckEnd();
            }
        }
        else
        {
            ReadOnlySpan<byte> transactionSequence = trusted ? reader.ReadBytes<OffFlag>() : reader.ReadBytes();
            if (transactionSequence.IsEmpty) ThrowEmptyEnvelope();

            TxType txType = (TxType)transactionSequence[0];
            ThrowIfLegacy(txType);
            RlpReader payload = new(transactionSequence[1..]);
            DecodeTransaction(txType, transactionSequence, ref payload, ref transaction, rlpBehaviors, source);

            if ((rlpBehaviors & RlpBehaviors.AllowExtraBytes) == 0)
            {
                payload.CheckEnd();
            }
        }
    }

    /// <param name="reader">The reader at the payload, after the type byte of a typed transaction.</param>
    internal void DecodeTransaction(TxType txType, ReadOnlySpan<byte> transactionSequence, ref RlpReader reader, ref T? transaction, RlpBehaviors rlpBehaviors, Memory<byte> source)
    {
        Transaction? decodedTransaction = transaction;
        if (decodedTransaction is null && (rlpBehaviors & RlpBehaviors.SkipPooledTransactions) != 0)
            // new T() in shared generic code is a call to Activator.CreateInstance<T>.
            decodedTransaction = typeof(T) == typeof(Transaction) ? new Transaction() : new T();

        ITxDecoder decoder = GetDecoder(txType);

        // The built-in decoders are sealed, so calling them through their own type lets the call be bound and inlined.
        switch ((txType, decoder))
        {
            case (TxType.EIP1559, EIP1559TxDecoder eip1559):
                eip1559.Decode(ref decodedTransaction, transactionSequence, ref reader, source, rlpBehaviors);
                break;
            case (TxType.Legacy, LegacyTxDecoder legacy):
                legacy.Decode(ref decodedTransaction, transactionSequence, ref reader, source, rlpBehaviors);
                break;
            case (TxType.Blob, BlobTxDecoder blob):
                blob.Decode(ref decodedTransaction, transactionSequence, ref reader, source, rlpBehaviors);
                break;
            case (TxType.SetCode, SetCodeTxDecoder setCode):
                setCode.Decode(ref decodedTransaction, transactionSequence, ref reader, source, rlpBehaviors);
                break;
            case (TxType.AccessList, AccessListTxDecoder accessList):
                accessList.Decode(ref decodedTransaction, transactionSequence, ref reader, source, rlpBehaviors);
                break;
            case (TxType.FrameTx, FrameTxDecoder frame):
                frame.Decode(ref decodedTransaction, transactionSequence, ref reader, source, rlpBehaviors);
                break;
            default:
                decoder.Decode(ref decodedTransaction, transactionSequence, ref reader, source, rlpBehaviors);
                break;
        }
        transaction = (T?)decodedTransaction;
    }

    public override void Encode(ref RlpWriter writer, T? item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
        => EncodeTx(ref writer, item, rlpBehaviors, forSigning: false, isEip155Enabled: false, chainId: 0);

    public override byte[] Encode(T? item, RlpBehaviors rlpBehaviors = RlpBehaviors.None) => EncodeTx(item, rlpBehaviors);

    public byte[] EncodeTx(T? item, RlpBehaviors rlpBehaviors = RlpBehaviors.None, bool forSigning = false, bool isEip155Enabled = false, ulong chainId = 0)
    {
        byte[] bytes = new byte[GetLength(item, rlpBehaviors, forSigning, isEip155Enabled, chainId)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        EncodeTx(ref writer, item, rlpBehaviors, forSigning, isEip155Enabled, chainId);
        Rlp.CheckLength(in writer, bytes.Length);
        return bytes;
    }

    /// <summary>Computes the Keccak hash of the encoding that <see cref="EncodeTx(ref RlpWriter, T, RlpBehaviors, bool, bool, ulong)"/> writes.</summary>
    /// <remarks>Encodes to an exact-size stack or pooled buffer, then hashes the buffer once.</remarks>
    [SkipLocalsInit]
    public ValueHash256 ComputeValueHash(T? item, RlpBehaviors rlpBehaviors, bool forSigning, bool isEip155Enabled, ulong chainId)
    {
        const int maxStackLength = 512;
        int length = GetLength(item, rlpBehaviors, forSigning, isEip155Enabled, chainId);
        if (length <= maxStackLength)
        {
            Span<byte> buffer = stackalloc byte[maxStackLength];
            return EncodeAndHash(buffer[..length], item, rlpBehaviors, forSigning, isEip155Enabled, chainId);
        }

        using ArrayPoolSpan<byte> pooled = new(length);
        return EncodeAndHash(pooled, item, rlpBehaviors, forSigning, isEip155Enabled, chainId);
    }

    private ValueHash256 EncodeAndHash(Span<byte> buffer, T? item, RlpBehaviors rlpBehaviors, bool forSigning, bool isEip155Enabled, ulong chainId)
    {
        RlpWriter writer = RlpWriter.ContentWriter(buffer);
        EncodeTx(ref writer, item, rlpBehaviors, forSigning, isEip155Enabled, chainId);
        Rlp.CheckLength(in writer, buffer.Length);
        return ValueKeccak.Compute(buffer);
    }

    /// <summary>
    /// https://eips.ethereum.org/EIPS/eip-2718
    /// </summary>
    public override int GetLength(T? tx, RlpBehaviors rlpBehaviors) => GetLength(tx, rlpBehaviors, forSigning: false, isEip155Enabled: false, chainId: 0);

    public void EncodeTx(ref RlpWriter writer, T? item, RlpBehaviors rlpBehaviors, bool forSigning, bool isEip155Enabled, ulong chainId)
    {
        if (item is null)
        {
            writer.EncodeNullObject();
            return;
        }

        ITxDecoder decoder = GetDecoder(item.Type);

        // The built-in decoders are bypassed for their static encoders, which can be bound and inlined; any other
        // decoder registered for the type still owns its encoding.
        switch ((item.Type, decoder))
        {
            case (TxType.EIP1559, EIP1559TxDecoder):
                EIP1559TxDecoder.EncodeTransaction(item, ref writer, rlpBehaviors, forSigning);
                break;
            case (TxType.Legacy, LegacyTxDecoder):
                LegacyTxDecoder.EncodeTransaction(item, ref writer, forSigning, isEip155Enabled, chainId);
                break;
            case (TxType.Blob, BlobTxDecoder):
                BlobTxDecoder.EncodeTransaction(item, ref writer, rlpBehaviors, forSigning);
                break;
            case (TxType.SetCode, SetCodeTxDecoder):
                SetCodeTxDecoder.EncodeTransaction(item, ref writer, rlpBehaviors, forSigning);
                break;
            case (TxType.AccessList, AccessListTxDecoder):
                AccessListTxDecoder.EncodeTransaction(item, ref writer, rlpBehaviors, forSigning);
                break;
            case (TxType.FrameTx, FrameTxDecoder):
                FrameTxDecoder.EncodeTransaction(item, ref writer, rlpBehaviors, forSigning);
                break;
            default:
                decoder.Encode(item, ref writer, rlpBehaviors, forSigning, isEip155Enabled, chainId);
                break;
        }
    }

    private int GetLength(T? tx, RlpBehaviors rlpBehaviors, bool forSigning, bool isEip155Enabled, ulong chainId)
    {
        if (tx is null)
        {
            return Rlp.LengthOfNull;
        }

        ITxDecoder decoder = GetDecoder(tx.Type);
        return (tx.Type, decoder) switch
        {
            (TxType.EIP1559, EIP1559TxDecoder) => EIP1559TxDecoder.GetTransactionLength(tx, rlpBehaviors, forSigning),
            (TxType.Legacy, LegacyTxDecoder) => LegacyTxDecoder.GetTransactionLength(tx, forSigning, isEip155Enabled, chainId),
            (TxType.Blob, BlobTxDecoder) => BlobTxDecoder.GetTransactionLength(tx, rlpBehaviors, forSigning),
            (TxType.SetCode, SetCodeTxDecoder) => SetCodeTxDecoder.GetTransactionLength(tx, rlpBehaviors, forSigning),
            (TxType.AccessList, AccessListTxDecoder) => AccessListTxDecoder.GetTransactionLength(tx, rlpBehaviors, forSigning),
            (TxType.FrameTx, FrameTxDecoder) => FrameTxDecoder.GetTransactionLength(tx, rlpBehaviors, forSigning),
            _ => decoder.GetLength(tx, rlpBehaviors, forSigning, isEip155Enabled, chainId)
        };
    }
}
