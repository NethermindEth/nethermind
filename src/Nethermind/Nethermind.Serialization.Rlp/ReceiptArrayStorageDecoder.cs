// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.FluentRlp;
using System;
using System.Diagnostics;
using System.IO;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Nethermind.Serialization.Rlp;

[Rlp.SkipGlobalRegistration]
public sealed class ReceiptArrayStorageDecoder(bool compactEncoding = true, bool storeTxHashes = true) : RlpDecoder<TxReceipt[]>
{
    public static readonly ReceiptArrayStorageDecoder Instance = new();

    /// <summary>Writes compact receipts with the <see cref="CompactEncoding"/> marker only, which earlier versions read.</summary>
    public static readonly ReceiptArrayStorageDecoder WithoutTxHashes = new(compactEncoding: true, storeTxHashes: false);

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicConstructors, typeof(ReceiptArrayStorageDecoder))]
    public ReceiptArrayStorageDecoder() : this(true, true) { }

    private static readonly ReceiptStorageDecoder Decoder = new();

    public const int CompactEncoding = 127;

    /// <summary>
    /// Compact receipts preceded by an RLP string of the block's transaction hashes in transaction order, so that
    /// log queries do not read the block body to recover them. The rest of the value equals the
    /// <see cref="CompactEncoding"/> value without its marker.
    /// </summary>
    public const int CompactEncodingWithTxHashes = 126;

    public override int GetLength(TxReceipt[]? items, RlpBehaviors rlpBehaviors)
    {
        if (items is null || items.Length == 0)
        {
            return 1;
        }

        int contentLength = GetContentLength(items, rlpBehaviors);
        if (compactEncoding && (rlpBehaviors & RlpBehaviors.Storage) != 0)
        {
            int txHashesLength = WritesTxHashes(items) ? Rlp.LengthOfByteString(items.Length * Hash256.Size, byte.MaxValue) : 0;
            return Rlp.LengthOfSequence(contentLength - 1) + 2 + txHashesLength;
        }

        return Rlp.LengthOfSequence(contentLength);
    }

    private int GetContentLength(TxReceipt[] items, RlpBehaviors rlpBehaviors)
    {
        if (compactEncoding && (rlpBehaviors & RlpBehaviors.Storage) != 0)
        {
            IRlpDecoder<TxReceipt> compactDecoder = GetCompactDecoder();
            int totalLength = 0;
            for (int i = 0; i < items.Length; i++)
            {
                totalLength += compactDecoder.GetLength(items[i], rlpBehaviors);
            }

            return totalLength;
        }
        else
        {
            int totalLength = 0;
            for (int i = 0; i < items.Length; i++)
            {
                totalLength += Decoder.GetLength(items[i], rlpBehaviors);
            }

            return totalLength;
        }
    }

    protected override TxReceipt[] DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        RlpBehaviors trusted = rlpBehaviors & RlpBehaviors.TrustedInput;
        if (TrySkipCompactPrefix(ref reader, out _))
        {
            return TakeCompletePrefix(DecodeCompact(ref reader, RlpBehaviors.Storage | RlpBehaviors.AllowExtraBytes | trusted));
        }
        else
        {
            RlpReader start = reader;
            try
            {
                return TakeCompletePrefix(Decoder.DecodeArray(ref reader, RlpBehaviors.Storage | trusted));
            }
            catch (RlpReaderException)
            {
                reader = start;
                return TakeCompletePrefix(Decoder.DecodeArray(ref reader, trusted));
            }
        }
    }

    public override void Encode(ref RlpWriter writer, TxReceipt[] items, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        if (items is null || items.Length == 0)
        {
            writer.EncodeNullObject();
            return;
        }

        if (compactEncoding && (rlpBehaviors & RlpBehaviors.Storage) != 0)
        {
            IRlpDecoder<TxReceipt> compactDecoder = GetCompactDecoder();
            int totalLength = GetContentLength(items, rlpBehaviors);
            if (WritesTxHashes(items))
            {
                writer.WriteByte(CompactEncodingWithTxHashes);
                writer.StartByteArray(items.Length * Hash256.Size, false);
                for (int i = 0; i < items.Length; i++)
                {
                    writer.WriteEncoded(items[i].TxHash!.Bytes);
                }
            }
            else
            {
                writer.WriteByte(CompactEncoding);
            }

            // The stored compact format declares one byte less than its receipts take, so the prefix is written
            // without a sequence that checks the length.
            writer.WriteSequencePrefix(totalLength - 1);

            for (int i = 0; i < items.Length; i++)
            {
                compactDecoder.Encode(ref writer, items[i], rlpBehaviors);
            }
        }
        else
        {
            int totalLength = GetContentLength(items, rlpBehaviors);
            RlpSequence sequence = writer.StartSequence(totalLength);

            for (int i = 0; i < items.Length; i++)
            {
                Decoder.Encode(ref writer, items[i], rlpBehaviors);
            }

            writer.EndSequence(sequence);
        }
    }

    /// <summary>Whether <see cref="EncodeNetworkReceipts(ReadOnlySpan{byte}, bool, bool, ReadOnlySpan{Transaction})"/> encodes for this decoder: it writes the compact form only.</summary>
    public bool CanEncodeNetworkReceipts => compactEncoding;

    /// <summary>Whether <see cref="EncodeNetworkReceipts(ReadOnlySpan{byte}, bool, bool, ReadOnlySpan{Transaction})"/> writes transaction hashes into the stored value.</summary>
    internal bool StoresTxHashes => compactEncoding && storeTxHashes;

    /// <summary>
    /// Encodes for storage the receipts of one block as a receipts message carries them, as <see cref="Encode"/> with
    /// <see cref="RlpBehaviors.Storage"/> encodes them once decoded and recovered against the block.
    /// </summary>
    /// <remarks>
    /// Every receipt must be one <see cref="NetworkReceipt.TryRead"/> reads. The receipts get no sender, as receipts
    /// recovered against a block from the database get none, and the status that recovery gives: success when the
    /// receipt has logs.
    /// </remarks>
    /// <param name="blockReceipts">The encoded sequence of the block's receipts.</param>
    /// <param name="withBloom">Whether the receipts have blooms: the eth/63 to eth/68 form.</param>
    /// <param name="eip658">Whether the receipts store a status rather than a post-transaction state.</param>
    /// <param name="transactions">The block's transactions, whose hashes the stored value holds.</param>
    /// <exception cref="InvalidDataException">The receipts and the transactions differ in number.</exception>
    public ArrayPoolSpan<byte> EncodeNetworkReceipts(ReadOnlySpan<byte> blockReceipts, bool withBloom, bool eip658, ReadOnlySpan<Transaction> transactions) =>
        EncodeNetworkReceiptsCore(blockReceipts, withBloom, eip658, transactions.Length, transactions, default);

    internal ArrayPoolSpan<byte> EncodeNetworkReceipts(ReadOnlySpan<byte> blockReceipts, bool withBloom, bool eip658, int expectedCount, ReadOnlySpan<ValueHash256> txHashes) =>
        EncodeNetworkReceiptsCore(blockReceipts, withBloom, eip658, expectedCount, default, txHashes);

    private ArrayPoolSpan<byte> EncodeNetworkReceiptsCore(ReadOnlySpan<byte> blockReceipts, bool withBloom, bool eip658,
        int expectedCount, ReadOnlySpan<Transaction> transactions, ReadOnlySpan<ValueHash256> txHashes)
    {
        if (!compactEncoding) throw new InvalidOperationException("Only the compact storage form is encoded from network receipts.");

        // The lengths of every receipt (content, logs) and log (content, topics) in order, so the logs are read
        // once for the lengths and once for the writes, and ReadValidated runs once.
        ArrayPoolListRef<int> lengths = new(expectedCount * 4);
        using ArrayPoolListRef<CompactReceiptSlice> slices = new(expectedCount);
        try
        {
            ref byte baseRef = ref MemoryMarshal.GetReference(blockReceipts);
            int contentLength = 0;
            RlpReader receipts = new RlpReader(blockReceipts).EnterSequence(out _);
            while (receipts.HasNext)
            {
                NetworkReceipt receipt = NetworkReceipt.ReadValidated(ref receipts, withBloom);
                int statusOffset = (int)Unsafe.ByteOffset(ref baseRef, ref MemoryMarshal.GetReference(receipt.StatusOrState));
                int gasOffset = (int)Unsafe.ByteOffset(ref baseRef, ref MemoryMarshal.GetReference(receipt.GasUsedTotalItem));
                int logsOffset = (int)Unsafe.ByteOffset(ref baseRef, ref MemoryMarshal.GetReference(receipt.Logs));
                slices.Add(new CompactReceiptSlice(statusOffset, gasOffset, logsOffset, receipt.Logs.Length,
                    (byte)receipt.StatusOrState.Length, (byte)receipt.GasUsedTotalItem.Length));
                contentLength += Rlp.LengthOfSequence(AddCompactLengths(ref lengths, receipt.StatusOrState, receipt.GasUsedTotalItem.Length, receipt.Logs, eip658));
            }

            int count = slices.Count;
            if (count != expectedCount)
                throw new InvalidDataException($"The block has {expectedCount} transactions and {count} receipts.");

            if (count == 0)
            {
                ArrayPoolSpan<byte> empty = new(1);
                empty[0] = Rlp.EmptyListByte;
                return empty;
            }

            int txHashesLength = storeTxHashes ? Rlp.LengthOfByteString(count * Hash256.Size, byte.MaxValue) : 0;
            // The stored compact format declares one byte less than its receipts take, as Encode writes it.
            int length = 1 + txHashesLength + Rlp.LengthOfSequence(contentLength - 1) + 1;
            ArrayPoolSpan<byte> buffer = new(length);
            scoped RlpWriter writer = RlpWriter.ContentWriter(buffer);
            if (storeTxHashes)
            {
                writer.WriteByte(CompactEncodingWithTxHashes);
                writer.StartByteArray(count * Hash256.Size, false);
                if (!txHashes.IsEmpty)
                {
                    Debug.Assert(txHashes.Length == count);
                    writer.WriteEncoded(MemoryMarshal.AsBytes(txHashes));
                }
                else
                {
                    Debug.Assert(transactions.Length == count);
                    foreach (Transaction transaction in transactions) writer.WriteEncoded(transaction.Hash!.Bytes);
                }
            }
            else
            {
                writer.WriteByte(CompactEncoding);
            }

            writer.WriteSequencePrefix(contentLength - 1);
            ReadOnlySpan<int> lengthsSpan = lengths.AsSpan();
            ReadOnlySpan<CompactReceiptSlice> slicesSpan = slices.AsSpan();
            int lengthIndex = 0;
            for (int i = 0; i < slicesSpan.Length; i++)
            {
                WriteCompact(ref writer, blockReceipts, in slicesSpan[i], eip658, lengthsSpan, ref lengthIndex);
            }

            Rlp.CheckLength(in writer, length);
            return buffer;
        }
        finally
        {
            lengths.Dispose();
        }
    }

    private readonly record struct CompactReceiptSlice(
        int StatusOffset,
        int GasOffset,
        int LogsOffset,
        int LogsLength,
        byte StatusLength,
        byte GasLength);

    private static ReadOnlySpan<byte> GetStoredStatusOrState(ReadOnlySpan<byte> received, int logsLength, bool eip658)
    {
        if (!eip658) return received.Length == 1 ? EmptyByteArray : received;
        bool success = received[0] == 0x01 || logsLength > 1;
        return success ? StatusSuccess : EmptyByteArray;
    }

    private static ReadOnlySpan<byte> EmptyByteArray => [Rlp.EmptyByteArrayByte];
    private static ReadOnlySpan<byte> StatusSuccess => [0x01];

    /// <returns>The content length of the compact receipt.</returns>
    private static int AddCompactLengths(scoped ref ArrayPoolListRef<int> lengths, scoped ReadOnlySpan<byte> statusOrState, int gasLength, scoped ReadOnlySpan<byte> receiptLogs, bool eip658)
    {
        int receiptIndex = lengths.Count;
        lengths.Add(0);
        lengths.Add(0);
        int logsLength = 0;
        RlpReader logs = new RlpReader(receiptLogs).EnterSequence<OffFlag>(out _);
        while (logs.HasNext)
        {
            RlpReader log = logs.EnterSequence<OffFlag>(out int logLength);
            int logContentLength = Rlp.LengthOf(log.ReadBytes<OffFlag>());
            RlpReader topics = log.EnterSequence<OffFlag>(out int encodedTopicsLength);
            int topicsLength = 0;
            while (topics.HasNext) topicsLength += Rlp.LengthOf(topics.ReadBytes<OffFlag>().WithoutLeadingZeros());
            log.ExitSequence(in topics, encodedTopicsLength);
            ReadOnlySpan<byte> data = log.ReadBytes<OffFlag>();
            ReadOnlySpan<byte> withoutLeadingZeros = data.IsEmpty ? default : data.WithoutLeadingZeros();
            logs.ExitSequence(in log, logLength);

            logContentLength += Rlp.LengthOfSequence(topicsLength) + Rlp.LengthOf(data.Length - withoutLeadingZeros.Length) + Rlp.LengthOf(withoutLeadingZeros);
            lengths.Add(logContentLength);
            lengths.Add(topicsLength);
            logsLength += Rlp.LengthOfSequence(logContentLength);
        }

        // The status or state, the absent sender, the gas used and the logs.
        int contentLength = GetStoredStatusOrState(statusOrState, receiptLogs.Length, eip658).Length + 1 + gasLength + Rlp.LengthOfSequence(logsLength);
        lengths[receiptIndex] = contentLength;
        lengths[receiptIndex + 1] = logsLength;
        return contentLength;
    }

    private static void WriteCompact(scoped ref RlpWriter writer, ReadOnlySpan<byte> blockReceipts, in CompactReceiptSlice slice, bool eip658, ReadOnlySpan<int> lengths, ref int lengthIndex)
    {
        RlpSequence sequence = writer.StartSequence(lengths[lengthIndex++]);
        writer.WriteEncoded(GetStoredStatusOrState(blockReceipts.Slice(slice.StatusOffset, slice.StatusLength), slice.LogsLength, eip658));
        writer.WriteByte(Rlp.EmptyByteArrayByte);
        writer.WriteEncoded(blockReceipts.Slice(slice.GasOffset, slice.GasLength));
        RlpSequence logsSequence = writer.StartSequence(lengths[lengthIndex++]);
        RlpReader logs = new RlpReader(blockReceipts.Slice(slice.LogsOffset, slice.LogsLength)).EnterSequence<OffFlag>(out _);
        while (logs.HasNext)
        {
            RlpSequence logSequence = writer.StartSequence(lengths[lengthIndex++]);
            int topicsLength = lengths[lengthIndex++];
            RlpReader log = logs.EnterSequence<OffFlag>(out int logLength);
            writer.Encode(log.ReadBytes<OffFlag>());
            RlpSequence topicsSequence = writer.StartSequence(topicsLength);
            RlpReader topics = log.EnterSequence<OffFlag>(out int encodedTopicsLength);
            while (topics.HasNext) writer.Encode(topics.ReadBytes<OffFlag>().WithoutLeadingZeros());
            log.ExitSequence(in topics, encodedTopicsLength);
            writer.EndSequence(topicsSequence);
            ReadOnlySpan<byte> data = log.ReadBytes<OffFlag>();
            ReadOnlySpan<byte> withoutLeadingZeros = data.IsEmpty ? default : data.WithoutLeadingZeros();
            writer.Encode(data.Length - withoutLeadingZeros.Length);
            writer.Encode(withoutLeadingZeros);
            logs.ExitSequence(in log, logLength);
            writer.EndSequence(logSequence);
        }

        writer.EndSequence(logsSequence);
        writer.EndSequence(sequence);
    }

    /// <summary>
    /// Encodes the stored receipts of one block as a receipts message carries them: as <see cref="Decode(in ReadOnlySpan{byte}, RlpBehaviors)"/>,
    /// recovery against the block and the receipts message encoders give them, but without decoding the receipts or the block.
    /// </summary>
    /// <remarks>
    /// Takes compact values that hold a complete receipt for each transaction of the block, of the transaction types
    /// from <see cref="TxType.Legacy"/> to <see cref="TxType.SetCode"/>. It leaves every other value to the decoders.
    /// </remarks>
    /// <param name="receiptsData">The stored receipts.</param>
    /// <param name="block">The encoded block, whose transactions give the receipt types.</param>
    /// <param name="withBloom">Whether to write blooms: the eth/63 to eth/68 form; otherwise the eth/69 form.</param>
    /// <param name="eip658">Whether the receipts have a status rather than a post-transaction state.</param>
    /// <param name="eip7668">Whether the receipts have a zero-length bloom.</param>
    /// <param name="destination">The list that the encoded sequence of the receipts is added to.</param>
    /// <returns><see langword="false"/> when the value has a form left to the decoders; nothing is then added.</returns>
    public static bool TryAppendNetworkReceipts(ReadOnlySpan<byte> receiptsData, ReadOnlySpan<byte> block, bool withBloom, bool eip658, bool eip7668,
        ArrayPoolList<byte> destination)
    {
        // For each receipt its content length, logs length and status, then the content length of each log, so
        // the logs are read once for the lengths and once for the writes, and once more for each bloom.
        using ArrayPoolList<int> lengths = new(64);
        int contentLength = 0;
        try
        {
            RlpReader reader = new(receiptsData);
            if (!TrySkipCompactPrefix(ref reader, out _)) return false;
            RlpReader receipts = EnterCompactReceiptList(ref reader);
            RlpReader transactions = EnterTransactions(block);
            while (receipts.HasNext)
            {
                if (!transactions.HasNext) return false;
                TxType type = ReadTransactionType(ref transactions);
                if (type > TxType.SetCode || !TryReadStoredReceipt(ref receipts, out StoredReceipt receipt)) return false;
                contentLength += AddNetworkLengths(lengths, type, in receipt, withBloom, eip658, eip7668);
            }

            if (transactions.HasNext) return false;
        }
        catch (RlpReaderException)
        {
            return false;
        }

        int length = Rlp.LengthOfSequence(contentLength);
        int start = destination.Count;
        try
        {
            scoped RlpWriter writer = RlpWriter.ContentWriter(destination.AddUninitialized(length));
            writer.WriteSequencePrefix(contentLength);
            RlpReader storedReceipts = new(receiptsData);
            TrySkipCompactPrefix(ref storedReceipts, out _);
            storedReceipts = EnterCompactReceiptList(ref storedReceipts);
            RlpReader blockTransactions = EnterTransactions(block);
            ReadOnlySpan<int> lengthsSpan = lengths.AsSpan();
            int lengthIndex = 0;
            Bloom? bloom = withBloom && !eip7668 ? new Bloom() : null;
            while (storedReceipts.HasNext)
            {
                TryReadStoredReceipt(ref storedReceipts, out StoredReceipt receipt);
                WriteNetworkReceipt(ref writer, ReadTransactionType(ref blockTransactions), in receipt, withBloom, bloom, lengthsSpan, ref lengthIndex);
            }

            Rlp.CheckLength(in writer, length);
            return true;
        }
        catch
        {
            destination.Truncate(start);
            throw;
        }
    }

    private const int BloomItemLength = 3 + Bloom.ByteLength;
    private const int NetworkStatusFailure = 0;
    private const int NetworkStatusSuccess = 1;
    private const int NetworkPostTransactionState = 2;
    private static readonly byte[] ZeroBytes = new byte[256];

    private readonly ref struct StoredReceipt(ReadOnlySpan<byte> statusOrState, ReadOnlySpan<byte> gasUsedTotalItem, ReadOnlySpan<byte> logs)
    {
        /// <summary>The content of the stored status or post-transaction state.</summary>
        public ReadOnlySpan<byte> StatusOrState { get; } = statusOrState;
        public ReadOnlySpan<byte> GasUsedTotalItem { get; } = gasUsedTotalItem;
        /// <summary>The encoded sequence of the stored logs.</summary>
        public ReadOnlySpan<byte> Logs { get; } = logs;
    }

    private static RlpReader EnterTransactions(ReadOnlySpan<byte> block)
    {
        RlpReader items = new RlpReader(block).EnterSequence(out _);
        items.SkipItem();
        return items.EnterSequence(out _);
    }

    private static TxType ReadTransactionType(ref RlpReader transactions)
    {
        RlpReader transaction = new(transactions.ReadEncodedItem());
        if (transaction.IsNextSequence) return TxType.Legacy;
        ReadOnlySpan<byte> envelope = transaction.ReadBytes();
        return envelope.IsEmpty ? TxType.Legacy : (TxType)envelope[0];
    }

    /// <returns><see langword="false"/> for a missing receipt or a frame transaction receipt.</returns>
    private static bool TryReadStoredReceipt(scoped ref RlpReader receipts, out StoredReceipt receipt)
    {
        receipt = default;
        if (receipts.IsNextItemEmptyList()) return false;
        RlpReader fields = receipts.EnterSequence(out int receiptLength);
        ReadOnlySpan<byte> statusOrState = fields.ReadBytes();
        if (statusOrState.Length is not (0 or 1 or Hash256.Size)) return false;
        fields.SkipItem();
        if (fields.IsNextSequence) return false;
        ReadOnlySpan<byte> gasUsedTotalItem = fields.ReadEncodedItem();
        if (!fields.IsNextSequence) return false;
        ReadOnlySpan<byte> logs = fields.ReadEncodedItem();
        if (fields.HasNext) return false;
        receipts.ExitSequence(in fields, receiptLength);
        receipt = new StoredReceipt(statusOrState, gasUsedTotalItem, logs);
        return true;
    }

    /// <returns>The length of the network receipt.</returns>
    private static int AddNetworkLengths(ArrayPoolList<int> lengths, TxType type, in StoredReceipt receipt, bool withBloom, bool eip658, bool eip7668)
    {
        int receiptIndex = lengths.Count;
        lengths.Add(0);
        lengths.Add(0);
        lengths.Add(0);
        int logsLength = 0;
        int logCount = 0;
        RlpReader logs = new RlpReader(receipt.Logs).EnterSequence(out _);
        while (logs.HasNext)
        {
            // The decoder leaves out a missing log.
            if (logs.TryReadEmptySequence()) continue;
            RlpReader log = logs.EnterSequence(out int logLength);
            if (log.ReadBytes().Length != Address.Size) throw new RlpReaderException("A stored log address is not 20 bytes long.");
            RlpReader topics = log.EnterSequence(out int topicsLength);
            int topicCount = 0;
            while (topics.HasNext)
            {
                if (topics.ReadBytes().Length is 0 or > Hash256.Size) throw new RlpReaderException("A stored log topic is empty or longer than 32 bytes.");
                topicCount++;
            }

            log.ExitSequence(in topics, topicsLength);
            int zeroPrefix = log.DecodePositiveInt();
            ReadOnlySpan<byte> data = log.ReadBytes();
            logs.ExitSequence(in log, logLength);

            byte firstDataByte = zeroPrefix > 0 || data.IsEmpty ? (byte)0 : data[0];
            int logContentLength = Rlp.LengthOfAddressRlp + Rlp.LengthOfSequence(topicCount * Rlp.LengthOfKeccakRlp)
                + Rlp.LengthOfByteString(checked(zeroPrefix + data.Length), firstDataByte);
            lengths.Add(logContentLength);
            logsLength += Rlp.LengthOfSequence(logContentLength);
            logCount++;
        }

        // Recovery takes a receipt without a success status as successful when it has logs.
        int status = eip658
            ? receipt.StatusOrState is [NetworkStatusSuccess] || logCount > 0 ? NetworkStatusSuccess : NetworkStatusFailure
            : receipt.StatusOrState.Length == Hash256.Size ? NetworkPostTransactionState : NetworkStatusFailure;
        int contentLength = (withBloom ? 0 : 1)
            + (status == NetworkPostTransactionState ? Rlp.LengthOfKeccakRlp : 1)
            + receipt.GasUsedTotalItem.Length
            + (withBloom ? eip7668 ? 1 : BloomItemLength : 0)
            + Rlp.LengthOfSequence(logsLength);
        lengths[receiptIndex] = contentLength;
        lengths[receiptIndex + 1] = logsLength;
        lengths[receiptIndex + 2] = status;

        int payloadLength = Rlp.LengthOfSequence(contentLength);
        return withBloom && type != TxType.Legacy ? Rlp.LengthOfByteString(1 + payloadLength, (byte)type) : payloadLength;
    }

    private static void WriteNetworkReceipt(scoped ref RlpWriter writer, TxType type, in StoredReceipt receipt, bool withBloom, Bloom? bloom,
        ReadOnlySpan<int> lengths, ref int lengthIndex)
    {
        int contentLength = lengths[lengthIndex++];
        int logsLength = lengths[lengthIndex++];
        int status = lengths[lengthIndex++];

        if (withBloom && type != TxType.Legacy)
        {
            writer.StartByteArray(1 + Rlp.LengthOfSequence(contentLength), false);
            writer.WriteByte((byte)type);
        }

        RlpSequence sequence = writer.StartSequence(contentLength);
        if (!withBloom) writer.WriteByte(type == TxType.Legacy ? Rlp.EmptyByteArrayByte : (byte)type);
        switch (status)
        {
            case NetworkStatusSuccess:
                writer.WriteByte(NetworkStatusSuccess);
                break;
            case NetworkPostTransactionState:
                writer.Write(receipt.StatusOrState);
                break;
            default:
                writer.WriteByte(Rlp.EmptyByteArrayByte);
                break;
        }

        writer.WriteEncoded(receipt.GasUsedTotalItem);
        if (withBloom)
        {
            if (bloom is null)
            {
                writer.WriteByte(Rlp.EmptyByteArrayByte);
            }
            else
            {
                SetLogsBloom(bloom, receipt.Logs);
                writer.Write(bloom.Bytes);
            }
        }

        RlpSequence logsSequence = writer.StartSequence(logsLength);
        Span<byte> topic = stackalloc byte[Hash256.Size];
        RlpReader logs = new RlpReader(receipt.Logs).EnterSequence(out _);
        while (logs.HasNext)
        {
            if (logs.TryReadEmptySequence()) continue;
            RlpSequence logSequence = writer.StartSequence(lengths[lengthIndex++]);
            RlpReader log = logs.EnterSequence(out int logLength);
            writer.Write(log.ReadBytes());
            RlpReader topics = log.EnterSequence(out int topicsLength);
            RlpSequence topicsSequence = writer.StartSequence(topics.CountItems() * Rlp.LengthOfKeccakRlp);
            while (topics.HasNext)
            {
                topics.DecodeZeroPrefixKeccakNonNull(topic);
                writer.Write(topic);
            }

            writer.EndSequence(topicsSequence);
            log.ExitSequence(in topics, topicsLength);
            int zeroPrefix = log.DecodePositiveInt();
            ReadOnlySpan<byte> data = log.ReadBytes();
            logs.ExitSequence(in log, logLength);

            int dataLength = zeroPrefix + data.Length;
            writer.StartByteArray(dataLength, dataLength == 1 && (zeroPrefix == 1 || data[0] < Rlp.EmptyByteArrayByte));
            for (; zeroPrefix > 0; zeroPrefix -= ZeroBytes.Length) writer.WriteEncoded(ZeroBytes.AsSpan(0, Math.Min(zeroPrefix, ZeroBytes.Length)));
            writer.WriteEncoded(data);
            writer.EndSequence(logSequence);
        }

        writer.EndSequence(logsSequence);
        writer.EndSequence(sequence);
    }

    [SkipLocalsInit]
    private static void SetLogsBloom(Bloom bloom, ReadOnlySpan<byte> storedLogs)
    {
        Span<byte> bloomBytes = bloom.Bytes;
        bloomBytes.Clear();
        if (storedLogs.Length <= 1) return;

        Bloom.Batcher.Init(out Bloom.Batcher batcher);
        Span<byte> topic = stackalloc byte[Hash256.Size];
        RlpReader logs = new RlpReader(storedLogs).EnterSequence(out _);
        while (logs.HasNext)
        {
            if (logs.TryReadEmptySequence()) continue;
            RlpReader log = logs.EnterSequence(out int logLength);
            batcher.AddAddress(log.ReadBytes(), bloomBytes);
            RlpReader topics = log.EnterSequence(out int topicsLength);
            while (topics.HasNext)
            {
                topics.DecodeZeroPrefixKeccakNonNull(topic);
                batcher.AddTopic(topic, bloomBytes);
            }

            log.ExitSequence(in topics, topicsLength);
            log.SkipItem();
            log.SkipItem();
            logs.ExitSequence(in log, logLength);
        }

        batcher.Flush(bloomBytes);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public TxReceipt[] Decode(in ReadOnlySpan<byte> receiptsData) => Decode(in receiptsData, RlpBehaviors.None);

    /// <param name="receiptsData">The stored receipts.</param>
    /// <param name="compactBehaviors">
    /// Extra behaviors for the compact encoding, e.g. <see cref="RlpBehaviors.Eip7668Receipts"/>.
    /// <see cref="RlpBehaviors.TrustedInput"/> applies to every encoding.
    /// </param>
    public TxReceipt[] Decode(in ReadOnlySpan<byte> receiptsData, RlpBehaviors compactBehaviors)
    {
        if (receiptsData.Length == 0 || receiptsData[0] == Rlp.EmptyListByte)
        {
            return [];
        }

        RlpReader reader = new(receiptsData);
        if (TrySkipCompactPrefix(ref reader, out _))
        {
            return TakeCompletePrefix(DecodeCompact(ref reader, RlpBehaviors.Storage | RlpBehaviors.AllowExtraBytes | compactBehaviors));
        }
        else
        {
            RlpBehaviors trusted = compactBehaviors & RlpBehaviors.TrustedInput;
            try
            {
                return TakeCompletePrefix(Decoder.DecodeArray(ref reader, RlpBehaviors.Storage | trusted));
            }
            catch (RlpReaderException)
            {
                reader = new RlpReader(receiptsData);
                return TakeCompletePrefix(Decoder.DecodeArray(ref reader, trusted));
            }
        }
    }

    /// <inheritdoc cref="Decode(in ReadOnlySpan{byte}, RlpBehaviors)"/>
    /// <param name="rlpBehaviors"><see cref="RlpBehaviors.TrustedInput"/> applies; the other behaviors are set by the encoding.</param>
    public TxReceipt?[] DecodeAllowingMissing(in ReadOnlySpan<byte> receiptsData, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        if (receiptsData.Length == 0 || receiptsData[0] == Rlp.EmptyListByte)
        {
            return [];
        }

        RlpBehaviors trusted = rlpBehaviors & RlpBehaviors.TrustedInput;
        RlpReader reader = new(receiptsData);
        if (TrySkipCompactPrefix(ref reader, out _))
        {
            // The compact list holds a final empty item, which is a missing receipt, as one more item.
            return DecodeCompact(ref reader, RlpBehaviors.Storage | RlpBehaviors.AllowExtraBytes | trusted);
        }

        try
        {
            return DecodeArrayAllowingMissingReceipts(ref reader, RlpBehaviors.Storage | trusted);
        }
        catch (RlpReaderException)
        {
            reader = new RlpReader(receiptsData);
            return DecodeArrayAllowingMissingReceipts(ref reader, trusted);
        }
    }

    private static TxReceipt?[] DecodeArrayAllowingMissingReceipts(ref RlpReader reader, RlpBehaviors rlpBehaviors)
    {
        RlpReader items = reader.EnterSequence(out int itemLength);
        TxReceipt?[] result = new TxReceipt?[items.CountItems(RlpLimit.DefaultLimit)];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = Decoder.Decode(ref items, rlpBehaviors);
        }

        reader.ExitSequence(in items, itemLength, rlpBehaviors);
        return result;
    }

    /// <summary>Decodes the receipt list of a compact value, after its prefix.</summary>
    /// <returns>The receipts, with <see langword="null"/> for an empty item.</returns>
    private static TxReceipt?[] DecodeCompact(ref RlpReader reader, RlpBehaviors rlpBehaviors)
    {
        try
        {
            return rlpBehaviors.IsTrustedInput()
                ? DecodeCompact<OffFlag>(ref reader, rlpBehaviors)
                : DecodeCompact<OnFlag>(ref reader, rlpBehaviors);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            ThrowRlpException(e);
            return default;
        }
    }

    private static TxReceipt?[] DecodeCompact<TCanonicalChecks>(ref RlpReader reader, RlpBehaviors rlpBehaviors) where TCanonicalChecks : struct, IFlag
    {
        RlpReader items = EnterCompactReceiptList<TCanonicalChecks>(ref reader);
        IRlpDecoder<TxReceipt>? registered = GetRegisteredCompactDecoder();
        TxReceipt?[] result = new TxReceipt?[items.CountItems<TCanonicalChecks>(RlpLimit.DefaultLimit)];
        // A span store has no covariance check, unlike an array store of a reference type.
        Span<TxReceipt?> span = result;
        for (int i = 0; i < span.Length; i++)
        {
            span[i] = registered is null
                ? CompactReceiptStorageDecoder.Decode<TCanonicalChecks>(ref items, rlpBehaviors)
                : DecodeRegistered(registered, ref items, rlpBehaviors);
        }

        return result;
    }

    private static TxReceipt[] TakeCompletePrefix(TxReceipt?[] receipts)
    {
        int missingIndex = Array.IndexOf(receipts, null);
        if (missingIndex < 0)
        {
            // Nullable annotations do not change the runtime array type; this path proved every element is present.
            return (TxReceipt[])(object)receipts;
        }

        return Array.ConvertAll(receipts[..missingIndex], static receipt => receipt!);
    }

    public TxReceipt DeserializeReceiptObsolete(Hash256 hash, ReadOnlySpan<byte> receiptData)
    {
        RlpReader context = new(receiptData);
        try
        {
            TxReceipt receipt = Decoder.DecodeGuardNotNull(ref context, RlpBehaviors.Storage);
            receipt.TxHash = hash;
            return receipt;
        }
        catch (RlpReaderException)
        {
            context = new RlpReader(receiptData);
            TxReceipt receipt = Decoder.DecodeGuardNotNull(ref context);
            receipt.TxHash = hash;
            return receipt;
        }
    }

    public static bool IsCompactEncoding(ReadOnlySpan<byte> receiptsData) =>
        receiptsData.Length > 0 && receiptsData[0] is CompactEncoding or CompactEncodingWithTxHashes;

    /// <summary>Whether the value is compact and does not carry the transaction hashes yet.</summary>
    public static bool IsCompactEncodingWithoutTxHashes(ReadOnlySpan<byte> receiptsData) =>
        receiptsData.Length > 0 && receiptsData[0] == CompactEncoding;

    /// <summary>
    /// Skips the marker of a compact value and, when present, the stored transaction hashes, leaving the reader at
    /// the receipt list.
    /// </summary>
    /// <returns><see langword="false"/> and an unchanged reader when the value is not compact.</returns>
    public static bool TrySkipCompactPrefix(scoped ref RlpReader reader, out ReadOnlySpan<byte> txHashes)
    {
        txHashes = default;
        if (!reader.HasNext) return false;

        switch (reader.PeekByte())
        {
            case CompactEncoding:
                reader.ReadRaw(1);
                return true;
            case CompactEncodingWithTxHashes:
                reader.ReadRaw(1);
                ReadOnlySpan<byte> hashes = reader.ReadBytes();
                if (hashes.Length % Hash256.Size != 0)
                {
                    throw new RlpReaderException($"Stored transaction hashes length {hashes.Length} is not a multiple of {Hash256.Size}.");
                }

                txHashes = hashes;
                return true;
            default:
                return false;
        }
    }

    /// <summary>Reads the receipt list of a compact value, which <see cref="TrySkipCompactPrefix"/> leaves the reader at.</summary>
    /// <remarks>
    /// The compact list declares one byte less than its receipts take, so its length is not checked as a sequence
    /// length: the list ends one byte after its declared end, or at the end of the value.
    /// </remarks>
    /// <returns>A reader over the receipts of the list.</returns>
    public static RlpReader EnterCompactReceiptList(scoped ref RlpReader reader) => EnterCompactReceiptList<OnFlag>(ref reader);

    /// <inheritdoc cref="EnterCompactReceiptList(ref RlpReader)"/>
    /// <typeparam name="TCanonicalChecks"><see cref="OnFlag"/> to check the canonical form; <see cref="OffFlag"/> to skip it, for trusted input only.</typeparam>
    public static RlpReader EnterCompactReceiptList<TCanonicalChecks>(scoped ref RlpReader reader) where TCanonicalChecks : struct, IFlag
    {
        RlpReader declared = reader.EnterSequence<TCanonicalChecks>(out int itemLength);
        int headerLength = itemLength - declared.Remaining;
        reader.ReadRaw(headerLength);
        return new RlpReader(reader.ReadRaw(Math.Min(declared.Remaining + 1, reader.Remaining)));
    }

    /// <summary>
    /// Builds the <see cref="CompactEncodingWithTxHashes"/> value from a <see cref="CompactEncoding"/> value without
    /// decoding the receipts: the receipt bytes are copied as they are.
    /// </summary>
    /// <param name="destination">Exactly <see cref="GetLengthWithTxHashes"/> bytes long.</param>
    /// <returns>The <paramref name="txHashesLength"/> bytes of <paramref name="destination"/> that the caller fills with the hashes.</returns>
    public static Span<byte> AddTxHashes(ReadOnlySpan<byte> compactReceiptsData, int txHashesLength, Span<byte> destination)
    {
        if (!IsCompactEncodingWithoutTxHashes(compactReceiptsData))
        {
            throw new ArgumentException("Only a compact value without transaction hashes can take them.", nameof(compactReceiptsData));
        }

        RlpWriter writer = RlpWriter.ContentWriter(destination);
        writer.WriteByte(CompactEncodingWithTxHashes);
        writer.StartByteArray(txHashesLength, false);
        Span<byte> txHashes = writer.ReserveEncoded(txHashesLength);
        writer.WriteEncoded(compactReceiptsData[1..]);
        Rlp.CheckLength(in writer, destination.Length);
        return txHashes;
    }

    /// <inheritdoc cref="AddTxHashes(ReadOnlySpan{byte}, int, Span{byte})"/>
    /// <returns>A new array with <paramref name="txHashes"/> added.</returns>
    public static byte[] AddTxHashes(ReadOnlySpan<byte> compactReceiptsData, ReadOnlySpan<byte> txHashes)
    {
        byte[] result = new byte[GetLengthWithTxHashes(compactReceiptsData.Length, txHashes.Length)];
        txHashes.CopyTo(AddTxHashes(compactReceiptsData, txHashes.Length, result));
        return result;
    }

    /// <summary>Gets the length of the value that <see cref="AddTxHashes(ReadOnlySpan{byte}, int, Span{byte})"/> builds.</summary>
    public static int GetLengthWithTxHashes(int compactReceiptsLength, int txHashesLength) =>
        compactReceiptsLength + Rlp.LengthOfByteString(txHashesLength, byte.MaxValue);

    private bool WritesTxHashes(TxReceipt[] items)
    {
        if (!storeTxHashes) return false;

        for (int i = 0; i < items.Length; i++)
        {
            if (items[i]?.TxHash is null) return false;
        }

        return true;
    }

    public IReceiptRefDecoder GetRefDecoder(ReadOnlySpan<byte> receiptsData) => GetRefDecoder(IsCompactEncoding(receiptsData));

    internal static IReceiptRefDecoder GetRefDecoder(bool compact) =>
        compact ? (IReceiptRefDecoder)GetCompactDecoder() : Decoder;

    /// <summary>Gets the decoder of compact stored receipts, which also implements <see cref="IReceiptRefDecoder"/>.</summary>
    /// <remarks>Resolved on each call, since plugins register their decoders after this type initializes.</remarks>
    /// <returns>The decoder registered under <see cref="RlpDecoderKey.Storage"/>, or <see cref="CompactReceiptStorageDecoder"/>.</returns>
    /// <exception cref="InvalidOperationException">The registered decoder does not implement <see cref="IReceiptRefDecoder"/>.</exception>
    public static IRlpDecoder<TxReceipt> GetCompactDecoder() =>
        GetRegisteredCompactDecoder() ?? CompactReceiptStorageDecoder.Instance;

    /// <inheritdoc cref="GetCompactDecoder"/>
    /// <returns>The decoder a plugin registered, or <see langword="null"/> for <see cref="CompactReceiptStorageDecoder"/>.</returns>
    private static IRlpDecoder<TxReceipt>? GetRegisteredCompactDecoder()
    {
        IRlpDecoder<TxReceipt>? decoder = Rlp.GetDecoder<TxReceipt>(RlpDecoderKey.Storage);
        return decoder switch
        {
            null or CompactReceiptStorageDecoder => null,
            IReceiptRefDecoder => decoder,
            _ => throw new InvalidOperationException($"The registered compact receipt decoder {decoder.GetType().Name} must implement {nameof(IReceiptRefDecoder)}.")
        };
    }

    /// <summary>Decodes one item of a compact list with a registered decoder, as the built-in one does: an empty item is a missing receipt.</summary>
    private static TxReceipt? DecodeRegistered(IRlpDecoder<TxReceipt> decoder, ref RlpReader items, RlpBehaviors rlpBehaviors) =>
        items.TryReadEmptySequence() ? null : decoder.Decode(ref items, rlpBehaviors);
}
