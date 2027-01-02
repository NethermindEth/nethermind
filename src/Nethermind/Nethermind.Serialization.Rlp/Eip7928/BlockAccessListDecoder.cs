// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Threading;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Serialization.Rlp.Eip7928;

public class BlockAccessListDecoder : RlpDecoder<ReadOnlyBlockAccessList>
{
    public static readonly BlockAccessListDecoder Instance = new();

    internal const int MinParallelPayloadBytes = 16 * 1024;
    // Smaller chunks cost more in worker handoff than they save in decode time.
    private const int MinChunkBytes = 8 * 1024;
    private static readonly RlpLimit _accountsLimit = new(Eip7928Constants.MaxAccounts, "", ReadOnlyMemory<char>.Empty);

    public override int GetLength(ReadOnlyBlockAccessList? item, RlpBehaviors rlpBehaviors)
        => Rlp.LengthOfSequence(GetContentLength(item ?? throw new ArgumentNullException(nameof(item)), rlpBehaviors));

    public int GetLength(GeneratedBlockAccessList item, RlpBehaviors rlpBehaviors)
        => Rlp.LengthOfSequence(GetContentLength(item, rlpBehaviors));

    protected override ReadOnlyBlockAccessList DecodeInternal(ref RlpReader reader, RlpBehaviors rlpBehaviors)
        => rlpBehaviors.IsTrustedInput() ? Decode<OffFlag>(ref reader) : Decode<OnFlag>(ref reader);

    internal static ReadOnlyBlockAccessList DecodeCommitted(ReadOnlySpan<byte> encoded, Hash256 hash)
    {
        try
        {
            RlpReader reader = new(encoded);
            ReadOnlyBlockAccessList result = Decode<OnFlag>(ref reader, hash);
            reader.CheckEnd();
            return result;
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            throw new RlpReaderException($"Cannot decode stream of {nameof(ReadOnlyBlockAccessList)}", e);
        }
    }

    private static ReadOnlyBlockAccessList Decode<TCanonicalChecks>(ref RlpReader reader, Hash256? committedHash = null) where TCanonicalChecks : struct, IFlag
    {
        // Capture the BAL's RLP slice so the wire hash can be cached on the returned instance;
        // BlockValidator would otherwise recompute the same keccak per block.
        RlpReader start = reader;
        ReadOnlySpan<byte> wireRlp = start.ReadEncodedItem<TCanonicalChecks>();

        ReadOnlyAccountChanges[] accountChanges = DecodeAccountChanges<TCanonicalChecks>(ref reader);

        int itemCount = ValidateAccountsAndCountItems(accountChanges);
        return new ReadOnlyBlockAccessList(accountChanges, itemCount, committedHash ?? new Hash256(ValueKeccak.Compute(wireRlp)), decoded: true);
    }

    /// <summary>Decodes a complete engine payload BAL, sharing the worker budget with other payload preparation.</summary>
    internal static ReadOnlyBlockAccessList DecodePayload(byte[] encoded)
    {
        ArgumentNullException.ThrowIfNull(encoded);
        if (encoded.Length < MinParallelPayloadBytes || ParallelUnbalancedWork.GetCurrentGroup() is not { Concurrency: > 1 } group ||
            Rlp.GetDecoder<ReadOnlyBlockAccessList>()?.GetType() != typeof(BlockAccessListDecoder))
            return Rlp.Decode<ReadOnlyBlockAccessList>(encoded) ?? throw new RlpReaderException("Block access list decoded as null.");

        RlpReader reader = new(encoded);
        RlpReader accounts = reader.EnterSequence(out int itemLength);
        int contentLength = accounts.Remaining;
        int contentStart = itemLength - contentLength;
        int chunkBytes = Math.Max(MinChunkBytes, 1 + (contentLength - 1) / group.Concurrency);
        (int Offset, int FirstAccount)[] boundaries = new (int, int)[Math.Min(group.Concurrency, contentLength) + 1];
        int chunks = 0, count = 0;
        while (accounts.HasNext)
        {
            if (count == _accountsLimit.Limit) Rlp.ThrowCountOverLimit((uint)count + 1, contentLength, _accountsLimit);
            int offset = contentStart + accounts.BytesRead;
            if (chunks == 0 || offset - boundaries[chunks - 1].Offset >= chunkBytes)
                boundaries[chunks++] = (offset, count);
            accounts.SkipItem();
            count++;
        }
        reader.ExitSequence(in accounts, itemLength);
        reader.CheckEnd();
        boundaries[chunks] = (encoded.Length, count);

        ReadOnlyAccountChanges[] changes = new ReadOnlyAccountChanges[count];
        Hash256? wireHash = null;
        ParallelUnbalancedWork.For(0, chunks + 1, i =>
        {
            if (i == 0)
            {
                wireHash = new Hash256(ValueKeccak.Compute(encoded));
                return;
            }

            int chunk = i - 1;
            (int offset, int start) = boundaries[chunk];
            (int endOffset, int end) = boundaries[i];
            RlpReader items = new(encoded.AsSpan(offset, endOffset - offset));
            for (int j = start; j < end; j++)
                changes[j] = AccountChangesDecoder.Decode<OnFlag>(ref items, RlpBehaviors.None);
            items.CheckEnd();
        });
        int itemCount = ValidateAccountsAndCountItems(changes);
        return new ReadOnlyBlockAccessList(changes, itemCount, wireHash!, decoded: true);
    }

    private static int ValidateAccountsAndCountItems(ReadOnlyAccountChanges[] accountChanges)
    {
        Address? lastAddress = null;
        int itemCount = 0;
        foreach (ReadOnlyAccountChanges accountChange in accountChanges)
        {
            Address address = accountChange.Address;
            if (lastAddress is not null && address.CompareTo(lastAddress) <= 0)
            {
                ThrowAccountChangesOutOfOrder();
            }
            lastAddress = address;

            itemCount += 1 + accountChange.StorageChanges.Length + accountChange.StorageReads.Length;
        }

        return itemCount;
    }

    public static int CountItems(ReadOnlySpan<byte> encodedBlockAccessList)
    {
        RlpReader accounts = new RlpReader(encodedBlockAccessList).EnterSequence(out _);
        int itemCount = 0;
        while (accounts.HasNext)
        {
            RlpReader fields = new RlpReader(accounts.ReadEncodedItem()).EnterSequence(out _);
            fields.SkipItem();
            itemCount += 1 + CountSequenceItems(fields.ReadEncodedItem()) + CountSequenceItems(fields.ReadEncodedItem());
        }

        return itemCount;
    }

    public static int Validate(ReadOnlySpan<byte> encodedBlockAccessList)
    {
        RlpReader reader = new(encodedBlockAccessList);
        RlpReader accounts = reader.EnterSequence(out int accountsLength);
        int itemCount = accounts.CountItems(_accountsLimit);
        ReadOnlySpan<byte> lastAddress = default;
        while (accounts.HasNext)
        {
            ReadOnlySpan<byte> address = AccountChangesDecoder.Validate(ref accounts, ref itemCount);
            if (!lastAddress.IsEmpty && address.SequenceCompareTo(lastAddress) <= 0)
            {
                ThrowAccountChangesOutOfOrder();
            }
            lastAddress = address;
        }

        reader.ExitSequence(in accounts, accountsLength);
        reader.CheckEnd();
        return itemCount;
    }

    private static int CountSequenceItems(ReadOnlySpan<byte> encodedSequence) =>
        new RlpReader(encodedSequence).EnterSequence(out _).CountItems();

    private static ReadOnlyAccountChanges[] DecodeAccountChanges<TCanonicalChecks>(ref RlpReader reader) where TCanonicalChecks : struct, IFlag
    {
        RlpBehaviors itemBehaviors = TCanonicalChecks.IsActive ? RlpBehaviors.None : RlpBehaviors.TrustedInput;
        RlpReader items = reader.EnterSequence<TCanonicalChecks>(out int itemsLength);
        int count = items.CountItems<TCanonicalChecks>(_accountsLimit);
        ReadOnlyAccountChanges[] result = count == 0 ? [] : new ReadOnlyAccountChanges[count];
        // A span store has no covariance check, unlike an array store of a reference type.
        Span<ReadOnlyAccountChanges> span = result;
        for (int i = 0; i < span.Length; i++)
        {
            span[i] = AccountChangesDecoder.Decode<TCanonicalChecks>(ref items, itemBehaviors);
        }

        reader.ExitSequence(in items, itemsLength);
        return result;
    }

    /// <summary>
    /// One-pass RLP encode of a generated BAL into a freshly allocated byte buffer.
    /// </summary>
    public static byte[] EncodeToBytes(GeneratedBlockAccessList item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        using ArrayPoolListRef<GeneratedAccountChanges> sortedAccounts = item.GetSortedAccountChanges();
        using ArrayPoolListRef<AccountChangesDecoder.EncodingLengths> accountLengths = new(sortedAccounts.Count, sortedAccounts.Count);
        PrepareGeneratedLengths(sortedAccounts.AsSpan(), accountLengths.AsSpan(), rlpBehaviors, out int contentLength);
        byte[] bytes = new byte[Rlp.LengthOfSequence(contentLength)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        EncodeGeneratedPrepared(ref writer, sortedAccounts.AsSpan(), accountLengths.AsSpan(), contentLength, rlpBehaviors);
        Rlp.CheckLength(in writer, bytes.Length);
        return bytes;
    }

    /// <summary>
    /// Encodes <paramref name="item"/> into a pool-rented byte span. The caller owns the result and must dispose it.
    /// </summary>
    public static ArrayPoolSpan<byte> EncodeToArrayPoolSpan(
        GeneratedBlockAccessList item,
        RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        using ArrayPoolListRef<GeneratedAccountChanges> sortedAccounts = item.GetSortedAccountChanges();
        using ArrayPoolListRef<AccountChangesDecoder.EncodingLengths> accountLengths = new(sortedAccounts.Count, sortedAccounts.Count);
        PrepareGeneratedLengths(sortedAccounts.AsSpan(), accountLengths.AsSpan(), rlpBehaviors, out int contentLength);
        ArrayPoolSpan<byte> bytes = new(Rlp.LengthOfSequence(contentLength));
        try
        {
            RlpWriter writer = RlpWriter.ContentWriter(bytes);
            EncodeGeneratedPrepared(ref writer, sortedAccounts.AsSpan(), accountLengths.AsSpan(), contentLength, rlpBehaviors);
            Rlp.CheckLength(in writer, bytes.Length);
            return bytes;
        }
        catch
        {
            bytes.Dispose();
            throw;
        }
    }

    /// <inheritdoc cref="EncodeToBytes(GeneratedBlockAccessList, RlpBehaviors)"/>
    public static byte[] EncodeToBytes(ReadOnlyBlockAccessList item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        ReadOnlySpan<ReadOnlyAccountChanges> accounts = item.AccountChanges.AsSpan();
        using ArrayPoolListRef<AccountChangesDecoder.EncodingLengths> accountLengths = new(accounts.Length, accounts.Length);
        PrepareReadOnlyLengths(accounts, accountLengths.AsSpan(), rlpBehaviors, out int contentLength);
        byte[] bytes = new byte[Rlp.LengthOfSequence(contentLength)];
        RlpWriter writer = RlpWriter.ContentWriter(bytes);
        EncodeReadOnlyPrepared(ref writer, accounts, accountLengths.AsSpan(), contentLength, rlpBehaviors);
        Rlp.CheckLength(in writer, bytes.Length);
        return bytes;
    }

    public override void Encode(ref RlpWriter writer, ReadOnlyBlockAccessList item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        ArgumentNullException.ThrowIfNull(item);
        ReadOnlySpan<ReadOnlyAccountChanges> accounts = item.AccountChanges.AsSpan();
        using ArrayPoolListRef<AccountChangesDecoder.EncodingLengths> accountLengths = new(accounts.Length, accounts.Length);
        PrepareReadOnlyLengths(accounts, accountLengths.AsSpan(), rlpBehaviors, out int contentLength);
        EncodeReadOnlyPrepared(ref writer, accounts, accountLengths.AsSpan(), contentLength, rlpBehaviors);
    }

    public void Encode(ref RlpWriter writer, GeneratedBlockAccessList item, RlpBehaviors rlpBehaviors = RlpBehaviors.None)
    {
        using ArrayPoolListRef<GeneratedAccountChanges> sortedAccounts = item.GetSortedAccountChanges();
        using ArrayPoolListRef<AccountChangesDecoder.EncodingLengths> accountLengths = new(sortedAccounts.Count, sortedAccounts.Count);
        PrepareGeneratedLengths(sortedAccounts.AsSpan(), accountLengths.AsSpan(), rlpBehaviors, out int contentLength);
        EncodeGeneratedPrepared(ref writer, sortedAccounts.AsSpan(), accountLengths.AsSpan(), contentLength, rlpBehaviors);
    }

    private static int GetContentLength(ReadOnlyBlockAccessList item, RlpBehaviors rlpBehaviors)
    {
        AccountChangesDecoder decoder = AccountChangesDecoder.Instance;
        int contentLength = 0;
        foreach (ReadOnlyAccountChanges a in item.AccountChanges)
        {
            contentLength += decoder.GetLength(a, rlpBehaviors);
        }
        return contentLength;
    }

    private static int GetContentLength(GeneratedBlockAccessList item, RlpBehaviors rlpBehaviors)
    {
        AccountChangesDecoder decoder = AccountChangesDecoder.Instance;
        int contentLength = 0;
        foreach (GeneratedAccountChanges a in item.AccountChanges)
        {
            contentLength += decoder.GetLength(a, rlpBehaviors);
        }
        return contentLength;
    }

    private static void PrepareReadOnlyLengths(
        scoped ReadOnlySpan<ReadOnlyAccountChanges> accounts,
        scoped Span<AccountChangesDecoder.EncodingLengths> accountLengths,
        RlpBehaviors rlpBehaviors,
        out int contentLength)
    {
        Debug.Assert(accountLengths.Length >= accounts.Length);

        contentLength = 0;
        for (int i = 0; i < accounts.Length; i++)
        {
            AccountChangesDecoder.EncodingLengths accountLength = AccountChangesDecoder.PrepareEncodingLengths(accounts[i], rlpBehaviors);
            accountLengths[i] = accountLength;
            contentLength += Rlp.LengthOfSequence(accountLength.ContentLength);
        }
    }

    private static void PrepareGeneratedLengths(
        scoped ReadOnlySpan<GeneratedAccountChanges> sortedAccounts,
        scoped Span<AccountChangesDecoder.EncodingLengths> accountLengths,
        RlpBehaviors rlpBehaviors,
        out int contentLength)
    {
        Debug.Assert(accountLengths.Length >= sortedAccounts.Length);

        contentLength = 0;
        for (int i = 0; i < sortedAccounts.Length; i++)
        {
            AccountChangesDecoder.EncodingLengths accountLength = AccountChangesDecoder.PrepareEncodingLengths(sortedAccounts[i], rlpBehaviors);
            accountLengths[i] = accountLength;
            contentLength += Rlp.LengthOfSequence(accountLength.ContentLength);
        }
    }

    private static void EncodeReadOnlyPrepared(
        ref RlpWriter writer,
        scoped ReadOnlySpan<ReadOnlyAccountChanges> accounts,
        scoped ReadOnlySpan<AccountChangesDecoder.EncodingLengths> accountLengths,
        int contentLength,
        RlpBehaviors rlpBehaviors)
    {
        Debug.Assert(accountLengths.Length >= accounts.Length);

        RlpSequence sequence = writer.StartSequence(contentLength);
        AccountChangesDecoder accountChangesDecoder = AccountChangesDecoder.Instance;
        for (int i = 0; i < accounts.Length; i++)
        {
            accountChangesDecoder.EncodePrepared(ref writer, accounts[i], in accountLengths[i], rlpBehaviors);
        }

        writer.EndSequence(sequence);
    }

    private static void EncodeGeneratedPrepared(
        ref RlpWriter writer,
        scoped ReadOnlySpan<GeneratedAccountChanges> sortedAccounts,
        scoped ReadOnlySpan<AccountChangesDecoder.EncodingLengths> accountLengths,
        int contentLength,
        RlpBehaviors rlpBehaviors)
    {
        Debug.Assert(accountLengths.Length >= sortedAccounts.Length);

        RlpSequence sequence = writer.StartSequence(contentLength);
        AccountChangesDecoder accountChangesDecoder = AccountChangesDecoder.Instance;
        for (int i = 0; i < sortedAccounts.Length; i++)
        {
            accountChangesDecoder.EncodePrepared(ref writer, sortedAccounts[i], in accountLengths[i], rlpBehaviors);
        }

        writer.EndSequence(sequence);
    }

    [DoesNotReturn, StackTraceHidden]
    private static void ThrowAccountChangesOutOfOrder() =>
        throw new RlpReaderException("Account changes were in incorrect order.");

}
