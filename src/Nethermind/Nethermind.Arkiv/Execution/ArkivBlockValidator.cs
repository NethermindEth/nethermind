// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Logging;
using Nethermind.TxPool;

namespace Nethermind.Arkiv.Execution;

/// <summary>Validates Arkiv blocks with the intrinsic-gas policy used by the Arkiv executor.</summary>
public sealed class ArkivBlockValidator : BlockValidator
{
    /// <summary>Why a legacy, type-1 or type-2 transaction creating a contract is refused; a type-4 one keeps the stock EIP-7702 reason.</summary>
    public const string ContractCreationNotSupported = "Arkiv does not support contract creation: its executor runs no EVM";

    private readonly ArkivTransactionValidator _transactionValidator;
    private readonly ILogger _logger;

    public ArkivBlockValidator(
        ISpecProvider specProvider,
        IHeaderValidator headerValidator,
        IUnclesValidator unclesValidator,
        ILogManager logManager)
        : this(
            specProvider,
            headerValidator,
            unclesValidator,
            logManager,
            new ArkivTransactionValidator(specProvider.ChainId))
    {
    }

    private ArkivBlockValidator(
        ISpecProvider specProvider,
        IHeaderValidator headerValidator,
        IUnclesValidator unclesValidator,
        ILogManager logManager,
        ArkivTransactionValidator transactionValidator)
        : base(transactionValidator, headerValidator, unclesValidator, specProvider, logManager)
    {
        _transactionValidator = transactionValidator;
        _logger = logManager.GetClassLogger<ArkivBlockValidator>();
    }

    /// <remarks>
    /// The stock checks for EIP-2780 (retry with the sender recovered) and EIP-7778 (minimum block gas) price a
    /// transaction by Ethereum's rules; Arkiv's intrinsic gas depends on neither the sender nor those rules.
    /// </remarks>
    protected override bool ValidateTransactions(Block block, IReleaseSpec spec, ref string? errorMessage)
    {
        foreach (Transaction transaction in block.Transactions)
        {
            ValidationResult isWellFormed = _transactionValidator.IsWellFormedForBlock(transaction, spec, block.GasLimit, block.Number);
            if (!isWellFormed)
            {
                if (_logger.IsDebug) _logger.Debug($"Invalid block {block.ToString(Block.Format.FullHashAndNumber)}: Invalid transaction: {isWellFormed}");
                errorMessage = isWellFormed.Error;
                return false;
            }
        }

        return true;
    }

    // Arkiv's executor neither reads a blob fee cap nor charges for blob gas, so a cap below the blob base fee is valid.
    protected override bool ValidateEip4844Fields(Block block, IReleaseSpec spec, ref string? error)
    {
        if (!spec.IsEip4844Enabled) return true;

        int blobs = 0;
        foreach (Transaction transaction in block.Transactions) blobs += transaction.BlobVersionedHashes?.Length ?? 0;

        ulong blobGasUsed = BlobGasCalculator.CalculateBlobGas(blobs);
        if (blobGasUsed > spec.GasCosts.MaxBlobGasPerBlock)
        {
            error = BlockErrorMessages.BlobGasUsedAboveBlockLimit(spec.GasCosts.MaxBlobGasPerBlock, blobs, blobGasUsed);
            return false;
        }

        if (blobGasUsed != block.Header.BlobGasUsed)
        {
            error = BlockErrorMessages.HeaderBlobGasMismatch(blobGasUsed, block.Header.BlobGasUsed);
            return false;
        }

        return true;
    }
}

/// <summary>
/// Applies the normal transaction checks with Arkiv's envelope gas rules in their place. Block admission also handles
/// creation and the Arkiv list-shape rules.
/// </summary>
internal sealed class ArkivTransactionValidator : ITxValidator
{
    private readonly EthereumEcdsa _ecdsa;
    private readonly TxValidator _validator;

    public ArkivTransactionValidator(ulong chainId)
    {
        _ecdsa = new(chainId);
        _validator = new(chainId);
        ExpectedChainIdTxValidator expectedChainId = new(chainId);

        _validator.RegisterValidator(TxType.Legacy, new CompositeTxValidator([
            NonceCapTxValidator.Instance,
            new LegacySignatureTxValidator(chainId),
            ContractSizeTxValidator.Instance,
            NonBlobFieldsTxValidator.Instance,
            NonSetCodeFieldsTxValidator.Instance,
            GasLimitCapTxValidator.Instance,
            ArkivIntrinsicGasTxValidator.Instance
        ]));

        _validator.RegisterValidator(TxType.AccessList, new CompositeTxValidator([
            new ReleaseSpecTxValidator(static spec => spec.IsEip2930Enabled),
            NonceCapTxValidator.Instance,
            SignatureTxValidator.Instance,
            expectedChainId,
            ContractSizeTxValidator.Instance,
            NonBlobFieldsTxValidator.Instance,
            NonSetCodeFieldsTxValidator.Instance,
            GasLimitCapTxValidator.Instance,
            ArkivIntrinsicGasTxValidator.Instance
        ]));

        _validator.RegisterValidator(TxType.EIP1559, new CompositeTxValidator([
            new ReleaseSpecTxValidator(static spec => spec.IsEip1559Enabled),
            NonceCapTxValidator.Instance,
            SignatureTxValidator.Instance,
            expectedChainId,
            GasFieldsTxValidator.Instance,
            ContractSizeTxValidator.Instance,
            NonBlobFieldsTxValidator.Instance,
            NonSetCodeFieldsTxValidator.Instance,
            GasLimitCapTxValidator.Instance,
            ArkivIntrinsicGasTxValidator.Instance
        ]));

        _validator.RegisterValidator(TxType.Blob, new CompositeTxValidator([
            new ReleaseSpecTxValidator(static spec => spec.IsEip4844Enabled),
            NonceCapTxValidator.Instance,
            SignatureTxValidator.Instance,
            expectedChainId,
            GasFieldsTxValidator.Instance,
            ContractSizeTxValidator.Instance,
            ArkivBlobFieldsTxValidator.Instance,
            NonSetCodeFieldsTxValidator.Instance,
            GasLimitCapTxValidator.Instance,
            ArkivIntrinsicGasTxValidator.Instance
        ]));

        _validator.RegisterValidator(TxType.SetCode, new CompositeTxValidator([
            new ReleaseSpecTxValidator(static spec => spec.IsEip7702Enabled),
            NonceCapTxValidator.Instance,
            SignatureTxValidator.Instance,
            expectedChainId,
            GasFieldsTxValidator.Instance,
            ContractSizeTxValidator.Instance,
            NonBlobFieldsTxValidator.Instance,
            NoContractCreationTxValidator.Instance,
            ArkivAuthorizationListTxValidator.Instance,
            GasLimitCapTxValidator.Instance,
            ArkivIntrinsicGasTxValidator.Instance
        ]));
    }

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit: 0, options: TxValidationOptions.None);

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit, TxValidationOptions.None);

    public ValidationResult IsWellFormed(
        Transaction transaction,
        IReleaseSpec releaseSpec,
        ulong blockGasLimit,
        TxValidationOptions options) =>
        ValidateArkivAdmission(transaction, _validator.IsWellFormed(transaction, releaseSpec, blockGasLimit, options));

    public ValidationResult IsWellFormedForBlock(
        Transaction transaction,
        IReleaseSpec releaseSpec,
        ulong blockGasLimit,
        ulong blockNumber)
    {
        ValidationResult result = _validator.IsWellFormed(transaction, releaseSpec, blockGasLimit, TxValidationOptions.None);
        if (result.Error == TxErrorMessages.IntrinsicGasTooLow
            && ArkivPurge.IsProtocolPurge(transaction, _ecdsa, blockNumber))
        {
            transaction.SenderAddress = ArkivPurge.Sender;
            result = ValidationResult.Success;
        }

        return ValidateArkivAdmission(transaction, result);
    }

    // A type-4 creation is refused before this by the stock NoContractCreationTxValidator, with its EIP-7702 reason.
    private static ValidationResult ValidateArkivAdmission(Transaction transaction, ValidationResult result) =>
        transaction.CreatesTopLevelContract && result.AsBool()
            ? ArkivBlockValidator.ContractCreationNotSupported
            : result;
}

/// <summary>Uses the Arkiv executor's byte-based transfer gas and excludes access/auth-list surcharges.</summary>
internal sealed class ArkivIntrinsicGasTxValidator : ITxValidator
{
    private const ulong DataZeroTokens = 1;
    private const ulong DataNonZeroTokens = 4;
    private const ulong GasPerDataToken = 4;
    private const ulong FloorGasPerDataToken = 10;

    public static readonly ArkivIntrinsicGasTxValidator Instance = new();

    private ArkivIntrinsicGasTxValidator() { }

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit: 0);

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit) =>
        IsWellFormed(transaction, releaseSpec, blockGasLimit, TxValidationOptions.None);

    public ValidationResult IsWellFormed(
        Transaction transaction,
        IReleaseSpec releaseSpec,
        ulong blockGasLimit,
        TxValidationOptions options)
    {
        if (transaction is LightTransaction)
        {
            return TxErrorMessages.InvalidTransactionForm;
        }

        (ulong execution, ulong floor) = CalculateIntrinsicGas(transaction);
        if (releaseSpec.IsEip8037Enabled && (execution > Eip7825Constants.DefaultTxGasLimitCap || floor > Eip7825Constants.DefaultTxGasLimitCap))
        {
            return (options & TxValidationOptions.SkipErrorDetails) != 0
                ? TxErrorMessages.IntrinsicGasTooLow
                : TxErrorMessages.TxIntrinsicGasExceedsCap(execution, floor, Eip7825Constants.DefaultTxGasLimitCap);
        }

        return transaction.GasLimit < Math.Max(execution, floor)
            ? TxErrorMessages.IntrinsicGasTooLow
            : ValidationResult.Success;
    }

    private static (ulong Execution, ulong Floor) CalculateIntrinsicGas(Transaction transaction)
    {
        ReadOnlySpan<byte> data = transaction.Data.Span;
        ulong zeroBytes = 0;
        foreach (byte value in data)
        {
            if (value == 0) zeroBytes++;
        }

        ulong nonZeroBytes = (ulong)data.Length - zeroBytes;
        ulong dataTokens = zeroBytes * DataZeroTokens + nonZeroBytes * DataNonZeroTokens;
        ulong execution = GasCostOf.Transaction + dataTokens * GasPerDataToken;
        ulong floor = GasCostOf.Transaction + dataTokens * FloorGasPerDataToken;

        return (execution, floor);
    }
}

/// <summary>
/// The blob transaction checks, except that the list of blob versioned hashes may be empty and its hashes may have any
/// version: Arkiv's executor reads neither, so a block carrying such a transaction is valid. The decoder fixes each
/// hash's size.
/// </summary>
internal sealed class ArkivBlobFieldsTxValidator : ITxValidator
{
    public static readonly ArkivBlobFieldsTxValidator Instance = new();

    private ArkivBlobFieldsTxValidator() { }

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit, TxValidationOptions options) =>
        IsWellFormed(transaction, releaseSpec);

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        transaction switch
        {
            { To: null } => TxErrorMessages.TxMissingTo,
            { MaxFeePerBlobGas: null } => TxErrorMessages.BlobTxMissingMaxFeePerBlobGas,
            { BlobVersionedHashes: null } => TxErrorMessages.BlobTxMissingBlobVersionedHashes,
            { BlobVersionedHashes.Length: 0 } => ValidationResult.Success,
            _ => BlobFieldsTxValidator.ValidateBlobGasLimits(transaction.BlobVersionedHashes.Length, releaseSpec)
        };
}

/// <summary>Preserves the SetCode shape check while allowing Arkiv's empty authorization list.</summary>
internal sealed class ArkivAuthorizationListTxValidator : ITxValidator
{
    public static readonly ArkivAuthorizationListTxValidator Instance = new();

    private ArkivAuthorizationListTxValidator() { }

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec, ulong blockGasLimit, TxValidationOptions options) =>
        transaction.AuthorizationList is null
            ? TxErrorMessages.MissingAuthorizationList
            : ValidationResult.Success;

    public ValidationResult IsWellFormed(Transaction transaction, IReleaseSpec releaseSpec) =>
        transaction.AuthorizationList is null
            ? TxErrorMessages.MissingAuthorizationList
            : ValidationResult.Success;
}
