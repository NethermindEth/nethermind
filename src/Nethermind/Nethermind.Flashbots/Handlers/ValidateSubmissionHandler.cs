// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Flashbots.Data;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.State.OverridableEnv;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Flashbots.Handlers;

public class ValidateSubmissionHandler(
    IHeaderValidator headerValidator,
    IBlockTree blockTree,
    IBlockValidator blockValidator,
    IOverridableEnv<ValidateSubmissionHandler.ProcessingEnv> blockProcessorEnv,
    ILogManager logManager,
    ISpecProvider specProvider,
    IFlashbotsConfig flashbotsConfig,
    IEthereumEcdsa ethereumEcdsa,
    IBlockProcessingQueue processingQueue)
{
    /// <summary>How long a bid waits for its parent's commit when the parent was answered VALID a moment ago.</summary>
    private static readonly TimeSpan ParentCommitWait = TimeSpan.FromSeconds(1);

    // NoValidation on purpose: the shared block validator is the merge plugin's InvalidBlockInterceptor, which
    // records into the process-wide InvalidChainTracker, so a node-local divergence on this RPC path could make
    // the Engine API reject the block. The header is compared with the execution outcome here instead.
    private const ProcessingOptions ValidateSubmissionProcessingOptions = ProcessingOptions.ReadOnlyChain
         | ProcessingOptions.IgnoreParentNotOnMainChain
         | ProcessingOptions.ForceProcessing
         | ProcessingOptions.StoreReceipts
         | ProcessingOptions.NoValidation;

    private readonly IBlockTree _blockTree = blockTree;
    private readonly IHeaderValidator _headerValidator = headerValidator;
    private readonly IBlockValidator _blockValidator = blockValidator;
    private readonly ILogger _logger = logManager!.GetClassLogger<ValidateSubmissionHandler>();
    private readonly IFlashbotsConfig _flashbotsConfig = flashbotsConfig;
    private readonly ISpecProvider _specProvider = specProvider;
    private readonly IEthereumEcdsa _ethereumEcdsa = ethereumEcdsa;
    private readonly IOverridableEnv<ProcessingEnv> _blockProcessorEnv = blockProcessorEnv;

    public async Task<ResultWrapper<FlashbotsResult>> ValidateSubmission(BuilderBlockValidationRequest request)
    {
        ExecutionPayloadV3 payload = request.ExecutionPayload.ToExecutionPayloadV3();

        if (request.ParentBeaconBlockRoot is null)
        {
            return FlashbotsResult.Invalid("Parent beacon block root must be set in the request");
        }

        payload.ParentBeaconBlockRoot = request.ParentBeaconBlockRoot;

        BlobsBundleV1 blobsBundle = request.BlobsBundle;

        string payloadStr = $"BuilderBlock: {payload}";

        if (_logger.IsInfo)
            _logger.Info($"blobs bundle blobs {blobsBundle.Blobs.Length} commits {blobsBundle.Commitments.Length} proofs {blobsBundle.Proofs.Length} commitments");

        Result<Block> decodingResult = payload.TryGetBlock();
        if (decodingResult.IsError)
        {
            if (_logger.IsTrace) _logger.Trace($"Invalid block: {decodingResult.Error}. Result of {payloadStr}.");
            return FlashbotsResult.Invalid($"Block {payload} could not be parsed as a block: {decodingResult.Error}");
        }
        Block block = decodingResult.Data;

        // A bid on a block answered VALID a moment ago can arrive while that block is still committing, and the
        // validation below replays on its state; a parent that is not committing returns at once.
        await processingQueue.WaitForExecutedCopyAsync(block.ParentHash!, ParentCommitWait);

        IReleaseSpec releaseSpec = _specProvider.GetSpec(block.Header);
        // The converter reads "0x" as the EIP-7668 bloom; before the fork it is the zero bloom, as it always was.
        if (block.Header.Bloom is { IsZeroLength: true } && !releaseSpec.IsEip7668Enabled) block.Header.Bloom = new Bloom();

        if (!ValidateBlock(block, request.Message, request.RegisteredGasLimit, releaseSpec, out string? error))
        {
            if (_logger.IsWarn) _logger.Warn($"Invalid block. Result of {payloadStr}. Error: {error}");
            return FlashbotsResult.Invalid(error ?? "Block validation failed");
        }

        if (!ValidateBlobsBundle(block.Transactions, blobsBundle, releaseSpec, out string? blobsError))
        {
            if (_logger.IsWarn) _logger.Warn($"Invalid blobs bundle. Result of {payloadStr}. Error: {blobsError}");
            return FlashbotsResult.Invalid(blobsError ?? "Blobs bundle validation failed");
        }

        return FlashbotsResult.Valid();
    }

    private bool ValidateBlock(Block block, BidTrace message, ulong registeredGasLimit, IReleaseSpec releaseSpec, out string? error)
    {
        error = null;

        if (message.ParentHash != block.Header.ParentHash)
        {
            error = $"Parent hash mismatch. Expected {message.ParentHash} but got {block.Header.ParentHash}";
            return false;
        }

        if (message.BlockHash != block.Header.Hash)
        {
            error = $"Block hash mismatch. Expected {message.BlockHash} but got {block.Header.Hash}";
            return false;
        }

        if (message.GasLimit != block.GasLimit)
        {
            error = $"Gas limit mismatch. Expected {message.GasLimit} but got {block.GasLimit}";
            return false;
        }

        if (message.GasUsed != block.GasUsed)
        {
            error = $"Gas used mismatch. Expected {message.GasUsed} but got {block.GasUsed}";
            return false;
        }

        Address feeRecipient = message.ProposerFeeRecipient;
        UInt256 expectedProfit = message.Value;

        if (!ValidatePayload(block, feeRecipient, expectedProfit, registeredGasLimit, _flashbotsConfig.UseBalanceDiffProfit, _flashbotsConfig.ExcludeWithdrawals, releaseSpec, out error))
        {
            return false;
        }

        _logger.Info($"Validated block Hash: {block.Header.Hash} Number: {block.Header.Number} ParentHash: {block.Header.ParentHash}");

        return true;
    }

    private bool ValidateBlobsBundle(Transaction[] transactions, BlobsBundleV1 blobsBundle, IReleaseSpec releaseSpec, out string? error)
    {
        bool proofLengthsValid = ShardBlobNetworkWrapper.TryJoinProofs(blobsBundle.Proofs, out byte[]? proofs);
        ShardBlobNetworkWrapper blobs = new(blobsBundle.Blobs, blobsBundle.Commitments, proofs ?? [], releaseSpec.BlobProofVersion);

        IBlobProofsVerifier verifier = IBlobProofsManager.For(releaseSpec.BlobProofVersion);

        using ArrayPoolListRef<byte[]> hashes = new(blobs.Blobs.Length);

        foreach (Transaction tx in transactions)
        {
            if (tx.BlobVersionedHashes is not null)
            {
                foreach (byte[]? blobHash in tx.BlobVersionedHashes)
                {
                    if (blobHash is not null)
                    {
                        hashes.Add(blobHash);
                    }
                }
            }
        }

        if (!proofLengthsValid || !verifier.ValidateLengths(blobs))
        {
            error = "Invalid blob lengths";
            return false;
        }

        if (!verifier.ValidateHashes(blobs, hashes.AsSpan()))
        {
            error = "Invalid blob hashes";
            return false;
        }

        if (!verifier.ValidateProofs(blobs))
        {
            error = "Invalid blob proofs";
            return false;
        }

        _logger.Info($"Validated blobs bundle with {blobsBundle.Blobs.Length} blobs, commitments: {blobsBundle.Commitments.Length}, proofs: {blobsBundle.Proofs.Length}");

        error = null;
        return true;
    }

    private bool ValidatePayload(Block block, Address feeRecipient, UInt256 expectedProfit, ulong registerGasLimit, bool useBalanceDiffProfit, bool excludeWithdrawals, IReleaseSpec releaseSpec, out string? error)
    {
        BlockHeader? parentHeader = _blockTree.FindHeader(block.ParentHash!, BlockTreeLookupOptions.DoNotCreateLevelIfMissing);

        if (parentHeader is null)
        {
            error = $"Parent header {block.ParentHash} not found";
            return false;
        }

        if (!ValidateBlockMetadata(block, registerGasLimit, parentHeader, releaseSpec, out error))
        {
            return false;
        }

        if (!RecoverSenderAddress(block, releaseSpec, out error))
        {
            return false;
        }

        BlockReceiptsTracer blockReceiptsTracer = new();

        if (!TryProcess(block, feeRecipient, blockReceiptsTracer, releaseSpec,
                out Block? processedBlock, out UInt256 feeRecipientBalanceBefore, out UInt256 feeRecipientBalanceAfter, out error))
        {
            return false;
        }

        if (_flashbotsConfig.EnableValidation && !ExecutionMatchesHeader(block, processedBlock, out error))
        {
            return false;
        }

        UInt256 amtBeforeOrWithdrawn = feeRecipientBalanceBefore;

        if (excludeWithdrawals)
        {
            foreach (Withdrawal withdrawal in block.Withdrawals ?? [])
            {
                if (withdrawal.Address == feeRecipient)
                {
                    amtBeforeOrWithdrawn += withdrawal.AmountInWei;
                }
            }
        }

        if (!_blockValidator.ValidateSuggestedBlock(block, parentHeader, out error))
        {
            return false;
        }

        if (ValidateProposerPayment(expectedProfit, useBalanceDiffProfit, feeRecipientBalanceAfter, amtBeforeOrWithdrawn)) return true;

        if (!ValidateProcessedBlock(block, feeRecipient, expectedProfit, blockReceiptsTracer.TxReceipts, out error))
        {
            return false;
        }

        error = null;
        return true;
    }

    private bool TryProcess(Block block, Address feeRecipient, BlockReceiptsTracer blockReceiptsTracer, IReleaseSpec releaseSpec,
        [NotNullWhen(true)] out Block? processedBlock, out UInt256 feeRecipientBalanceBefore, out UInt256 feeRecipientBalanceAfter, out string? error)
    {
        try
        {
            return TryProcessOnFreshScope(block, feeRecipient, ValidateSubmissionProcessingOptions, blockReceiptsTracer, releaseSpec,
                out processedBlock, out feeRecipientBalanceBefore, out feeRecipientBalanceAfter, out error);
        }
        catch (BlockProcessor.BlockAccessListSequentialRetryException)
        {
            return TryProcessOnFreshScope(block, feeRecipient, ValidateSubmissionProcessingOptions | ProcessingOptions.ForceSequentialBlockAccessList, blockReceiptsTracer, releaseSpec,
                out processedBlock, out feeRecipientBalanceBefore, out feeRecipientBalanceAfter, out error);
        }
    }

    private bool TryProcessOnFreshScope(Block block, Address feeRecipient, ProcessingOptions options, BlockReceiptsTracer blockReceiptsTracer, IReleaseSpec releaseSpec,
        [NotNullWhen(true)] out Block? processedBlock, out UInt256 feeRecipientBalanceBefore, out UInt256 feeRecipientBalanceAfter, out string? error)
    {
        processedBlock = null;
        feeRecipientBalanceBefore = UInt256.Zero;
        feeRecipientBalanceAfter = UInt256.Zero;

        if (!_blockProcessorEnv.TryBuildAndOverrideAtTarget(block.Header, stateOverride: null, specOverride: null, out Scope<ProcessingEnv>? scope))
        {
            error = $"No state available for parent of block {block.Header.ToString(BlockHeader.Format.FullHashAndNumber)}";
            return false;
        }

        using IDisposable processingScope = scope;
        IWorldState worldState = scope.Component.WorldState;

        feeRecipientBalanceBefore = worldState.AccountExists(feeRecipient) ? worldState.GetBalance(feeRecipient) : UInt256.Zero;

        try
        {
            (processedBlock, _) = scope.Component.BlockProcessor.ProcessOne(block, options, blockReceiptsTracer, releaseSpec, CancellationToken.None);
        }
        catch (Exception e) when (e is not BlockProcessor.BlockAccessListSequentialRetryException
            || options.ContainsFlag(ProcessingOptions.ForceSequentialBlockAccessList))
        {
            error = $"Block processing failed: {e.Message}";
            return false;
        }

        feeRecipientBalanceAfter = worldState.GetBalance(feeRecipient);
        error = null;
        return true;
    }

    /// <summary>
    /// Checks the submitted header against the execution outcome, the way the block validator does for a processed
    /// block, without going through the shared validator.
    /// </summary>
    private static bool ExecutionMatchesHeader(Block submitted, Block processed, out string? error)
    {
        BlockHeader expected = submitted.Header;
        BlockHeader actual = processed.Header;
        if (actual.Hash == expected.Hash)
        {
            error = null;
            return true;
        }

        error = expected.GasUsed != actual.GasUsed ? BlockErrorMessages.HeaderGasUsedMismatch(expected.GasUsed, actual.GasUsed)
            : expected.Bloom != actual.Bloom ? BlockErrorMessages.InvalidLogsBloom(expected.Bloom!, actual.Bloom!)
            : expected.ReceiptsRoot != actual.ReceiptsRoot ? BlockErrorMessages.InvalidReceiptsRoot(expected.ReceiptsRoot!, actual.ReceiptsRoot!)
            : expected.StateRoot != actual.StateRoot ? BlockErrorMessages.InvalidStateRoot(expected.StateRoot!, actual.StateRoot!)
            : $"Processed block hash {actual.Hash} does not match the submitted {expected.Hash}";
        return false;
    }

    private bool RecoverSenderAddress(Block block, IReleaseSpec spec, out string? error)
    {
        foreach (Transaction tx in block.Transactions)
        {
            if (tx.SenderAddress is not null)
            {
                continue;
            }

            if (!_ethereumEcdsa.TryRecoverAddress(tx, out Address? senderAddress, !spec.ValidateChainId))
            {
                error = $"Transaction {tx.Hash} sender address is not recoverable";
                return false;
            }

            tx.SenderAddress = senderAddress;
        }

        error = null;
        return true;
    }

    private bool ValidateBlockMetadata(Block block, ulong registerGasLimit, BlockHeader parentHeader, IReleaseSpec releaseSpec, out string? error)
    {
        if (!_headerValidator.Validate(block.Header, parentHeader, false, out error))
        {
            return false;
        }

        if (block.Header.Number <= _blockTree.Head?.Number)
        {
            error = $"Block {block.Header.Number} is not better than head {_blockTree.Head?.Number}";
            return false;
        }

        if (block.Header.TotalDifficulty != null && !_blockTree.IsBetterThanHead(block.Header))
        {
            error = $"Block {block.Header.Hash} is not better than head {_blockTree.Head?.Hash}";
            return false;
        }

        ulong calculatedGasLimit = GetGasLimit(parentHeader, registerGasLimit, releaseSpec);

        if (calculatedGasLimit != block.Header.GasLimit)
        {
            error = $"Gas limit mismatch. Expected {calculatedGasLimit} but got {block.Header.GasLimit}";
            return false;
        }
        error = null;
        return true;
    }

    private ulong GetGasLimit(BlockHeader parentHeader, ulong desiredGasLimit, IReleaseSpec releaseSpec)
    {
        ulong parentGasLimit = parentHeader.GasLimit;
        ulong gasLimit = parentGasLimit;
        ulong newBlockNumber = parentHeader.Number + 1;

        ulong maxGasLimitDifference = (parentGasLimit / releaseSpec.GasLimitBoundDivisor).SaturatingSub(1);

        if (desiredGasLimit > parentGasLimit)
        {
            gasLimit = parentGasLimit + Math.Min(desiredGasLimit - parentGasLimit, maxGasLimitDifference);
        }
        else if (desiredGasLimit < parentGasLimit)
        {
            // Non-trivial: parentGasLimit - desiredGasLimit is safe (parentGasLimit > desiredGasLimit here).
            gasLimit = parentGasLimit - Math.Min(parentGasLimit - desiredGasLimit, maxGasLimitDifference);
        }

        gasLimit = Eip1559GasLimitAdjuster.AdjustGasLimit(releaseSpec, gasLimit, newBlockNumber);
        return gasLimit;
    }

    private bool ValidateProposerPayment(UInt256 expectedProfit, bool useBalanceDiffProfit, UInt256 feeRecipientBalanceAfter, UInt256 amtBeforeOrWithdrawn)
    {
        // validate proposer payment

        if (useBalanceDiffProfit && feeRecipientBalanceAfter >= amtBeforeOrWithdrawn)
        {
            UInt256 feeRecipientBalanceDelta = feeRecipientBalanceAfter - amtBeforeOrWithdrawn;
            if (feeRecipientBalanceDelta >= expectedProfit)
            {
                if (feeRecipientBalanceDelta > expectedProfit)
                {
                    _logger.Warn($"Builder claimed profit is lower than calculated profit. Expected {expectedProfit} but actual {feeRecipientBalanceDelta}");
                }
                return true;
            }
            _logger.Warn($"Proposer payment is not enough, trying last tx payment validation, expected: {expectedProfit}, actual: {feeRecipientBalanceDelta}");
        }

        return false;
    }

    private bool ValidateProcessedBlock(Block processedBlock, Address feeRecipient, UInt256 expectedProfit, ReadOnlySpan<TxReceipt> receipts, out string? error)
    {
        if (receipts.Length == 0)
        {
            error = "No proposer payment receipt";
            return false;
        }

        TxReceipt lastReceipt = receipts[^1];

        if (lastReceipt.StatusCode != StatusCode.Success)
        {
            error = $"Proposer payment failed";
            return false;
        }

        int txIndex = lastReceipt.Index;

        if (txIndex + 1 != processedBlock.Transactions.Length)
        {
            error = $"Proposer payment index not last transaction in the block({txIndex} of {processedBlock.Transactions.Length - 1})";
            return false;
        }

        Transaction paymentTx = processedBlock.Transactions[txIndex];

        if (paymentTx.To != feeRecipient)
        {
            error = $"Proposer payment transaction recipient is not the proposer, received {paymentTx.To} expected {feeRecipient}";
            return false;
        }

        if (paymentTx.Value != expectedProfit)
        {
            error = $"Proposer payment transaction value is not the expected profit, received {paymentTx.Value} expected {expectedProfit}";
            return false;
        }

        if (paymentTx.Data.Length != 0)
        {
            error = "Proposer payment transaction data is not empty";
            return false;
        }

        if (paymentTx.MaxFeePerGas != processedBlock.BaseFeePerGas)
        {
            error = "Malformed proposer payment, max fee per gas not equal to block base fee per gas";
            return false;
        }

        if (paymentTx.MaxPriorityFeePerGas != processedBlock.BaseFeePerGas && paymentTx.MaxPriorityFeePerGas != 0)
        {
            error = "Malformed proposer payment, max priority fee per gas not equal to block max priority fee per gas";
            return false;
        }

        error = null;
        return true;
    }

    public record ProcessingEnv(IBlockProcessor BlockProcessor, IWorldState WorldState);
}
