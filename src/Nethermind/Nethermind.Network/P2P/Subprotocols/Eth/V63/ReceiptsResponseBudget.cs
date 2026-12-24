// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Network.P2P.Subprotocols.Eth.V63;

/// <summary>
/// Checks an encoded receipts response against the request it answers, before any receipt is decoded.
/// </summary>
/// <remarks>
/// A block has one receipt per transaction, so a response holding more blocks than were requested, or more receipts
/// for a block than it has transactions, cannot pass validation. Counting RLP items allocates nothing, which rejects
/// such a response without decoding the receipts it carries.
/// </remarks>
internal static class ReceiptsResponseBudget
{
    /// <summary>
    /// Throws when the receipts in <paramref name="content"/> exceed what the request allows.
    /// </summary>
    /// <param name="content">The encoded response.</param>
    /// <param name="fieldsBeforeReceipts">
    /// How many fields precede the receipts inside the response envelope (the request id, and for eth/70 the
    /// last-block-incomplete flag), or <see langword="null"/> when the response is the receipts list itself.
    /// </param>
    /// <param name="requestedBlocks">The number of blocks requested.</param>
    /// <param name="maxReceiptsPerBlock">
    /// Per requested block, the most receipts the response may hold for it, negative when unknown;
    /// blocks past its end have no limit.
    /// </param>
    /// <param name="firstBlockReceiptIndex">
    /// How many receipts of the first block an earlier response already returned; they do not count against its limit.
    /// </param>
    /// <param name="allowOmissions">Whether a short response may skip requested blocks.</param>
    /// <exception cref="SubprotocolException">The response holds more blocks or receipts than allowed.</exception>
    /// <exception cref="RlpReaderException">The response is not well-formed RLP.</exception>
    public static void ThrowIfExceeded(ReadOnlySpan<byte> content, int? fieldsBeforeReceipts, int requestedBlocks,
        ReadOnlySpan<int> maxReceiptsPerBlock, long firstBlockReceiptIndex = 0, bool allowOmissions = false)
    {
        try
        {
            CheckCounts(content, fieldsBeforeReceipts, requestedBlocks, maxReceiptsPerBlock, firstBlockReceiptIndex, allowOmissions);
        }
        catch (RlpReaderException e) when (e.Message.StartsWith("RLP data is truncated", StringComparison.Ordinal))
        {
            throw new RlpReaderException("Receipts response is truncated.", e);
        }
    }

    private static void CheckCounts(ReadOnlySpan<byte> content, int? fieldsBeforeReceipts, int requestedBlocks,
        ReadOnlySpan<int> maxReceiptsPerBlock, long firstBlockReceiptIndex, bool allowOmissions)
    {
        RlpReader ctx = new(content);
        if (fieldsBeforeReceipts is int fields)
        {
            ctx = ctx.EnterSequence(out _);
            for (int i = 0; i < fields; i++)
            {
                ctx.SkipItem();
            }
        }

        RlpReader blocksReader = ctx.EnterSequence(out _);
        int blocks = CountItems(blocksReader, requestedBlocks + 1);
        if (blocks > requestedBlocks)
        {
            ThrowExceeded($"{blocks} blocks for {requestedBlocks} requested");
        }

        if (allowOmissions && blocks < requestedBlocks)
        {
            CheckSparseCounts(blocksReader, blocks, requestedBlocks - blocks, maxReceiptsPerBlock);
            return;
        }

        int limitedBlocks = Math.Min(blocks, maxReceiptsPerBlock.Length);
        for (int i = 0; i < limitedBlocks; i++)
        {
            long maxReceipts = maxReceiptsPerBlock[i];
            if (i == 0 && maxReceipts >= 0)
            {
                maxReceipts = Math.Max(maxReceipts - firstBlockReceiptIndex, 0);
            }

            if (maxReceipts < 0 || !blocksReader.IsNextSequence)
            {
                blocksReader.SkipItem();
                continue;
            }

            if (CountItems(blocksReader.EnterSequence(out _), (int)maxReceipts + 1) > maxReceipts)
            {
                ThrowExceeded($"more than {maxReceipts} receipts for block {i}");
            }

            blocksReader.SkipItem();
        }
    }

    private static void CheckSparseCounts(RlpReader blocks, int blockCount, int omissions, ReadOnlySpan<int> limits)
    {
        int position = 0;
        for (int i = 0; i < blockCount && position < limits.Length; i++, position++)
        {
            if (blocks.IsNextSequence)
            {
                RlpReader receipts = blocks.EnterSequence(out _);
                int counted = 0;
                // Use the earliest position that matches, leaving as many candidates as possible for later lists.
                while (position < limits.Length)
                {
                    int limit = limits[position];
                    if (limit < 0) break;

                    while (counted <= limit && receipts.HasNext)
                    {
                        receipts.SkipItem();
                        counted++;
                    }

                    if (counted == limit) break;
                    if (omissions == 0) ThrowMismatch(i, position);
                    omissions--;
                    position++;
                }
            }

            blocks.SkipItem();
        }
    }

    /// <summary>Counts the items of <paramref name="reader"/>, and stops at <paramref name="max"/>.</summary>
    private static int CountItems(RlpReader reader, int max)
    {
        int count = 0;
        for (; count < max && reader.HasNext; count++)
        {
            reader.SkipItem();
        }

        return count;
    }

    [StackTraceHidden, DoesNotReturn]
    private static void ThrowMismatch(int list, int position) =>
        throw new SubprotocolException($"Receipts response does not match the request: receipt list {list} matches no requested block from block {position}");

    [StackTraceHidden, DoesNotReturn]
    private static void ThrowExceeded(string detail) => throw new SubprotocolException($"Receipts response exceeds the request: {detail}");
}
