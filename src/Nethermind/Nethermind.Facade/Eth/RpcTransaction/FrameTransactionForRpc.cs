// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp.TxDecoders;

namespace Nethermind.Facade.Eth.RpcTransaction;

/// <summary>JSON-RPC view of an EIP-8141 frame transaction: the EIP-1559 fee fields plus the frame list.</summary>
[GenerateJsonWriter(RegisterWithSerializer = false)]
[RepopulatableTransaction]
public class FrameTransactionForRpc : EIP1559TransactionForRpc, IFromTransaction<FrameTransactionForRpc>
{
    public new static TxType TxType => TxType.FrameTx;

    public override TxType? Type => TxType;

    /// <summary>EIP-8250 <c>nonce_keys</c>, sharing the sequence number reported as <c>nonce</c>.</summary>
    /// <remarks>Absent for an envelope nonce; the payload encodes that as the empty key set, so both forms sign alike.</remarks>
    public UInt256[]? NonceKeys { get; set; }

    /// <summary>EIP-8141 <c>frames</c>, in execution order; the field that discriminates this envelope.</summary>
    /// <remarks><c>gas</c> is the transaction gas limit <c>max_gas</c>, priced at the including block's spec, or at the
    /// next block's spec while pending. A frame's own budget is read here rather than from that total.</remarks>
    [JsonDiscriminator]
    public FrameForRpc[]? Frames { get; set; }

    /// <summary>A per-blob-gas price a call may give in place of <see cref="MaxFee"/>; not a field of the payload.</summary>
    public UInt256? MaxFeePerBlobGas { get; set; }

    /// <summary>EIP-8141 <c>max_fee</c>: one budget, in wei, for all of the transaction's execution, state and blob gas.</summary>
    /// <remarks>Reported in place of <c>maxFeePerGas</c>, which the payload does not carry. A call may give
    /// <c>maxFeePerGas</c> and <c>maxFeePerBlobGas</c> instead, which buy the budget those prices would.</remarks>
    public UInt256? MaxFee { get; set; }

    /// <summary><c>blob_versioned_hashes</c>, an unconditional field of the signed payload.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public byte[]?[]? BlobVersionedHashes { get; set; }

    [JsonConstructor]
    public FrameTransactionForRpc() { }

    public FrameTransactionForRpc(Transaction transaction, in TransactionForRpcContext extraData)
        : base(transaction, extraData) { }

    internal override void Populate(Transaction transaction, in TransactionForRpcContext extraData)
    {
        base.Populate(transaction, extraData);
        NonceKeys = transaction.NonceKeys;
        Frames = FrameForRpc.FromFrames(transaction.Frames);

        // Covered by the sig hash, so always reported: a consumer must be able to rebuild the payload.
        // The per-gas cap the base reported is derived, not signed.
        MaxFee = transaction.MaxFee;
        MaxFeePerGas = null;
        UInt256 feePerBlobGas = UInt256.Zero;
        if (extraData is { BaseFee: { } baseFee, Spec: { } spec }
            && (!transaction.CarriesBlobs
                || extraData.ExcessBlobGas is { } excessBlobGas && BlobGasCalculator.TryCalculateFeePerBlobGas(excessBlobGas, spec.BlobBaseFeeUpdateFraction, out feePerBlobGas))
            && FrameTxValidation.TryCalculateGasPrice(transaction, spec, in baseFee, in feePerBlobGas, out UInt256 gasPrice))
        {
            GasPrice = gasPrice;
        }
        BlobVersionedHashes = transaction.BlobVersionedHashes ?? [];

        if (extraData.Spec is not null && FrameTxValidation.TryCalculateGasBudget(transaction, extraData.Spec, out _, out _, out ulong maxGas))
            Gas = maxGas;
    }

    /// <summary>Resolves an account nonce in the call's state, preserving keyed sequences and explicit fee budgets.</summary>
    /// <returns><see cref="FrameTxValidation.FeeTooHigh"/> when the repriced budget reaches 2^128; otherwise <c>null</c>.</returns>
    public static string? ResolveCallNonce(Transaction tx, IAccountStateProvider state, IReleaseSpec spec, FrameTransactionForRpc? request)
    {
        if (KeyedNonceManager.UsesKeyedNonce(tx)) return null;
        ulong nonce = state.GetNonce(tx.SenderAddress ?? Address.Zero);
        if (tx.Nonce == nonce) return null;
        tx.Nonce = nonce;
        // EIP-8250 charges for the encoded nonce, which can change after overrides or earlier simulated calls.
        if (!spec.IsEip8250Enabled || request is null) return null;
        request.ApplyFeeBudget(tx, spec);
        return FrameTxValidation.AreFeesBelow2To128(tx) ? null : FrameTxValidation.FeeTooHigh;
    }

    /// <summary>Converts a call whose plain nonce the call state resolves, so the budget is not priced at a nonce that is replaced.</summary>
    public static Result<Transaction> ToCallTransactionAtStateNonce(TransactionForRpc call, IReleaseSpec spec, ulong? gasCap, bool validateFeeCapOrder = true, bool checksFork = true)
    {
        ulong? suppliedNonce = null;
        FrameTransactionForRpc? restore = null;
        if (call is FrameTransactionForRpc { MaxFee: null, NonceKeys: null or { Length: 0 }, Nonce: not null } stateNonceCall && spec.IsEip8250Enabled)
        {
            suppliedNonce = stateNonceCall.Nonce;
            restore = stateNonceCall;
            stateNonceCall.Nonce = null;
        }

        try
        {
            return call.ToCallTransaction(spec, gasCap, validateFeeCapOrder: validateFeeCapOrder, checksFork: checksFork);
        }
        finally
        {
            if (restore is not null) restore.Nonce = suppliedNonce;
        }
    }

    public override Result<Transaction> ToTransaction(bool validateUserInput = false, ulong? gasCap = null, IReleaseSpec? spec = null)
    {
        if (validateUserInput && MaxFee is not null && (MaxFeePerGas is not null || MaxFeePerBlobGas is not null))
            return RpcTransactionErrors.MaxFeeWithPerGasFees;

        Result<Transaction> baseResult = base.ToTransaction(validateUserInput, gasCap, spec);
        if (baseResult.IsError) return baseResult;

        if (!FrameForRpc.TryToFrames(Frames, out TxFrame[]? frames))
            return RpcTransactionErrors.NullEntryIn("frames");

        if (FrameTxValidation.ProofClaimError(frames) is { } claimError)
            return claimError;

        if (BlobVersionedHashes is not null)
        {
            foreach (byte[]? hash in BlobVersionedHashes)
                if (hash is not { Length: Eip4844Constants.BytesPerBlobVersionedHash })
                    return RpcTransactionErrors.InvalidBlobVersionedHashSize;
        }

        // The caller's gas field is not what this type spends, so the cap the base applied to
        // Transaction.GasLimit leaves the work a frame transaction asks for unbounded.
        ulong effectiveCap = gasCap.EffectiveGasCap();
        ulong totalFrameGas = FrameTxValidation.TotalGasLimit(frames);
        if (totalFrameGas > effectiveCap)
            return RpcTransactionErrors.FrameGasAboveCap(totalFrameGas, effectiveCap);

        Transaction tx = baseResult.Data;
        // The invariant FrameTxDecoder establishes for a decoded frame tx, so GasLimit readers see the same
        // value whichever path built it. The processor still derives the real budget from the frames.
        tx.GasLimit = totalFrameGas;
        tx.NonceKeys = NonceKeys;
        tx.Frames = frames;
        tx.BlobVersionedHashes = BlobVersionedHashes;
        ApplyFeeBudget(tx, spec);
        if (!FrameTxValidation.AreFeesBelow2To128(tx))
            return FrameTxValidation.FeeTooHigh;
        return tx;
    }

    /// <summary>Prices the transaction's current frame limits at the requested fees, retaining an explicit budget.</summary>
    public void ApplyFeeBudget(Transaction tx, IReleaseSpec? spec)
    {
        // Block inclusion needs nonce calldata even for an unpriced call or an explicit max_fee.
        if (spec?.IsEip8250Enabled == true && tx.NonceKeys is not { Length: > Eip8250Constants.MaxNonceKeys })
            tx.FrameCalldataStats = FrameTxNonceCalldata.Measure(tx);
        tx.MaxFee = UInt256.Zero;
        tx.MaxFee = MaxFee ?? BudgetFor(tx, MaxFeePerGas ?? GasPrice ?? UInt256.Zero, MaxFeePerBlobGas ?? UInt256.Zero, spec);
        tx.DecodedMaxFeePerGas = FrameTxValidation.ImpliedMaxFeePerGas(tx.MaxFee, tx.GasLimit);
    }

    public override bool ShouldSetBaseFee() => base.ShouldSetBaseFee() || MaxFee.IsPositive();

    /// <summary>Whether any frame omits a gas limit.</summary>
    public bool NeedsFrameGas()
    {
        foreach (FrameForRpc? frame in Frames ?? [])
            if (frame is not null && (frame.ExecutionGas is null || frame.StateGas is null)) return true;
        return false;
    }

    /// <summary>Fills fixed proof limits on the converted transaction and marks the limits that need a search.</summary>
    public (bool[] FillExecution, bool[] FillState) PrepareFrameGasEstimation(Transaction tx, IReleaseSpec spec)
    {
        ReadOnlySpan<FrameForRpc> input = Frames;
        Span<TxFrame> frames = tx.Frames;
        bool[] fillExecution = new bool[input.Length];
        bool[] fillState = new bool[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            TxFrame frame = frames[i];
            fillExecution[i] = input[i].ExecutionGas is null;
            // Proofs cannot spend state gas and pay their entire execution limit, even if the verifier exits early.
            fillState[i] = input[i].StateGas is null && !frame.IsProof;
            if (fillExecution[i] && frame.IsProof
                && FrameTxProofVerifier.GetProtocolVerifier(frame.Target ?? tx.SenderAddress ?? Address.Zero) is { } verifier)
            {
                ulong gas = FrameTxProofVerifier.RequiredGas(frame, verifier, spec);
                frames[i] = new TxFrame(frame.Mode, frame.Flags, frame.Target, gas, frame.StateGasLimit, frame.Value, frame.Data);
                fillExecution[i] = false;
            }
        }

        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
        return (fillExecution, fillState);
    }

    /// <inheritdoc/>
    /// <remarks>A request naming a <c>max_fee</c> gets only the priority fee, since <c>max_fee</c> is its fee cap.</remarks>
    public override Result FillDefaults(in TxFillContext context)
    {
        if (MaxFee is null)
            return base.FillDefaults(context);

        MaxPriorityFeePerGas ??= context.MaxPriorityFeePerGas;
        return Result.Success;
    }

    /// <summary>The budget a call priced per gas buys over <paramref name="maxGas"/>, or <see langword="null"/> for one
    /// naming a <c>max_fee</c>.</summary>
    /// <remarks>For a run whose <c>max_gas</c> is not known when the call is converted, such as a frame gas search.</remarks>
    public UInt256? PerGasBudget(Transaction tx, ulong maxGas) =>
        MaxFee is null ? Price(tx, MaxFeePerGas ?? GasPrice ?? UInt256.Zero, MaxFeePerBlobGas ?? UInt256.Zero, maxGas) : null;

    /// <remarks>Without a fork to price <c>max_gas</c> by, the frame gas sum stands in. For malformed transactions,
    /// <see cref="FrameTxValidation.MaxAllowedFee"/> stands in so the processor can report the structural error.</remarks>
    private static UInt256 BudgetFor(Transaction tx, in UInt256 maxFeePerGas, in UInt256 maxFeePerBlobGas, IReleaseSpec? spec)
    {
        if (maxFeePerGas.IsZero && maxFeePerBlobGas.IsZero)
        {
            return UInt256.Zero;
        }

        if (spec is null)
        {
            return Price(tx, maxFeePerGas, maxFeePerBlobGas, tx.GasLimit);
        }

        if (!FrameTxValidation.IsWellFormed(tx, spec.IsEip7906Enabled, out _)
            || (tx.NonceKeys is { } nonceKeys && !KeyedNonceManager.AreNonceKeysWellFormed(nonceKeys)))
        {
            return FrameTxValidation.MaxAllowedFee;
        }

        return FrameTxValidation.TryCalculateGasBudget(tx, spec, out _, out _, out ulong maxGas)
            ? Price(tx, maxFeePerGas, maxFeePerBlobGas, maxGas)
            : FrameTxValidation.MaxAllowedFee;
    }

    private static UInt256 Price(Transaction tx, in UInt256 maxFeePerGas, in UInt256 maxFeePerBlobGas, ulong maxGas) =>
        UInt256.MultiplyOverflow(maxFeePerGas, (UInt256)maxGas, out UInt256 gasBudget)
        || UInt256.MultiplyOverflow(maxFeePerBlobGas, (UInt256)tx.GetBlobGas(), out UInt256 blobBudget)
        || UInt256.AddOverflow(gasBudget, blobBudget, out UInt256 budget)
            ? UInt256.MaxValue
            : budget;

    public new static FrameTransactionForRpc FromTransaction(Transaction tx, in TransactionForRpcContext extraData)
        => new(tx, extraData);
}
