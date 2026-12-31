// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.EraE.E2Store;
using BodyForm = Nethermind.Era1.BodyForm;
using ArchiveBodyDecoder = Nethermind.Era1.ArchiveBodyDecoder;
using AccumulatorCalculator = Nethermind.Era1.AccumulatorCalculator;
using EraException = Nethermind.Era1.Exceptions.EraException;
using EraVerificationException = Nethermind.Era1.Exceptions.EraVerificationException;
using Nethermind.EraE.Proofs;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;

namespace Nethermind.EraE.Archive;

public sealed class EraReader(E2StoreReader e2) : IAsyncEnumerable<(Block, TxReceipt[])>, IDisposable
{
    private readonly EraSlimReceiptDecoder _slimReceiptDecoder = new();
    private readonly ReceiptMessageDecoder _fullReceiptDecoder = new();
    private readonly IRlpDecoder<BlockBody> _blockBodyDecoder = Rlp.GetDecoderOrThrow<BlockBody>();
    private readonly IRlpDecoder<BlockHeader> _headerDecoder = Rlp.GetDecoderOrThrow<BlockHeader>();

    public ulong FirstBlock => e2.First;
    public ulong LastBlock => e2.LastBlock;

    public EraReader(string fileName) : this(new E2StoreReader(fileName)) { }

    public async IAsyncEnumerator<(Block, TxReceipt[])> GetAsyncEnumerator(CancellationToken cancellation = default)
    {
        for (ulong blockNumber = e2.First; blockNumber <= e2.LastBlock; blockNumber++)
        {
            (Block block, _, TxReceipt[] receipts, _) = await ReadBlockAndReceipts(blockNumber, BodyForm.Decoded, cancellation);
            yield return (block, receipts);
        }
    }

    public async Task<(Block, TxReceipt[])> GetBlockByNumber(ulong number, CancellationToken cancellation = default)
    {
        if (number < e2.First)
            throw new ArgumentOutOfRangeException(nameof(number), $"Cannot be less than first block {e2.First}.");
        if (number > e2.LastBlock)
            throw new ArgumentOutOfRangeException(nameof(number), $"Cannot exceed last block {e2.LastBlock}.");

        (Block block, _, TxReceipt[] receipts, _) = await ReadBlockAndReceipts(number, BodyForm.Decoded, cancellation);
        return (block, receipts);
    }

    /// <summary>Reads a block, its body as stored in the archive, and the receipts.</summary>
    /// <remarks>Dispose the body when done.</remarks>
    public async Task<(Block Block, ArrayPoolList<byte> Body, TxReceipt[] Receipts, UInt256? TotalDifficulty)> GetEncodedBlockByNumber(ulong number, CancellationToken cancellation = default)
    {
        if (number < e2.First)
            throw new ArgumentOutOfRangeException(nameof(number), $"Cannot be less than first block {e2.First}.");
        if (number > e2.LastBlock)
            throw new ArgumentOutOfRangeException(nameof(number), $"Cannot exceed last block {e2.LastBlock}.");

        (Block block, ArrayPoolList<byte>? body, TxReceipt[] receipts, UInt256? totalDifficulty) = await ReadBlockAndReceipts(number, BodyForm.DecodedAndEncoded, cancellation);
        return (block, body!, receipts, totalDifficulty);
    }

    /// <summary>Whether the file stores an accumulator root. A post-merge epoch has none.</summary>
    internal bool HasAccumulatorRoot => e2.AccumulatorRootOffset >= 0;

    public ValueHash256 ReadAccumulatorRoot()
    {
        long offset = e2.AccumulatorRootOffset;
        if (offset < 0)
            throw new EraException(e2.HasTotalDifficulty
                ? "This EraE file has TotalDifficulty entries but no AccumulatorRoot."
                : "This EraE file does not contain an AccumulatorRoot (post-merge epoch).");

        e2.ReadEntryAndDecode(
            offset,
            static buffer => new ValueHash256(buffer.Span),
            EntryTypes.AccumulatorRoot,
            out ValueHash256 root);

        return root;
    }

    public async Task<ValueHash256> VerifyContent(
        ISpecProvider specProvider,
        IBlockValidator blockValidator,
        int verifyConcurrency = 0,
        Validator? validator = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(specProvider);
        ArgumentNullException.ThrowIfNull(blockValidator);

        if (verifyConcurrency <= 0)
            verifyConcurrency = Environment.ProcessorCount;

        ulong startBlock = e2.First;
        int blockCount = (int)e2.BlockCount;
        ulong? mergeBlock = specProvider.MergeBlockNumber?.BlockNumber;
        bool hasTotalDifficulty = e2.HasTotalDifficulty;
        if (!hasTotalDifficulty)
        {
            if (validator?.HasTrustedAccumulator(startBlock) == true)
                throw new EraVerificationException($"Missing AccumulatorRoot for epoch starting at block {startBlock}.");
            if (mergeBlock is { } firstPostMerge && startBlock < firstPostMerge)
                throw new EraVerificationException($"Missing AccumulatorRoot for pre-merge block {startBlock}.");
        }

        (Hash256 Hash, UInt256 Td, bool IsPreMerge)[]? blockMeta = hasTotalDifficulty
            ? new (Hash256 Hash, UInt256 Td, bool IsPreMerge)[blockCount]
            : null;

        ConcurrentQueue<ulong> blockNumbers = new();
        for (ulong n = startBlock; n <= e2.LastBlock; n++)
        {
            blockNumbers.Enqueue(n);
        }

        Task[] workers = new Task[verifyConcurrency];
        for (int i = 0; i < verifyConcurrency; i++)
        {
            workers[i] = Task.Run(async () =>
            {
                while (blockNumbers.TryDequeue(out ulong blockNumber))
                {
                    // The body is only checked against the header, which the encoded transactions are enough for.
                    (Block block, ArrayPoolList<byte>? encodedBody, TxReceipt[] receipts, UInt256? totalDifficulty) = await ReadBlockAndReceipts(blockNumber, BodyForm.EncodedTransactions, cancellation);

                    try
                    {
                        if (block.Header.Number != blockNumber)
                            throw new EraVerificationException($"Mismatched header number {block.Header.Number}. Block {blockNumber}.");

                        if (!hasTotalDifficulty && mergeBlock is null && !block.Header.IsPostMerge)
                            throw new EraVerificationException($"Missing AccumulatorRoot for pre-merge block {blockNumber}.");

                        if (!blockValidator.ValidateBodyAgainstHeader(block.Header, block.Body, out string? error))
                            throw new EraVerificationException($"Mismatched block body against header: {error}. Block {blockNumber}.");

                        Hash256 receiptRoot = ReceiptTrie.CalculateRoot(
                            specProvider.GetSpec(block.Header), receipts, _fullReceiptDecoder);
                        if (block.Header.ReceiptsRoot != receiptRoot)
                            throw new EraVerificationException($"Mismatched receipt root at block {blockNumber}.");

                        if (blockMeta is not null)
                        {
                            // Each block number is dequeued once, so each index has one writer.
                            int idx = (int)(block.Header.Number - startBlock);
                            blockMeta[idx] = (
                                block.Header.Hash!,
                                totalDifficulty ?? UInt256.Zero,
                                !block.Header.IsPostMerge);
                        }
                    }
                    finally
                    {
                        ArchiveBodyDecoder.Release(block.Body, encodedBody, BodyForm.EncodedTransactions);
                    }
                }
            }, cancellation);
        }

        await Task.WhenAll(workers);

        // Accumulator verification applies to pre-merge and transition epochs only.
        // Post-merge-only epochs have no AccumulatorRoot entry.
        // TODO: verify HistoricalRoots / HistoricalSummaries beacon proofs for post-merge epochs.
        if (blockMeta is null)
            return default;

        ValueHash256 storedRoot = ReadAccumulatorRoot();

        // Post-merge blocks are left out of the accumulator. Only the tail after the terminal block is post-merge,
        // so the file cannot leave out blocks of its choice by giving them zero difficulty.
        // The stored total difficulty is not compared with the terminal one: the public mainnet archive stores it too low.
        bool afterTerminalBlock = false;
        using AccumulatorCalculator calculator = new();
        for (int i = 0; i < blockMeta.Length; i++)
        {
            (Hash256 hash, UInt256 td, bool isPreMerge) = blockMeta[i];
            if (isPreMerge)
            {
                if (afterTerminalBlock)
                    throw new EraVerificationException($"Pre-merge block {startBlock + (ulong)i} follows a post-merge block.");

                calculator.Add(hash, td);
            }
            else if (!afterTerminalBlock)
            {
                if (i == 0 || specProvider.TerminalTotalDifficulty is null)
                    throw new EraVerificationException($"Post-merge block {startBlock + (ulong)i} does not follow the terminal block.");

                afterTerminalBlock = true;
            }
        }

        ValueHash256 computedRoot = calculator.ComputeRoot();
        if (computedRoot != storedRoot)
            throw new EraVerificationException("Computed accumulator root does not match stored AccumulatorRoot.");

        // Optional chain-integrity check: verify stored root against externally trusted accumulators.
        if (validator is not null && !validator.VerifyAccumulator(startBlock, storedRoot))
            throw new EraVerificationException("Stored AccumulatorRoot does not match trusted accumulator.");

        return storedRoot;
    }

    public ValueHash256 CalculateChecksum() => e2.CalculateChecksum();

    public void Dispose() => e2.Dispose();

    private async Task<(Block, ArrayPoolList<byte>?, TxReceipt[], UInt256?)> ReadBlockAndReceipts(ulong blockNumber, BodyForm bodyForm, CancellationToken cancellation)
    {
        long headerPos = e2.HeaderOffset(blockNumber);
        (BlockHeader header, _) = await e2.ReadSnappyCompressedEntryAndDecode(
            headerPos, DecodeHeader, EntryTypes.CompressedHeader, cancellation);

        // IsPostMerge is not RLP-serialized; restore it from Difficulty after decode.
        // Pre-merge blocks have Difficulty > 0, post-merge blocks have Difficulty == 0 (EIP-3675).
        header.IsPostMerge = header.Difficulty == 0;

        long bodyPos = e2.BodyOffset(blockNumber);
        ((BlockBody body, ArrayPoolList<byte>? encodedBody), _) = await e2.ReadSnappyCompressedEntryAndDecode(
            bodyPos, buffer => ArchiveBodyDecoder.Decode(buffer, bodyForm, _blockBodyDecoder), EntryTypes.CompressedBody, cancellation);

        try
        {
            long receiptsPos = e2.SlimReceiptsOffset(blockNumber);
            (TxReceipt[] receipts, _) = await e2.ReadSnappyCompressedEntryAndDecode(
                receiptsPos, _slimReceiptDecoder.Decode, EntryTypes.CompressedSlimReceipts, cancellation);

            UInt256? totalDifficulty = null;
            if (e2.HasTotalDifficulty)
            {
                long tdPos = e2.TotalDifficultyOffset(blockNumber);
                e2.ReadEntryAndDecode(
                    tdPos,
                    static buf => new UInt256(buf.Span, isBigEndian: false),
                    EntryTypes.TotalDifficulty,
                    out UInt256 td);
                totalDifficulty = td;
            }

            // Bloom is not stored in slim receipts; TxReceipt.Bloom auto-calculates from Logs on first access.
            return (new Block(header, body), encodedBody, receipts, totalDifficulty);
        }
        catch
        {
            ArchiveBodyDecoder.Release(body, encodedBody, bodyForm);
            throw;
        }
    }

    private BlockHeader DecodeHeader(Memory<byte> buffer)
    {
        RlpReader ctx = new(buffer.Span);
        return _headerDecoder.Decode(ref ctx)!;
    }
}
