// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using System.Text.Json.Serialization;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Facade.Eth.RpcTransaction;

[GenerateJsonWriter(RegisterWithSerializer = false)]
[RepopulatableTransaction]
public class BlobTransactionForRpc : EIP1559TransactionForRpc, IFromTransaction<BlobTransactionForRpc>
{
    public new static TxType TxType => TxType.Blob;

    public override TxType? Type => TxType;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonDiscriminator]
    public UInt256? MaxFeePerBlobGas { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonDiscriminator]
    public byte[]?[]? BlobVersionedHashes { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonDiscriminator]
    public byte[][]? Blobs { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[][]? Commitments { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[][]? Proofs { get; set; }

    [JsonConstructor]
    public BlobTransactionForRpc() { }

    public BlobTransactionForRpc(Transaction transaction, in TransactionForRpcContext extraData)
        : base(transaction, extraData) { }

    internal override void Populate(Transaction transaction, in TransactionForRpcContext extraData)
    {
        base.Populate(transaction, extraData);
        MaxFeePerBlobGas = transaction.MaxFeePerBlobGas ?? 0;
        BlobVersionedHashes = transaction.BlobVersionedHashes ?? [];
    }

    /// <summary>Fills the sidecar fields from the blob sidecar the transaction travels with in the mempool.</summary>
    public void PopulateSidecar(ShardBlobNetworkWrapper? wrapper)
    {
        Blobs = wrapper?.Blobs;
        Commitments = wrapper?.Commitments;
        Proofs = wrapper?.SplitProofs();
    }

    public override Result<Transaction> ToTransaction(bool validateUserInput = false, ulong? gasCap = null, IReleaseSpec? spec = null)
    {
        if (BlobVersionedHashes is null && MaxFeePerBlobGas is not null)
            return RpcTransactionErrors.BlobFeeCapWithoutBlobHashes;

        if (BlobVersionedHashes is null || BlobVersionedHashes.Length == 0)
            return RpcTransactionErrors.AtLeastOneBlobInBlobTransaction;

        foreach (byte[]? hash in BlobVersionedHashes)
        {
            if (hash is null || hash.Length != Eip4844Constants.BytesPerBlobVersionedHash)
                return RpcTransactionErrors.InvalidBlobVersionedHashSize;

            if (hash[0] != KzgPolynomialCommitments.KzgBlobHashVersionV1)
                return RpcTransactionErrors.InvalidBlobVersionedHashVersion;
        }

        if (To is null)
            return RpcTransactionErrors.MissingToInBlobTx;

        if (validateUserInput && MaxFeePerBlobGas?.IsZero == true)
            return RpcTransactionErrors.ZeroMaxFeePerBlobGas;

        if (validateUserInput && spec?.IsEip4844Enabled == true)
        {
            ValidationResult blobCountValidation = BlobFieldsTxValidator.ValidateBlobGasLimits(BlobVersionedHashes.Length, spec);
            if (!blobCountValidation)
                return blobCountValidation.Error!;
        }

        Result<Transaction> baseResult = base.ToTransaction(validateUserInput, gasCap, spec);
        if (baseResult.IsError) return baseResult;

        Transaction tx = baseResult.Data;

        if (tx.SupportsBlobs)
        {
            tx.MaxFeePerBlobGas = MaxFeePerBlobGas;
            tx.BlobVersionedHashes = BlobVersionedHashes;
        }

        return tx;
    }

    internal override string? GetTraceCallUnsupportedField(IReleaseSpec spec) =>
        base.GetTraceCallUnsupportedField(spec)
        ?? (!spec.IsEip4844Enabled && (MaxFeePerBlobGas is not null || BlobVersionedHashes is not null) ? "blob" : null);

    // Geth's message precheck reports an empty hash list after the fee and fork checks that conversion would skip.
    internal override string? GetTraceCallForkError(IReleaseSpec spec, UInt256 baseFee) =>
        BlobVersionedHashes is { Length: 0 }
            ? GetTraceCallPrecheckError(GetTraceCallUnsupportedField(spec), spec, baseFee)
                ?? RpcTransactionErrors.DebugTrace(TxErrorMessages.BlobTxMissingBlobVersionedHashes)
            : base.GetTraceCallForkError(spec, baseFee);

    internal override string? GetTraceCallRecipientError() =>
        To is null && BlobVersionedHashes is not null ? TxErrorMessages.TxMissingTo : null;

    internal override Result<Transaction> ConvertTraceCallTransaction(IReleaseSpec spec, ulong? gasCap)
    {
        if (MaxFeePerBlobGas is { IsZero: false })
            return base.ConvertTraceCallTransaction(spec, gasCap);

        // Geth permits a zero blob fee cap for simulated calls, and defaults an omitted one to zero; retain all other RPC validation.
        Result<Transaction> result = WithZeroBlobFeeCapOmitted(this).ToCallTransaction(spec, gasCap);
        if (result.IsSuccess) result.Data.MaxFeePerBlobGas = UInt256.Zero;
        return result;
    }

    internal override bool ShouldCheckFeesBeforeConversion() => Blobs is null;

    internal override bool ShouldFillDefaultsOnSend() => false;

    public override Result FillDefaults(in TxFillContext context)
    {
        Result baseResult = base.FillDefaults(context);
        if (!baseResult) return baseResult;

        if (MaxFeePerBlobGas is null)
        {
            // Fail rather than default to 0x0, which is below the EIP-4844 minimum blob base fee of 1.
            if (context.BlobBaseFee is null) return Result.Fail("unable to calculate the current blob base fee");
            MaxFeePerBlobGas = context.BlobBaseFee.Value * 2;
        }

        return DeriveSidecar(context.Spec);
    }

    private Result DeriveSidecar(IReleaseSpec spec)
    {
        if (Blobs is not { Length: > 0 }) return Result.Success;
        if (Commitments is not null && Proofs is not null && BlobVersionedHashes is { Length: > 0 }) return Result.Success;

        // Bound the blob count before the expensive KZG work.
        ValidationResult blobCountValidation = BlobFieldsTxValidator.ValidateBlobGasLimits(Blobs.Length, spec);
        if (!blobCountValidation) return Result.Fail(blobCountValidation.Error!);

        IBlobProofsManager proofsManager = IBlobProofsManager.For(spec.BlobProofVersion);
        ShardBlobNetworkWrapper wrapper = proofsManager.AllocateWrapper(Blobs);
        proofsManager.ComputeProofsAndCommitments(wrapper);

        if (BlobVersionedHashes is { Length: > 0 })
        {
            if (!proofsManager.ValidateHashes(wrapper, BlobVersionedHashes))
                return Result.Fail("blob versioned hashes do not match the supplied blobs");
        }
        else
        {
            BlobVersionedHashes = proofsManager.ComputeHashes(wrapper);
        }

        Commitments = wrapper.Commitments;
        Proofs = wrapper.SplitProofs();
        return Result.Success;
    }

    public new static BlobTransactionForRpc FromTransaction(Transaction tx, in TransactionForRpcContext extraData)
        => new(tx, extraData);

    /// <summary>
    /// <paramref name="call"/> without a blob fee cap that came with neither blob hashes nor blobs, read again as the class
    /// its other fields choose. A blob fee cap selects the blob class, so a call that sets one alone is rejected;
    /// eth_simulateV1 keeps accepting it, as its spec fixtures expect. A cap beside another type's fields, such as
    /// an authorization list, describes no single transaction and is rejected while deserializing, before this applies.
    /// </summary>
    public static TransactionForRpc WithLoneBlobFeeCapOmitted(TransactionForRpc call)
    {
        if (call is not BlobTransactionForRpc { BlobVersionedHashes: null, Blobs: null } blobCall)
            return call;

        BlobTransactionForRpc copy = (BlobTransactionForRpc)blobCall.MemberwiseClone();
        copy.MaxFeePerBlobGas = null;
        JsonSerializerOptions options = EthereumJsonSerializer.JsonOptions;
        return TypeInfoJsonSerializer.Deserialize<TransactionForRpc>(TypeInfoJsonSerializer.SerializeToUtf8Bytes(copy, typeof(BlobTransactionForRpc), options), options)!;
    }

    /// <summary>
    /// Returns a copy of <paramref name="call"/> without its blob fee cap when that cap is zero, so it converts as omitted;
    /// otherwise returns <paramref name="call"/> unchanged.
    /// </summary>
    /// <remarks>A zero cap without blob hashes is kept, so the call reports the cap without hashes.</remarks>
    public static TransactionForRpc WithZeroBlobFeeCapOmitted(TransactionForRpc call)
    {
        if (call is not BlobTransactionForRpc { MaxFeePerBlobGas.IsZero: true, BlobVersionedHashes: not null } blobCall)
            return call;

        BlobTransactionForRpc copy = (BlobTransactionForRpc)blobCall.MemberwiseClone();
        copy.MaxFeePerBlobGas = null;
        return copy;
    }

    /// <summary>
    /// Validates the blob sidecar fields against the given <see cref="Transaction"/> and builds its
    /// <see cref="ShardBlobNetworkWrapper"/>. Returns an error string on failure, or
    /// <c>null</c> on success.
    /// </summary>
    public string? TryAttachSidecar(Transaction tx, ProofVersion version, out ShardBlobNetworkWrapper? sidecar)
    {
        sidecar = null;
        string? fieldError = this switch
        {
            { Blobs: null or { Length: 0 } } => "blob transaction requires non-empty blobs",
            { Commitments: null } => "commitments must be provided alongside blobs",
            { Proofs: null } => "proofs must be provided alongside blobs",
            _ => null
        };
        if (fieldError is not null) return fieldError;

        bool proofLengthsValid = ShardBlobNetworkWrapper.TryJoinProofs(Proofs!, out byte[]? proofs);
        ShardBlobNetworkWrapper wrapper = new(Blobs!, Commitments!, proofs ?? [], version);
        IBlobProofsManager manager = IBlobProofsManager.For(version);
        if (!proofLengthsValid || !manager.ValidateLengths(wrapper))
            return "blob sidecar lengths invalid (blobs/commitments/proofs counts or individual byte sizes)";
        if (tx.BlobVersionedHashes is not null && !manager.ValidateHashes(wrapper, tx.BlobVersionedHashes))
            return "blob commitments do not match the supplied blobVersionedHashes";

        sidecar = wrapper;
        return null;
    }
}
