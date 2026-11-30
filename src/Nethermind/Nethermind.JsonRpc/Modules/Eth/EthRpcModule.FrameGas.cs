// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.Precompiles;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;

namespace Nethermind.JsonRpc.Modules.Eth;

public partial class EthRpcModule
{
    /// <summary>Runs <paramref name="executor"/> on the request, first filling any omitted frame gas limits.</summary>
    /// <remarks>An omitted limit is resolved only when its frame can succeed, so a frame that always reverts fails the
    /// call with <see cref="ErrorCodes.ExecutionReverted"/> instead of returning a result as explicit limits would.</remarks>
    private ResultWrapper<TResult> ExecuteWithFrameGas<TResult>(TxExecutor<TResult> executor, SignableTransactionForRpc request,
        BlockParameter? blockParameter, Dictionary<Address, AccountOverride>? stateOverride, CancellationToken cancellationToken,
        BlockOverride? blockOverride = null, SearchResult<BlockHeader>? searchResult = null)
    {
        // Requests the executor rejects before execution get its errors, as they would with explicit limits.
        if (request is not FrameTransactionForRpc frameTx || !NeedsFrameGas(frameTx) || blockOverride?.GasLimit > _rpcConfig.GasCap.EffectiveGasCap())
            return executor.ExecuteTx(request, blockParameter, stateOverride, blockOverride, cancellationToken, searchResult);

        SearchResult<BlockHeader> search = searchResult ?? _blockFinder.SearchForHeader(blockParameter);
        if (search.IsError) return ResultWrapper<TResult>.Fail(search);
        if (!_blockchainBridge.HasStateForBlock(search.Object!))
            return executor.ExecuteTx(request, blockParameter, stateOverride, blockOverride, cancellationToken, search);
        Result<FrameForRpc[]> result = FillFrameGas(frameTx, search.Object!, cancellationToken, out int errorCode, stateOverride, blockOverride);
        if (!result) return ResultWrapper<TResult>.Fail(result.Error!, errorCode);

        FrameForRpc[]? originalFrames = frameTx.Frames;
        frameTx.Frames = result.Data;
        try
        {
            return executor.ExecuteTx(request, blockParameter, stateOverride, blockOverride, cancellationToken, search);
        }
        finally
        {
            frameTx.Frames = originalFrames;
        }
    }

    private static bool NeedsFrameGas(FrameTransactionForRpc transaction)
    {
        foreach (FrameForRpc? frame in transaction.Frames ?? [])
            if (frame is not null && (frame.ExecutionGas is null || frame.StateGas is null)) return true;
        return false;
    }

    /// <returns>The filled frames, or the failure with <see cref="ErrorCodes.ExecutionReverted"/> when a frame reverted.</returns>
    private Result<FrameForRpc[]> FillFrameGas(FrameTransactionForRpc request, BlockHeader header, CancellationToken token, out int errorCode,
        Dictionary<Address, AccountOverride>? stateOverride = null, BlockOverride? blockOverride = null, bool checksFork = true)
    {
        errorCode = ErrorCodes.InvalidInput;
        if (!_blockchainBridge.HasStateForBlock(header)) return Result<FrameForRpc[]>.Fail("No state available for block");
        if (BlockchainBridge.GetUnsupportedBlockOverrideError(blockOverride) is { } blockOverrideError)
        {
            errorCode = ErrorCodes.InvalidParams;
            return Result<FrameForRpc[]>.Fail(blockOverrideError);
        }
        IReleaseSpec spec = _specProvider.GetSpec(blockOverride?.ApplyTo(header) ?? header);
        if (StateOverrideValidation.GetError(stateOverride, spec) is { } stateOverrideError)
            return Result<FrameForRpc[]>.Fail(stateOverrideError);
        Result<Transaction> converted = request.ToCallTransaction(spec, _rpcConfig.GasCap, validateFeeCapOrder: false, checksFork: checksFork);
        if (!converted.Success(out Transaction? tx, out string? error)) return Result<FrameForRpc[]>.Fail(error);
        tx.ChainId = _blockchainBridge.GetChainId();
        if (!FrameTxValidation.IsWellFormed(tx, spec.IsEip7906Enabled, out error)) return Result<FrameForRpc[]>.Fail(error!);
        ulong gasCap = _rpcConfig.GasCap.EffectiveGasCap();
        Func<ulong, UInt256>? maxFeeAt = request.PerGasBudget(tx, gasCap) is null ? null : maxGas => request.PerGasBudget(tx, maxGas)!.Value;

        FrameForRpc[] input = request.Frames!;
        bool[] fillExecution = new bool[input.Length];
        bool[] fillState = new bool[input.Length];
        for (int i = 0; i < input.Length; i++)
        {
            TxFrame frame = tx.Frames![i];
            fillExecution[i] = input[i].ExecutionGas is null;
            // A proof frame's state limit is zero by construction, and it is charged its whole execution limit, so a
            // verifier precompile gets exactly its access and cost rather than whatever a search settles on.
            fillState[i] = input[i].StateGas is null && !frame.IsProof;
            Address verifier = frame.Target ?? tx.SenderAddress!;
            if (fillExecution[i] && frame.IsProof && spec.IsPrecompile(verifier) && FrameTxProofVerifier.GetVerifierPrecompile(verifier) is { } precompile)
            {
                ulong gas = Eip8038Constants.WarmAccess + precompile.BaseGasCost(spec) + precompile.DataGasCost(frame.Data, spec);
                tx.Frames[i] = new TxFrame(frame.Mode, frame.Flags, frame.Target, gas, 0, frame.Value, frame.Data);
                fillExecution[i] = false;
            }
        }

        tx.GasLimit = FrameTxValidation.TotalGasLimit(tx.Frames);
        BlockHeader executionHeader = header.Clone();
        if (!request.ShouldSetBaseFee())
        {
            executionHeader.BaseFeePerGas = 0;
            if (blockOverride?.BaseFeePerGas is not null) blockOverride = blockOverride.WithBaseFee(0);
        }
        Result<TxFrame[]> result = _blockchainBridge.EstimateFrameGas(executionHeader, tx, fillExecution, fillState,
            gasCap, _rpcConfig.EstimateErrorMargin, maxFeeAt, stateOverride, blockOverride, token, out bool executionReverted);
        if (executionReverted) errorCode = ErrorCodes.ExecutionReverted;
        if (!result.Success(out TxFrame[]? frames, out error)) return Result<FrameForRpc[]>.Fail(error!);
        return FrameForRpc.FromFrames(frames);
    }
}
