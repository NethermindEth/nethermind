// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;
using ILogger = Nethermind.Logging.ILogger;

namespace Nethermind.Merge.Plugin;

public class TestingRpcModule(
    IBlockProducerEnvFactory blockProducerEnvFactory,
    IMainStateBlockProducerEnvFactory mainStateBlockProducerEnvFactory,
    IGasLimitCalculator gasLimitCalculator,
    ISpecProvider specProvider,
    IBlockFinder blockFinder,
    IBlockTree blockTree,
    IProcessExitSource processExitSource,
    IBlockProcessingQueue processingQueue,
    ILogManager logManager)
    : ITestingRpcModule, IDisposable
{
    private readonly ILogger _logger = logManager.GetClassLogger<TestingRpcModule>();
    private readonly SemaphoreSlim _commitLock = new(1, 1);

    // The commit pass updates the head without re-processing, so it must run on the main
    // world state to persist the produced post-state. Reuse across calls is safe because
    // BranchProcessor.Process opens a fresh world-state scope on entry.
    private readonly IBlockProducerEnv _commitEnv = mainStateBlockProducerEnvFactory.CreatePersistent();

    private IBlockProducerEnv? _buildEnv;
    private int _buildEnvInUse;

    public void Dispose() => _commitLock.Dispose();

    public async Task<ResultWrapper<object>> testing_buildBlockV1(Hash256 parentBlockHash, PayloadAttributes payloadAttributes, IEnumerable<byte[]>? txRlps, byte[]? extraData = null)
    {
        Block? parentBlock = blockFinder.FindBlock(parentBlockHash);
        if (parentBlock is null)
            return ResultWrapper<object>.Fail("unknown parent block", MergeErrorCodes.InvalidPayloadAttributes);

        // A parent answered VALID a moment ago may still be committing; production needs its state.
        await processingQueue.WaitForExecutedCopyAsync(parentBlockHash, TimeSpan.FromSeconds(1));

        if (Interlocked.CompareExchange(ref _buildEnvInUse, 1, 0) == 0)
        {
            try
            {
                return Build(_buildEnv ??= blockProducerEnvFactory.CreatePersistent());
            }
            finally
            {
                Volatile.Write(ref _buildEnvInUse, 0);
            }
        }

        await using ScopedBlockProducerEnv transient = blockProducerEnvFactory.CreateTransient();
        return Build(transient);

        ResultWrapper<object> Build(IBlockProducerEnv env)
        {
            FeesTracer feesTracer = new();
            ResultWrapper<ProducedBlock> produced = ProduceBlock(
                env, parentBlock.Header, payloadAttributes, txRlps, extraData,
                nameof(testing_buildBlockV1), processExitSource.Token,
                feesTracer, ProcessingOptions.ProducingBlock);
            if (produced.Result.ResultType == ResultType.Failure)
                return ResultWrapper<object>.Fail(produced.Result.Error!, produced.ErrorCode);

            // A built block is only returned, never kept.
            produced.Data.Settle?.Invoke(produced.Data.Block, false);
            if (_logger.IsDebug) _logger.Debug($"testing_buildBlockV1 produced payload for block {produced.Data.Block.Header.ToString(BlockHeader.Format.Short)}.");
            return ResultWrapper<object>.Success(CreateGetPayloadResult(produced.Data.Block, feesTracer.Fees, produced.Data.Spec));
        }
    }

    public async Task<ResultWrapper<Hash256>> testing_commitBlockV1(
        PayloadAttributes payloadAttributes, IEnumerable<byte[]>? txRlps, byte[]? extraData = null)
    {
        CancellationToken exitToken = processExitSource.Token;
        try
        {
            await _commitLock.WaitAsync(exitToken);
        }
        catch (OperationCanceledException)
        {
            return ResultWrapper<Hash256>.Fail("node is shutting down", ErrorCodes.InternalError);
        }

        try
        {
            if (blockTree.Head?.Header is not BlockHeader chainHead)
                return ResultWrapper<Hash256>.Fail("chain head not found", ErrorCodes.InternalError);

            // ForceProcessing: the produced block is not yet better than the current head.
            // Persistence is decided by the env's (main) world state, not by these options.
            const ProcessingOptions ProducerOptions =
                ProcessingOptions.NoValidation
                | ProcessingOptions.ForceProcessing
                | ProcessingOptions.DoNotUpdateHead
                | ProcessingOptions.StoreReceipts;

            ResultWrapper<ProducedBlock> produced = ProduceBlock(
                _commitEnv, chainHead, payloadAttributes, txRlps, extraData,
                nameof(testing_commitBlockV1), exitToken,
                NullBlockTracer.Instance, ProducerOptions);
            if (produced.Result.ResultType == ResultType.Failure)
                return ResultWrapper<Hash256>.Fail(produced.Result.Error!, produced.ErrorCode);

            ResultWrapper<Hash256> committed;
            try
            {
                committed = CommitAsMainChain(produced.Data.Block);
            }
            catch
            {
                // The head may have moved before the failure: the block is settled as the chain now has it, or as kept
                // when the chain cannot tell.
                SettleAfterFailure(produced.Data.Settle, produced.Data.Block, askChain: true);
                throw;
            }
            produced.Data.Settle?.Invoke(produced.Data.Block, committed.Result.ResultType == ResultType.Success);
            return committed;
        }
        finally
        {
            _commitLock.Release();
        }
    }

    private readonly record struct ProducedBlock(Block Block, IReleaseSpec Spec, Action<Block, bool>? Settle);

    private ResultWrapper<ProducedBlock> ProduceBlock(
        IBlockProducerEnv env,
        BlockHeader parent,
        PayloadAttributes payloadAttributes,
        IEnumerable<byte[]>? txRlps,
        byte[]? extraData,
        string operationName,
        CancellationToken cancellationToken,
        IBlockTracer tracer,
        ProcessingOptions options)
    {
        IReleaseSpec spec = specProvider.GetSpec(new ForkActivation(parent.Number + 1, payloadAttributes.Timestamp));
        BlockHeader header = PrepareBlockHeader(parent, payloadAttributes, spec, extraData);

        MempoolTransaction[] transactions;
        try
        {
            IEnumerable<MempoolTransaction> txs = txRlps is null
                ? env.TxSource.GetTransactions(parent, header, header.GasLimit, payloadAttributes, filterSource: true)
                : DecodeTransactions(txRlps);

            transactions = txs.ToArray();
        }
        catch (RlpReaderException e)
        {
            return ResultWrapper<ProducedBlock>.Fail($"invalid transaction RLP: {e.Message}", ErrorCodes.InvalidInput);
        }

        header.TxRoot = TxTrie.CalculateRoot(Array.ConvertAll(transactions, static tx => tx.Transaction));
        BlockToProduce block = new(header, transactions, [], spec.WithdrawalsEnabled ? (payloadAttributes.Withdrawals ?? []) : null);

        Block? processedBlock;
        try
        {
            processedBlock = env.ChainProcessor.Process(block, options, tracer, cancellationToken);
        }
        catch
        {
            SettleAfterFailure(block.Settle, block, askChain: false);
            throw;
        }

        if (processedBlock is null)
        {
            // The producer may have set something aside before the processing failed.
            block.Settle?.Invoke(block, false);
            return cancellationToken.IsCancellationRequested
                ? ResultWrapper<ProducedBlock>.Fail("node is shutting down", ErrorCodes.InternalError)
                : ResultWrapper<ProducedBlock>.Fail("payload processing failed", ErrorCodes.InternalError);
        }

        if (txRlps is not null && FindListMismatch(transactions, processedBlock.Transactions, block.MandatoryPrefix) is { } error)
        {
            if (_logger.IsWarn) _logger.Warn($"{operationName} failed: {error}");
            block.Settle?.Invoke(processedBlock, false);
            return ResultWrapper<ProducedBlock>.Fail(error, ErrorCodes.InvalidInput);
        }

        return ResultWrapper<ProducedBlock>.Success(new ProducedBlock(processedBlock, spec, block.Settle));
    }

    /// <summary>
    /// Settles <paramref name="block"/> on an exit by exception. With <paramref name="askChain"/> (a commit that threw),
    /// as the chain has it by then: kept if it is on the main chain, and kept as well when the chain cannot tell, since
    /// what was set aside for a block that is canonical cannot be rebuilt once dropped, while keeping it for one that is
    /// not costs only what was kept. As dropped otherwise. A failure to read the chain or to settle is logged, so the
    /// exception that ended the call stays the one its caller gets.
    /// </summary>
    private void SettleAfterFailure(Action<Block, bool>? settle, Block block, bool askChain)
    {
        if (settle is null) return;
        bool kept = false;
        if (askChain)
        {
            try
            {
                kept = blockTree.IsMainChain(block.Header);
            }
            catch (Exception e)
            {
                kept = true;
                if (_logger.IsError) _logger.Error($"Whether block {block.ToString(Block.Format.Short)} is canonical after a failed commit could not be read; it is settled as kept", e);
            }
        }

        try
        {
            settle(block, kept);
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error($"Settling block {block.ToString(Block.Format.Short)} after a failed call failed", e);
        }
    }

    /// <summary>
    /// Why the built block does not carry exactly the <paramref name="requested"/> transactions in their order, alone or
    /// after the producer's own <paramref name="mandatoryPrefix"/>; null when it does.
    /// </summary>
    private static string? FindListMismatch(MempoolTransaction[] requested, Transaction[] included, Transaction[]? mandatoryPrefix)
    {
        if (Carries(included, 0, requested)) return null;

        int skipped = mandatoryPrefix is { Length: > 0 } prefix && StartsWith(included, prefix) ? prefix.Length : 0;
        if (skipped > 0 && Carries(included, skipped, requested)) return null;

        int count = included.Length - skipped;
        if (count < requested.Length) return $"expected {requested.Length} transactions but only {count} were included";
        for (int i = 0; i < requested.Length; i++)
        {
            Hash256 wanted = HashOf(requested[i].Transaction);
            Hash256 found = HashOf(included[skipped + i]);
            if (found != wanted) return $"requested transaction {i} is {wanted}, but the block carries {found} there";
        }
        return $"expected {requested.Length} transactions but {count} were included";
    }

    /// <summary>Whether <paramref name="included"/>, from <paramref name="offset"/> on, is exactly <paramref name="requested"/>.</summary>
    private static bool Carries(Transaction[] included, int offset, MempoolTransaction[] requested)
    {
        if (included.Length - offset != requested.Length) return false;
        for (int i = 0; i < requested.Length; i++)
        {
            if (HashOf(included[offset + i]) != HashOf(requested[i].Transaction)) return false;
        }
        return true;
    }

    private static bool StartsWith(Transaction[] included, Transaction[] prefix)
    {
        if (included.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++)
        {
            if (HashOf(included[i]) != HashOf(prefix[i])) return false;
        }
        return true;
    }

    private static Hash256 HashOf(Transaction transaction) => transaction.Hash ?? transaction.CalculateHash();

    /// <summary>
    /// Advance the canonical head to an already-processed block via
    /// <see cref="IBlockTree.TryUpdateMainChain"/>, bypassing the main BlockchainProcessor.
    /// </summary>
    private ResultWrapper<Hash256> CommitAsMainChain(Block processedBlock)
    {
        if (processedBlock.Hash is null)
            return ResultWrapper<Hash256>.Fail("processed block has no hash", ErrorCodes.InternalError);

        AddBlockResult addBlockResult = blockTree.SuggestBlock(processedBlock, BlockTreeSuggestOptions.ForceDontSetAsMain);
        if (addBlockResult is not (AddBlockResult.Added or AddBlockResult.AlreadyKnown))
        {
            if (_logger.IsWarn) _logger.Warn($"Failed to commit block: {addBlockResult}");
            return ResultWrapper<Hash256>.Fail($"failed to commit block: {addBlockResult}", ErrorCodes.InternalError);
        }

        // forceUpdateHeadBlock: true is required for post-merge chains where TotalDifficulty=0
        // and TTD != 0; without it MoveToMain skips UpdateHeadBlock and the next commit
        // reads a stale head.
        if (!blockTree.TryUpdateMainChain(processedBlock.Header, wereProcessed: true, forceUpdateHeadBlock: true, preloadedBlocks: [processedBlock]))
            return ResultWrapper<Hash256>.Fail("canonical chain update was refused", ErrorCodes.ResourceUnavailable);

        if (_logger.IsDebug) _logger.Debug($"testing_commitBlockV1 committed block {processedBlock.Header.ToString(BlockHeader.Format.Short)} with hash {processedBlock.Hash}");
        return ResultWrapper<Hash256>.Success(processedBlock.Hash);
    }

    private BlockHeader PrepareBlockHeader(BlockHeader parent, PayloadAttributes payloadAttributes, IReleaseSpec spec, byte[]? extraData)
    {
        Address blockAuthor = payloadAttributes.SuggestedFeeRecipient ?? Address.Zero;
        BlockHeader header = new(
            parent.Hash!,
            Keccak.OfAnEmptySequenceRlp,
            blockAuthor,
            UInt256.Zero,
            parent.Number + 1,
            payloadAttributes.GetGasLimit(parent, gasLimitCalculator),
            payloadAttributes.Timestamp,
            extraData ?? [])
        {
            Author = blockAuthor,
            MixHash = payloadAttributes.PrevRandao,
            ParentBeaconBlockRoot = payloadAttributes.ParentBeaconBlockRoot,
            SlotNumber = payloadAttributes.SlotNumber
        };

        UInt256 difficulty = UInt256.Zero;
        header.Difficulty = difficulty;
        header.TotalDifficulty = parent.TotalDifficulty + difficulty;

        header.IsPostMerge = true;
        header.BaseFeePerGas = BaseFeeCalculator.Calculate(parent, spec);

        if (spec.IsEip4844Enabled)
        {
            header.BlobGasUsed = 0;
            header.ExcessBlobGas = BlobGasCalculator.CalculateExcessBlobGas(parent, spec);
        }

        if (spec.WithdrawalsEnabled)
        {
            header.WithdrawalsRoot = payloadAttributes.Withdrawals is null
                ? Keccak.EmptyTreeHash
                : WithdrawalTrie.CalculateRoot(payloadAttributes.Withdrawals);
        }

        return header;
    }

    private static IEnumerable<MempoolTransaction> DecodeTransactions(IEnumerable<byte[]> txRlps)
    {
        foreach (byte[] txRlp in txRlps)
            yield return Rlp.Decode<Transaction>(txRlp, RlpBehaviors.SkipTypedWrapping)
                ?? throw new RlpReaderException("Transaction decoding returned null.");
    }

    private static object CreateGetPayloadResult(Block processedBlock, UInt256 blockFees, IReleaseSpec spec)
    {
        processedBlock.ExecutionRequests ??= ExecutionRequestExtensions.EmptyRequests;
        processedBlock.Header.RequestsHash ??= ExecutionRequestExtensions.EmptyRequestsHash;

        return spec.IsEip7928Enabled
            ? new GetPayloadV6DirectResponse(processedBlock, blockFees, new BlobsBundleV2(processedBlock), processedBlock.ExecutionRequests, shouldOverrideBuilder: false)
            : new GetPayloadV5DirectResponse(processedBlock, blockFees, new BlobsBundleV2(processedBlock), processedBlock.ExecutionRequests, shouldOverrideBuilder: false);
    }
}
