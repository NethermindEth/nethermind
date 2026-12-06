// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Numerics;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// The DA budget of an ordinary block: every Sync interval, the K blocks a batch posted at its end settles, must fit the
/// blobs one posting may carry at the interval's end and at every L1 fork announced after it. The bytes are the upstream
/// upper bounds on the V0 operations columns: per block 25 bytes of counts and metadata runs plus its extra data, and per
/// transaction its EIP-2718 bytes with their varint length.
/// </summary>
/// <remarks>rX:crates/eez-composer/src/composer/sequencing.rs:108, rX:crates/eez-payload-codec/src/block_size.rs:84.</remarks>
internal sealed class RollupXSequencingDa(IBlockTree blockTree, NativeL1Rules l1Rules, ulong syncInterval, ulong blockSeconds, ulong maxBlobs)
{
    /// <summary>The bytes of a block without transactions or extra data.</summary>
    public const int EmptyBlockBytes = 25;

    /// <summary>The bytes of the largest history import, which every block reserves before it is selected.</summary>
    public static readonly int HistoryReserveBytes = Item(NativeHistoryEnvelope.CreateBlocks(ulong.MaxValue, LargestImport()).Encode().Length);

    /// <returns>The most bytes the child of <paramref name="parent"/> at <paramref name="timestamp"/> may take, its history import included.</returns>
    /// <param name="l1Number">The latest L1 block, after which the interval's batch is posted.</param>
    /// <exception cref="EezSequencerException">The interval does not fit the blob allowance even without the block.</exception>
    public int BlockLimit(BlockHeader parent, ulong timestamp, ulong l1Number)
    {
        ulong next = parent.Number + 1;
        ulong boundary = next + (syncInterval - next % syncInterval) % syncInterval;
        if (next == boundary) return EmptyBlockBytes + HistoryReserveBytes;

        ulong remaining = boundary - next;
        ulong capacity = Allowance(timestamp + remaining * blockSeconds, l1Number) * BlobStream.DataBytesPerBlob;
        ulong previous = 0;
        Hash256 hash = parent.Hash!;
        for (ulong number = parent.Number; number > boundary - syncInterval; number--)
        {
            Block block = blockTree.FindBlock(hash, BlockTreeLookupOptions.None) is { } found && found.Number == number
                ? found
                : throw new EezSequencerException($"Block {number} of the interval ending at {boundary} is not available.");
            previous += (ulong)BlockBytes(block);
            hash = block.ParentHash!;
        }

        int limit = ItemLimit(capacity, previous + remaining * EmptyBlockBytes + (ulong)HistoryReserveBytes, syncInterval);
        return limit < EmptyBlockBytes
            ? throw new EezSequencerException($"The blob allowance cannot carry an empty interval ending at block {boundary}.")
            : limit;
    }

    /// <returns>
    /// The most bytes one block may take in a fresh Sync interval after <paramref name="head"/>, with every other block of
    /// the interval empty: what one ordinary transaction may take with its block.
    /// </returns>
    /// <exception cref="EezSequencerException">The blob allowance cannot carry an empty interval.</exception>
    /// <remarks>rX:crates/eez-composer/src/composer.rs:2126, rX:crates/eez-composer/src/composer/sequencing.rs:131,244.</remarks>
    public int TransactionLimit(BlockHeader head)
    {
        ulong others = syncInterval - 1;
        ulong capacity = Allowance(head.Timestamp + blockSeconds + others * blockSeconds, 0) * BlobStream.DataBytesPerBlob;
        int limit = ItemLimit(capacity, others * EmptyBlockBytes + (ulong)HistoryReserveBytes, syncInterval);
        return limit < EmptyBlockBytes
            ? throw new EezSequencerException("The blob allowance cannot carry an empty interval.")
            : limit;
    }

    /// <returns>The bytes of <paramref name="block"/>'s transactions and metadata.</returns>
    public static int BlockBytes(Block block)
    {
        int bytes = EmptyBlockBytes + block.Header.ExtraData.Length;
        foreach (Transaction transaction in block.Transactions) bytes += TransactionBytes(transaction);
        return bytes;
    }

    public static int TransactionBytes(Transaction transaction) => Item(TxDecoder.Instance.GetLength(transaction, RlpBehaviors.SkipTypedWrapping));

    /// <summary>The bytes of one transaction column item: its length as a varint, then its bytes.</summary>
    public static int Item(int bytes) => bytes + VarintLength((uint)bytes);

    /// <remarks>rX:crates/eez-payload-codec/src/v0.rs:528.</remarks>
    internal static int VarintLength(uint value) => (Math.Max(32 - BitOperations.LeadingZeroCount(value), 1) + 6) / 7;

    /// <summary>The most item bytes besides <paramref name="fixedBytes"/> whose interval of <paramref name="blocks"/> blocks fits <paramref name="capacity"/>.</summary>
    /// <remarks>rX:crates/eez-composer/src/composer/sequencing.rs:37.</remarks>
    internal static int ItemLimit(ulong capacity, ulong fixedBytes, ulong blocks)
    {
        if (!Fits(0)) throw new EezSequencerException("The retained interval already exceeds the blob allowance.");
        ulong low = 0;
        ulong high = capacity;
        while (low < high)
        {
            ulong middle = low + (high - low + 1) / 2;
            if (Fits(middle)) low = middle;
            else high = middle - 1;
        }

        return (int)Math.Min(low, int.MaxValue);

        bool Fits(ulong item) => StreamLength(IntervalPayloadBound(blocks, fixedBytes + item)) <= capacity;
    }

    /// <remarks>rX:crates/eez-payload-codec/src/v0.rs:562.</remarks>
    internal static ulong IntervalPayloadBound(ulong blocks, ulong items) => 1 + (ulong)VarintLength(checked((uint)blocks)) + items;

    /// <summary>The native stream around <paramref name="operations"/> bytes: version, operation type, chain id, length and close marker.</summary>
    /// <remarks>rX:crates/eez-blob-codec/src/lib.rs:373.</remarks>
    internal static ulong StreamLength(ulong operations) => operations + 1 + 1 + sizeof(ulong) + (ulong)VarintLength((uint)Math.Min(operations, uint.MaxValue)) + 1;

    /// <summary>The fewest blobs one posting may carry at <paramref name="timestamp"/> or at any L1 fork after it.</summary>
    private ulong Allowance(ulong timestamp, ulong l1Number)
    {
        ulong blobs = Math.Min(l1Rules.PostingBlobLimit(timestamp, l1Number), maxBlobs);
        foreach (ForkActivation activation in l1Rules.Specs.TransitionActivations)
        {
            if (activation.Timestamp is { } at && at > timestamp) blobs = Math.Min(blobs, Math.Min(l1Rules.PostingBlobLimit(at, l1Number), maxBlobs));
        }

        return blobs;
    }

    private static NativeHistoryBlock[] LargestImport()
    {
        NativeHistoryBlock[] blocks = new NativeHistoryBlock[NativeHistoryCall.MaxHashes];
        byte[] bytes = new byte[ValueHash256.MemorySize];
        Array.Fill(bytes, (byte)0xff);
        ValueHash256 hash = new(bytes);
        for (int i = 0; i < blocks.Length; i++) blocks[i] = new NativeHistoryBlock(ulong.MaxValue - (ulong)blocks.Length + (ulong)i + 1, hash);
        return blocks;
    }
}
