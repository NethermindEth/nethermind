// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Core.Threading;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;
using Nethermind.TxPool;

namespace Nethermind.Consensus.Validators;

public class BlockValidator(
    ITxValidator? txValidator,
    IHeaderValidator? headerValidator,
    IUnclesValidator? unclesValidator,
    ISpecProvider? specProvider,
    ILogManager? logManager)
    : IBlockValidator
{
    private readonly IHeaderValidator _headerValidator = headerValidator ?? throw new ArgumentNullException(nameof(headerValidator));
    private readonly ITxValidator _txValidator = txValidator ?? throw new ArgumentNullException(nameof(txValidator));
    private readonly IUnclesValidator _unclesValidator = unclesValidator ?? throw new ArgumentNullException(nameof(unclesValidator));
    private readonly ISpecProvider _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
    private readonly BlockDecoder _blockDecoder = new();
    private readonly ILogger _logger = logManager?.GetClassLogger<BlockValidator>() ?? throw new ArgumentNullException(nameof(logManager));
    private readonly EthereumEcdsa _ecdsa = new(specProvider.ChainId);

    public bool Validate(BlockHeader header, BlockHeader parent, bool isUncle, [NotNullWhen(false)] out string? error) =>
        _headerValidator.Validate(header, parent, isUncle, out error);

    public bool Validate(BlockHeader header, BlockHeader parent, bool isUncle, [NotNullWhen(false)] out string? error, bool validateHash) =>
        _headerValidator.Validate(header, parent, isUncle, out error, validateHash);

    public bool ValidateOrphaned(BlockHeader header, [NotNullWhen(false)] out string? error) =>
        _headerValidator.ValidateOrphaned(header, out error);
    /// <summary>
    /// Applies to blocks without parent
    /// </summary>
    /// <param name="block">A block to validate</param>
    /// <param name="error">Error description in case of failed validation</param>
    /// <returns>Validation result</returns>
    /// <remarks>
    /// Parent may be absent during BeaconSync
    /// </remarks>
    public bool ValidateOrphanedBlock(Block block, [NotNullWhen(false)] out string? error) =>
        ValidateBlock<OnFlag>(block, null, out error);

    /// <summary>
    /// Suggested block validation runs basic checks that can be executed before going through the expensive EVM processing.
    /// </summary>
    /// <param name="block">A block to validate</param>
    /// <param name="parent">Parent of the block</param>
    /// <param name="errorMessage">Message detailing a validation failure.</param>
    /// <param name="validateHashes">
    /// Pass <c>false</c> only when the caller has verified the header hash, each stored uncle
    /// hash and the body's uncles hash, transactions root and withdrawals root. This skips those
    /// comparisons in the block validator. The uncles validator still validates each uncle header.
    /// Withdrawal presence and chain-specific withdrawal rules still apply. A payload that supplies
    /// roots directly, such as a Taiko payload, still needs the comparisons against the body.
    /// </param>
    /// <returns>
    /// <c>true</c> if the <paramref name="block"/> is valid; otherwise, <c>false</c>.
    /// </returns>
    public bool ValidateSuggestedBlock(Block block, BlockHeader parent, [NotNullWhen(false)] out string? errorMessage, bool validateHashes = true) =>
        ValidateBlock<OffFlag>(block, parent, out errorMessage, validateHashes);

    private bool ValidateBlock<TOrphaned>(Block block, BlockHeader? parent, out string? errorMessage, bool validateHashes = true) where TOrphaned : struct, IFlag
    {
        IReleaseSpec spec = _specProvider.GetSpec(block.Header);
        errorMessage = null;

        return ValidateBlockSize(block, spec, ref errorMessage) &&
               ValidateTransactions(block, spec, ref errorMessage) &&
               ValidateHeader<TOrphaned>(block, parent, validateHashes, ref errorMessage) &&
               ValidateUncles<TOrphaned>(block, spec, validateHashes, ref errorMessage) &&
               ValidateTxRootMatchesTxs(block, validateHashes, ref errorMessage) &&
               ValidateEip4844Fields(block, spec, ref errorMessage) &&
               ValidateWithdrawals(block, spec, validateHashes, ref errorMessage) &&
               ValidateBlockLevelAccessList(block, spec, ref errorMessage);
    }

    private bool ValidateHeader<TOrphaned>(Block block, BlockHeader? parent, bool validateHashes, ref string? errorMessage)
        where TOrphaned : struct, IFlag
    {
        bool blockHeaderValid = typeof(TOrphaned) == typeof(OffFlag)
            ? parent is not null && _headerValidator.Validate(block.Header, parent, false, out errorMessage, validateHashes)
            : parent is null && _headerValidator.ValidateOrphaned(block.Header, out errorMessage);

        if (_logger.IsDebug && !blockHeaderValid) _logger.Debug($"{Invalid(block)} Invalid header: {errorMessage}");

        return blockHeaderValid;
    }

    private bool ValidateUncles<TOrphaned>(Block block, IReleaseSpec spec, bool validateHashes, ref string? errorMessage)
        where TOrphaned : struct, IFlag
    {
        if (spec.MaximumUncleCount < block.Uncles.Length)
        {
            if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} Uncle count of {block.Uncles.Length} exceeds the max limit of {spec.MaximumUncleCount}");
            errorMessage = BlockErrorMessages.ExceededUncleLimit(spec.MaximumUncleCount);
            return false;
        }

        if (validateHashes && !ValidateUnclesHashMatches(block, out Hash256 unclesHash))
        {
            if (_logger.IsDebug)
            {
                if (unclesHash != block.Header.UnclesHash)
                    _logger.Debug($"{Invalid(block)} Uncles hash mismatch: expected {block.Header.UnclesHash}, got {unclesHash}");
                else
                    _logger.Debug($"{Invalid(block)} An uncle header does not match its stored hash.");
            }
            errorMessage = BlockErrorMessages.InvalidUnclesHash;
            return false;
        }

        if (typeof(TOrphaned) == typeof(OffFlag) && block.Uncles.Length > 0 && !_unclesValidator.Validate(block.Header, block.Uncles, out string? uncleError))
        {
            if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} Invalid uncles");
            errorMessage = uncleError == BlockErrorMessages.FutureSealParameters
                ? uncleError
                : BlockErrorMessages.InvalidUncle;
            return false;
        }

        return true;
    }

    private bool ValidateBlockSize(Block block, IReleaseSpec spec, ref string? errorMessage)
    {
        if (spec.IsEip7934Enabled)
        {
            int encodedSize = block.EncodedSize ??= _blockDecoder.GetLength(block, RlpBehaviors.None);
            if (encodedSize > spec.Eip7934MaxRlpBlockSize)
            {
                if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} RLP encoded size of {encodedSize} bytes exceeds the max limit of {spec.Eip7934MaxRlpBlockSize} bytes");
                errorMessage = BlockErrorMessages.ExceededBlockSizeLimit(spec.Eip7934MaxRlpBlockSize);
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Processed block validation is comparing the block hashes (which include all other results).
    /// We only make exact checks on what is invalid if the hash is different.
    /// </summary>
    /// <param name="processedBlock">This should be the block processing result (after going through the EVM processing)</param>
    /// <param name="receipts">List of tx receipts from the processed block (required only for better diagnostics when the receipt root is invalid).</param>
    /// <param name="suggestedBlock">Block received from the network - unchanged.</param>
    /// <returns><c>true</c> if the <paramref name="processedBlock"/> is valid; otherwise, <c>false</c>.</returns>
    public bool ValidateProcessedBlock(Block processedBlock, TxReceipt[] receipts, Block suggestedBlock) =>
        ValidateProcessedBlock(processedBlock, receipts, suggestedBlock, out _);

    /// <summary>
    /// Processed block validation is comparing the block hashes (which include all other results).
    /// We only make exact checks on what is invalid if the hash is different.
    /// </summary>
    /// <param name="processedBlock">This should be the block processing result (after going through the EVM processing)</param>
    /// <param name="receipts">List of tx receipts from the processed block (required only for better diagnostics when the receipt root is invalid).</param>
    /// <param name="suggestedBlock">Block received from the network - unchanged.</param>
    /// <param name="error">Detailed error message if validation fails otherwise <value>null</value>.</param>
    /// <returns><c>true</c> if the <paramref name="processedBlock"/> is valid; otherwise, <c>false</c>.</returns>
    public bool ValidateProcessedBlock(Block processedBlock, TxReceipt[] receipts, Block suggestedBlock, [NotNullWhen(false)] out string? error)
    {
        // EIP-7928: enforce the BAL item gas-limit floor against the BAL produced during
        // execution. The pre-execution check in ValidateBlockLevelAccessList only fires when
        // the suggested block carries a BAL (engine-API path); RLP-imported blocks have a
        // null suggested BAL and the agreed gas limit must still be validated against the
        // generated BAL here.
        string? balSizeError = null;
        if (suggestedBlock.BlockAccessList is null
            && processedBlock.GeneratedBlockAccessList is not null
            && _specProvider.GetSpec(suggestedBlock.Header).BlockLevelAccessListsEnabled
            && !ValidateBlockLevelAccessListSize(processedBlock, processedBlock.GeneratedBlockAccessList.ItemCount, ref balSizeError))
        {
            error = balSizeError;
            return false;
        }

        if (processedBlock.Header.Hash == suggestedBlock.Header.Hash)
        {
            // A list reattached from the store for queued processing (sync, restart replay, reorg) skipped the
            // pre-execution check, and parallel execution only verified against it, so check it here. Only on a
            // matching block, so a divergent one still reports the mismatch.
            if (suggestedBlock.BlockAccessList is not null
                && _specProvider.GetSpec(suggestedBlock.Header).BlockLevelAccessListsEnabled
                && !ValidateBlockLevelAccessListSize(processedBlock, suggestedBlock.BlockAccessList.ItemCount, ref balSizeError))
            {
                error = balSizeError;
                return false;
            }

            error = null;
            return true;
        }

        // The bad-block store keeps the access list processing generated.
        if (processedBlock.Header.BlockAccessListHash != suggestedBlock.Header.BlockAccessListHash)
        {
            suggestedBlock.GeneratedBlockAccessList = processedBlock.GeneratedBlockAccessList;
        }

        error = DescribeMismatch(processedBlock, receipts, suggestedBlock, _logger)
            ?? BlockErrorMessages.InvalidHeaderHash(suggestedBlock.Hash, processedBlock.Hash);
        return false;
    }

    /// <summary>
    /// Logs each execution outcome in which <paramref name="processedBlock"/> differs from <paramref name="suggestedBlock"/>
    /// and returns the error for the first one, or <c>null</c> when none of them does.
    /// </summary>
    internal static string? DescribeMismatch(Block processedBlock, TxReceipt[] receipts, Block suggestedBlock, ILogger logger)
    {
        if (logger.IsWarn) logger.Warn($"Processed block {processedBlock.ToString(Block.Format.Short)} is invalid:");
        if (logger.IsWarn) logger.Warn($"- hash: expected {suggestedBlock.Hash}, got {processedBlock.Hash}");
        string? error = null;
        if (processedBlock.Header.GasUsed != suggestedBlock.Header.GasUsed)
        {
            if (logger.IsWarn) logger.Warn($"- gas used: expected {suggestedBlock.Header.GasUsed}, got {processedBlock.Header.GasUsed} (diff: {processedBlock.Header.GasUsed - suggestedBlock.Header.GasUsed})");
            error ??= BlockErrorMessages.HeaderGasUsedMismatch(suggestedBlock.Header.GasUsed, processedBlock.Header.GasUsed);
        }

        if (processedBlock.Header.Bloom != suggestedBlock.Header.Bloom)
        {
            if (logger.IsWarn) logger.Warn($"- bloom: expected {suggestedBlock.Header.Bloom}, got {processedBlock.Header.Bloom}");
            error ??= BlockErrorMessages.InvalidLogsBloom(suggestedBlock.Header.Bloom, processedBlock.Header.Bloom);
        }

        if (processedBlock.Header.ReceiptsRoot != suggestedBlock.Header.ReceiptsRoot)
        {
            if (logger.IsWarn) logger.Warn($"- receipts root: expected {suggestedBlock.Header.ReceiptsRoot}, got {processedBlock.Header.ReceiptsRoot}");
            error ??= BlockErrorMessages.InvalidReceiptsRoot(suggestedBlock.Header.ReceiptsRoot, processedBlock.Header.ReceiptsRoot);
        }

        if (processedBlock.Header.BlockAccessListHash != suggestedBlock.Header.BlockAccessListHash)
        {
            if (logger.IsWarn) logger.Warn($"- block access list hash : expected {suggestedBlock.Header.BlockAccessListHash}, got {processedBlock.Header.BlockAccessListHash}");
            error ??= BlockErrorMessages.InvalidBlockLevelAccessListHash(suggestedBlock.Header.BlockAccessListHash, processedBlock.Header.BlockAccessListHash);
            if (logger.IsDebug) logger.Debug($"Generated block access list:\n{processedBlock.GeneratedBlockAccessList}\nSuggested block access list:\n{processedBlock.BlockAccessList}");
        }

        if (processedBlock.Header.StateRoot != suggestedBlock.Header.StateRoot)
        {
            if (logger.IsWarn) logger.Warn($"- state root: expected {suggestedBlock.Header.StateRoot}, got {processedBlock.Header.StateRoot}");
            error ??= BlockErrorMessages.InvalidStateRoot(suggestedBlock.Header.StateRoot, processedBlock.Header.StateRoot);
        }

        if (processedBlock.Header.BlobGasUsed != suggestedBlock.Header.BlobGasUsed)
        {
            if (logger.IsWarn) logger.Warn($"- blob gas used: expected {suggestedBlock.Header.BlobGasUsed}, got {processedBlock.Header.BlobGasUsed}");
            error ??= BlockErrorMessages.HeaderBlobGasMismatch(suggestedBlock.Header.BlobGasUsed, processedBlock.Header.BlobGasUsed);
        }

        if (processedBlock.Header.ExcessBlobGas != suggestedBlock.Header.ExcessBlobGas)
        {
            if (logger.IsWarn) logger.Warn($"- excess blob gas: expected {suggestedBlock.Header.ExcessBlobGas}, got {processedBlock.Header.ExcessBlobGas}");
            error ??= BlockErrorMessages.IncorrectExcessBlobGas(suggestedBlock.Header.ExcessBlobGas, processedBlock.Header.ExcessBlobGas);
        }

        if (processedBlock.Header.ParentBeaconBlockRoot != suggestedBlock.Header.ParentBeaconBlockRoot)
        {
            if (logger.IsWarn) logger.Warn($"- parent beacon block root : expected {suggestedBlock.Header.ParentBeaconBlockRoot}, got {processedBlock.Header.ParentBeaconBlockRoot}");
            error ??= BlockErrorMessages.InvalidParentBeaconBlockRoot(suggestedBlock.Header.ParentBeaconBlockRoot, processedBlock.Header.ParentBeaconBlockRoot);
        }

        if (processedBlock.Header.RequestsHash != suggestedBlock.Header.RequestsHash)
        {
            if (logger.IsWarn) logger.Warn($"- requests root : expected {suggestedBlock.Header.RequestsHash}, got {processedBlock.Header.RequestsHash}");
            error ??= BlockErrorMessages.InvalidRequestsHash(suggestedBlock.Header.RequestsHash, processedBlock.Header.RequestsHash);
        }

        if (processedBlock.Header.SlotNumber != suggestedBlock.Header.SlotNumber)
        {
            if (logger.IsWarn) logger.Warn($"- slot number: expected {suggestedBlock.Header.SlotNumber}, got {processedBlock.Header.SlotNumber}");
            error ??= BlockErrorMessages.SlotNumberMismatch(suggestedBlock.Header.SlotNumber, processedBlock.Header.SlotNumber);
        }

        if (receipts.Length != processedBlock.Transactions.Length)
        {
            if (logger.IsWarn) logger.Warn($"- receipt count mismatch: expected {processedBlock.Transactions.Length} receipts to match transaction count, got {receipts.Length}");
            error ??= BlockErrorMessages.ReceiptCountMismatch(processedBlock.Transactions.Length, receipts.Length);
        }
        else
        {
            for (int i = 0; i < processedBlock.Transactions.Length; i++)
            {
                if (receipts[i].Error is not null && receipts[i].GasUsed == 0 && receipts[i].Error == "invalid")
                {
                    if (logger.IsWarn) logger.Warn($"- invalid transaction {i}");
                    error ??= BlockErrorMessages.InvalidTxInBlock(i);
                }
            }
        }

        if (suggestedBlock.ExtraData is not null)
        {
            if (logger.IsWarn) logger.Warn($"- block extra data : {suggestedBlock.ExtraData.ToHexString()}, UTF8: {Encoding.UTF8.GetString(suggestedBlock.ExtraData)}");
        }

        return error;
    }

    /// <remarks>
    /// The EIP-4895 presence rules run regardless of <paramref name="validateHashes"/>: a verified header hash says
    /// nothing about whether the body carries the withdrawals the fork requires, only that the root field is the one
    /// that was hashed.
    /// </remarks>
    protected virtual bool ValidateWithdrawals(Block block, IReleaseSpec spec, bool validateHashes, ref string? error)
    {
        if (spec.WithdrawalsEnabled && block.Withdrawals is null)
        {
            error = BlockErrorMessages.MissingWithdrawals;
            if (_logger.IsWarn) _logger.Warn($"Withdrawals cannot be null in block {block.Hash} when EIP-4895 activated.");
            return false;
        }

        if (!spec.WithdrawalsEnabled && block.Withdrawals is not null)
        {
            error = BlockErrorMessages.WithdrawalsNotEnabled;
            if (_logger.IsWarn) _logger.Warn($"Withdrawals must be null in block {block.Hash} when EIP-4895 not activated.");
            return false;
        }

        if (validateHashes && block.Withdrawals is not null && !ValidateWithdrawalsHashMatches(block, out Hash256? withdrawalsRoot))
        {
            error = BlockErrorMessages.InvalidWithdrawalsRoot(block.Header.WithdrawalsRoot, withdrawalsRoot);
            if (_logger.IsWarn) _logger.Warn($"Withdrawals root hash mismatch in block {block.ToString(Block.Format.FullHashAndNumber)}: expected {block.Header.WithdrawalsRoot}, got {withdrawalsRoot}");
            return false;
        }

        return true;
    }

    protected virtual bool ValidateTransactions(Block block, IReleaseSpec spec, ref string? errorMessage)
    {
        Transaction[] transactions = block.Transactions;
        if (transactions.Length < MinParallelWellFormedChecks ||
            ParallelUnbalancedWork.GetWorkerCount(0, transactions.Length, ParallelUnbalancedWork.DefaultOptions) <= 1)
            return ValidateTransactionsInOrder(block, spec, null, ref errorMessage);

        bool[] wellFormed = ArrayPool<bool>.Shared.Rent(transactions.Length);
        try
        {
            // Each worker writes its own position. Validation reads the results only after all workers finish.
            ParallelUnbalancedWork.For(0, transactions.Length, (validator: _txValidator, transactions, spec, block.Header.GasLimit, wellFormed), static (i, state) =>
            {
                state.wellFormed[i] = state.validator.IsWellFormed(state.transactions[i], state.spec, state.GasLimit);
                return state;
            });
            return ValidateTransactionsInOrder(block, spec, wellFormed, ref errorMessage);
        }
        finally
        {
            ArrayPool<bool>.Shared.Return(wellFormed);
        }
    }

    // Below this many transactions a parallel pass costs more to start than the checks it takes off the request thread.
    private const int MinParallelWellFormedChecks = 64;

    protected bool ValidateTransactionsInOrder(Block block, IReleaseSpec spec, ref string? errorMessage) =>
        ValidateTransactionsInOrder(block, spec, null, ref errorMessage);

    /// <param name="wellFormed">Only successful checks can be skipped. Failures are retried in order because the sender may now be known.</param>
    private bool ValidateTransactionsInOrder(Block block, IReleaseSpec spec, bool[]? wellFormed, ref string? errorMessage)
    {
        Transaction[] transactions = block.Transactions;
        bool isEip2780Enabled = spec.IsEip2780Enabled;
        bool isEip7778Enabled = spec.IsEip7778Enabled;
        ulong minimumBlockGas = 0;

        for (int txIndex = 0; txIndex < transactions.Length; txIndex++)
        {
            Transaction transaction = transactions[txIndex];

            ValidationResult isWellFormed = wellFormed?[txIndex] == true
                ? ValidationResult.Success
                : ValidateTransaction(transaction, spec, block.Header.Number, block.Header.GasLimit);

            // The EIP-2780 self-transfer discount makes intrinsic gas sender-dependent, but an unknown sender is
            // priced as a transfer to someone else, the higher charge: a transaction that is well formed without
            // its sender is well formed with it. Only one that fails needs the sender, so the request thread
            // doesn't recover, one by one, the senders the background recovery has not reached yet.
            // The retry doesn't ask whether the sender is still missing: the background recovery can publish it
            // after the check above priced the transaction without it, and that rejection must still be re-checked.
            if (!isWellFormed && isEip2780Enabled && transaction.Signature is not null)
            {
                transaction.SenderAddress ??= _ecdsa.RecoverAddress(transaction, !spec.ValidateChainId);
                isWellFormed = ValidateTransaction(transaction, spec, block.Header.Number, block.Header.GasLimit);
            }

            if (!isWellFormed)
            {
                if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} Invalid transaction: {isWellFormed}");
                errorMessage = isWellFormed.Error;
                return false;
            }

            if (isEip7778Enabled)
            {
                minimumBlockGas = minimumBlockGas.SaturatingAdd(MinimumBlockGas(transaction, spec));
                if (minimumBlockGas > block.Header.GasLimit)
                {
                    errorMessage = BlockErrorMessages.MinimumBlockGasAboveGasLimit(minimumBlockGas, block.Header.GasLimit);
                    if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} {errorMessage}");
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Validates one transaction in the context of its containing block.</summary>
    /// <param name="transaction">The transaction to validate.</param>
    /// <param name="spec">The release rules active at the block.</param>
    /// <param name="blockNumber">The containing block's number.</param>
    /// <param name="blockGasLimit">The containing block's gas limit.</param>
    /// <returns>The transaction validation result.</returns>
    protected virtual ValidationResult ValidateTransaction(
        Transaction transaction,
        IReleaseSpec spec,
        ulong blockNumber,
        ulong blockGasLimit) =>
        _txValidator.IsWellFormed(transaction, spec, blockGasLimit);

    /// <summary>The least execution-dimension block gas <paramref name="tx"/> can charge, known before it runs.</summary>
    /// <remarks>
    /// A lower bound only under EIP-7778, where refunds no longer reduce block gas: a transaction then charges at
    /// least its intrinsic execution gas or its EIP-7623 floor. Summed over the body, it rejects a block that cannot
    /// fit its gas limit before any of it executes. Frame and system transactions are left out rather than priced.
    /// </remarks>
    private static ulong MinimumBlockGas(Transaction tx, IReleaseSpec spec)
    {
        if (tx.SupportsFrames || tx.IsSystem()) return 0;

        // An unrecovered sender is priced as a transfer to someone else; the EIP-2780 self-transfer price is the lower one.
        IntrinsicGas<EthereumGasPolicy> gas = spec.IsEip2780Enabled && tx.SenderAddress is null
            ? EthereumGasPolicy.CalculateIntrinsicGasAsEip2780SelfTransfer(tx, spec)
            : EthereumGasPolicy.CalculateIntrinsicGas(tx, spec);
        return Math.Max(gas.Standard.Value, gas.FloorGas.Value);
    }

    protected virtual bool ValidateEip4844Fields(Block block, IReleaseSpec spec, ref string? error)
    {
        if (!spec.IsEip4844Enabled)
        {
            return true;
        }

        int blobsInBlock = 0;
        UInt256 feePerBlobGas = UInt256.Zero;
        Transaction[] transactions = block.Transactions;

        for (int txIndex = 0; txIndex < transactions.Length; txIndex++)
        {
            Transaction transaction = transactions[txIndex];

            if (!transaction.CarriesBlobs)
            {
                continue;
            }

            if (feePerBlobGas.IsZero)
            {
                if (!BlobGasCalculator.TryCalculateFeePerBlobGas(block.Header, spec.BlobBaseFeeUpdateFraction, out feePerBlobGas))
                {
                    error = BlockErrorMessages.BlobGasPriceOverflow;
                    if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} {error}.");
                    return false;
                }
            }

            if (transaction.MaxFeePerBlobGas < feePerBlobGas)
            {
                // Senders may still be unrecovered here; the error message names the sender.
                if (transaction.SenderAddress is null && transaction.Signature is not null)
                    transaction.SenderAddress = _ecdsa.RecoverAddress(transaction, !spec.ValidateChainId);
                error = BlockErrorMessages.InsufficientMaxFeePerBlobGas(transaction.SenderAddress, transaction.MaxFeePerBlobGas, feePerBlobGas);
                if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} Transaction at index {txIndex} has insufficient {nameof(transaction.MaxFeePerBlobGas)} to cover current blob gas fee: {transaction.MaxFeePerBlobGas} < {feePerBlobGas}.");
                return false;
            }

            blobsInBlock += transaction.BlobVersionedHashes!.Length;
        }

        ulong blobGasUsed = BlobGasCalculator.CalculateBlobGas(blobsInBlock);

        if (blobGasUsed > spec.GasCosts.MaxBlobGasPerBlock)
        {
            error = BlockErrorMessages.BlobGasUsedAboveBlockLimit(spec.GasCosts.MaxBlobGasPerBlock, blobsInBlock, blobGasUsed);
            if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} {error}.");
            return false;
        }

        if (blobGasUsed != block.Header.BlobGasUsed)
        {
            error = BlockErrorMessages.HeaderBlobGasMismatch(blobGasUsed, block.Header.BlobGasUsed);
            if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} {nameof(BlockHeader.BlobGasUsed)} declared in the block header does not match actual blob gas used: {block.Header.BlobGasUsed} != {blobGasUsed}.");
            return false;
        }

        return true;
    }

    public bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody toBeValidated) =>
        ValidateBodyAgainstHeader(header, toBeValidated, out _);

    public virtual bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody toBeValidated, [NotNullWhen(false)] out string? error)
    {
        BlockBodyValidationCache cache = default;
        return ValidateBodyWithCache(header, toBeValidated, ref cache, out error);
    }

    public bool ValidateBodyAgainstHeader(BlockHeader header, BlockBody body, ref BlockBodyValidationCache cache, [NotNullWhen(false)] out string? error)
        => GetType() == typeof(BlockValidator)
            ? ValidateBodyWithCache(header, body, ref cache, out error)
            : ValidateBodyAgainstHeader(header, body, out error);

    private bool ValidateBodyWithCache(BlockHeader header, BlockBody body, ref BlockBodyValidationCache cache, out string? error)
    {
        Hash256 txRoot = cache.GetTxRoot(body);
        if (txRoot != header.TxRoot)
        {
            error = BlockErrorMessages.InvalidTxRoot(header.TxRoot, txRoot);
            return false;
        }

        if (cache.GetUnclesHash(body) != header.UnclesHash || !UncleHashesMatch(body.Uncles))
        {
            error = BlockErrorMessages.InvalidUnclesHash;
            return false;
        }

        return ValidateBodyWithdrawals(header, body, ref cache, out error);
    }

    protected virtual bool ValidateBodyWithdrawals(BlockHeader header, BlockBody body, ref BlockBodyValidationCache cache, out string? error)
    {
        Hash256? withdrawalsRoot = cache.GetWithdrawalsRoot(body);
        if (withdrawalsRoot != header.WithdrawalsRoot)
        {
            error = BlockErrorMessages.InvalidWithdrawalsRoot(header.WithdrawalsRoot, withdrawalsRoot);
            return false;
        }

        error = null;
        return true;
    }

    public bool ValidateBlockLevelAccessList(Block block, IReleaseSpec spec, ref string? error)
    {
        // n.b. block BAL body is a side-channel property only set by engine API or local production.
        // It is NOT part of block RLP, so blocks from p2p/fixtures will have null BlockAccessList
        // even when EIP-7928 is active. We only validate the body if it's present.

        if (!spec.BlockLevelAccessListsEnabled && block.BlockAccessList is not null)
        {
            error = BlockErrorMessages.BlockLevelAccessListNotEnabled;

            if (_logger.IsWarn) _logger.Warn($"Block level access list must be null in block {block.Hash} when EIP-7928 not activated.");

            return false;
        }

        if (block.BlockAccessList is not null)
        {
            if (!ValidateBlockLevelAccessListHashMatches(block, out Hash256? blockLevelAccessListHash))
            {
                error = BlockErrorMessages.InvalidBlockLevelAccessListHash(block.Header.BlockAccessListHash, blockLevelAccessListHash);
                if (_logger.IsWarn) _logger.Warn($"Block level access list hash mismatch in block {block.ToString(Block.Format.FullHashAndNumber)}: expected {block.Header.BlockAccessListHash}, got {blockLevelAccessListHash}");

                return false;
            }

            if (!ValidateBlockLevelAccessListSize(block, block.BlockAccessList.ItemCount, ref error))
            {
                return false;
            }

            if (!ValidateBlockLevelAccessListIndexBounds(block, ref error))
            {
                return false;
            }
        }

        error = null;

        return true;

    }

    private bool ValidateBlockLevelAccessListSize(Block block, int itemCount, [NotNullWhen(false)] ref string? error)
    {
        if (ItemLimitError(block.Header, _specProvider.GetSpec(block.Header), itemCount) is { } limitError)
        {
            error = limitError;
            if (_logger.IsWarn) _logger.Warn($"{Invalid(block)} {error}");
            return false;
        }

        return true;
    }

    /// <summary>EIP-7928: the error for an access list of <paramref name="itemCount"/> items over the
    /// <see cref="Eip7928Constants.MaxItems(ulong, IReleaseSpec)"/> limit of <paramref name="header"/>, or <c>null</c> within it.</summary>
    internal static string? ItemLimitError(BlockHeader header, IReleaseSpec spec, int itemCount)
    {
        ulong maxItems = Eip7928Constants.MaxItems(header.GasLimit, spec);
        return Eip7928Constants.ExceedsMaxItems(itemCount, maxItems)
            ? BlockErrorMessages.BlockAccessListGasLimitExceeded((ulong)itemCount, maxItems)
            : null;
    }

    // EIP-7928: BlockAccessIndex valid range is [0, txCount + 1]
    // (0 = pre-execution, 1..n = transactions, n+1 = post-execution).
    private bool ValidateBlockLevelAccessListIndexBounds(Block block, ref string? error)
    {
        ReadOnlyBlockAccessList? bal = block.BlockAccessList;
        if (bal is null) return true;

        uint maxAllowed = (uint)block.Transactions.Length + 1;
        return FindOutOfRangeIndex(bal, maxAllowed) is not { } index || ReportAccessIndexOutOfRange(block, index, maxAllowed, ref error);
    }

    internal static uint? FindOutOfRangeIndex(ReadOnlyBlockAccessList bal, uint maxAllowed)
    {
        if (bal.MaxDecodedAccessIndex is { } maxIndex)
            return maxIndex <= maxAllowed ? null : maxIndex;

        // In-process lists can bypass decoder ordering checks.
        foreach (ReadOnlyAccountChanges accountChanges in bal.AccountChanges)
        {
            uint? index = FindOutOfRangeIndex(accountChanges.BalanceChanges, maxAllowed)
                ?? FindOutOfRangeIndex(accountChanges.NonceChanges, maxAllowed)
                ?? FindOutOfRangeIndex(accountChanges.CodeChanges, maxAllowed);
            if (index.HasValue) return index;

            foreach (ReadOnlySlotChanges slotChanges in accountChanges.StorageChanges)
            {
                index = FindOutOfRangeIndex(slotChanges.Changes, maxAllowed);
                if (index.HasValue) return index;
            }
        }

        return null;
    }

    private static uint? FindOutOfRangeIndex<T>(T[] changes, uint maxAllowed)
        where T : IIndexedChange
    {
        for (int i = 0; i < changes.Length; i++)
        {
            uint index = changes[i].Index;
            if (index > maxAllowed) return index;
        }

        return null;
    }

    private bool ReportAccessIndexOutOfRange(Block block, uint index, uint maxAllowed, ref string? error)
    {
        error = BlockErrorMessages.BlockLevelAccessListIndexOutOfRange(index, maxAllowed);
        if (_logger.IsWarn) _logger.Warn($"{Invalid(block)} {error}");
        return false;
    }

    private bool ValidateTxRootMatchesTxs(Block block, bool validateHashes, [NotNullWhen(false)] ref string? errorMessage)
    {
        if (validateHashes && !ValidateTxRootMatchesTxs(block.Header, block.Body, out Hash256 txRoot))
        {
            if (_logger.IsDebug) _logger.Debug($"{Invalid(block)} Transaction root hash mismatch: expected {block.Header.TxRoot}, got {txRoot}");
            errorMessage = BlockErrorMessages.InvalidTxRoot(block.Header.TxRoot!, txRoot);
            return false;
        }

        return true;
    }

    public static bool ValidateTxRootMatchesTxs(BlockHeader header, BlockBody body, out Hash256 txRoot) =>
        (txRoot = TxTrie.CalculateRoot(body.Transactions)) == header.TxRoot;

    public static bool ValidateUnclesHashMatches(Block block, out Hash256 unclesHash) =>
        ValidateUnclesHashMatches(block.Header, block.Body, out unclesHash);

    public static bool ValidateUnclesHashMatches(BlockHeader header, BlockBody body, out Hash256 unclesHash)
    {
        unclesHash = UnclesHash.Calculate(body.Uncles);
        return unclesHash == header.UnclesHash && UncleHashesMatch(body.Uncles);
    }

    private static bool UncleHashesMatch(BlockHeader[] uncles)
    {
        foreach (BlockHeader uncle in uncles)
        {
            if (!HeaderValidator.ValidateHash(uncle)) return false;
        }

        return true;
    }

    public static bool ValidateWithdrawalsHashMatches(Block block, out Hash256? withdrawalsRoot) =>
        ValidateWithdrawalsHashMatches(block.Header, block.Body, out withdrawalsRoot);

    public static bool ValidateWithdrawalsHashMatches(BlockHeader header, BlockBody body, out Hash256? withdrawalsRoot)
    {
        if (body.Withdrawals is null)
        {
            withdrawalsRoot = null;
            return header.WithdrawalsRoot is null;
        }

        return (withdrawalsRoot = WithdrawalTrie.CalculateRoot(body.Withdrawals)) == header.WithdrawalsRoot;
    }

    public static bool ValidateBlockLevelAccessListHashMatches(Block block, out Hash256? balRoot)
    {
        BlockHeader header = block.Header;
        ReadOnlyBlockAccessList? bal = block.BlockAccessList;
        if (bal is null)
        {
            balRoot = null;
            return header.BlockAccessListHash is null;
        }

        if (bal.WireHash is { } wireHash)
        {
            balRoot = wireHash;
            return wireHash == header.BlockAccessListHash;
        }

        ValueHash256 calculatedHash = ValueKeccak.Compute(block.EncodedBlockAccessList!);
        if (header.BlockAccessListHash is { } expectedHash && expectedHash.ValueHash256 == calculatedHash)
        {
            balRoot = expectedHash;
            return true;
        }

        balRoot = new Hash256(calculatedHash);
        return false;
    }

    private static string Invalid(Block block) => $"Invalid block {block.ToString(Block.Format.FullHashAndNumber)}:";
}
