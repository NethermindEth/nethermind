// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Proxy.Models.Simulate;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;

namespace Nethermind.JsonRpc.Modules.Eth;

public class SimulateTxExecutor<TTrace>(
    ISimulateBridge simulateBridge,
    IBlockFinder? blockFinder,
    IJsonRpcConfig rpcConfig,
    ISpecProvider specProvider,
    ISimulateBlockTracerFactory<TTrace> simulateBlockTracerFactory,
    ulong? secondsPerSlot = null,
    bool readLoneBlobFeeCapAsAbsent = true,
    bool callSemantics = false)
{
    private readonly ISimulateBridge _simulateBridge = simulateBridge;
    private readonly IJsonRpcConfig _rpcConfig = rpcConfig;
    private readonly long _blocksLimit = rpcConfig.MaxSimulateBlocksCap ?? 256;
    private readonly long _callsLimit = rpcConfig.MaxSimulateCallsCap ?? 10000;
    private readonly long _callsPerBlockLimit = rpcConfig.MaxSimulateCallsPerBlockCap ?? 5000;
    private readonly ulong _secondsPerSlot = secondsPerSlot ?? new BlocksConfig().SecondsPerSlot;

    private Result<SimulatePayload<TransactionWithSourceDetails>> Prepare(SimulatePayload<TransactionForRpc> call, BlockHeader header, out int errorCode)
    {
        errorCode = ErrorCodes.InvalidInput;
        List<BlockStateCall<TransactionWithSourceDetails>>? blockStateCalls = null;

        if (call.BlockStateCalls is not null)
        {
            blockStateCalls = [with(call.BlockStateCalls.Count)];

            foreach (BlockStateCall<TransactionForRpc> blockStateCall in call.BlockStateCalls)
            {
                // As in Geth, a block's state overrides are validated before its calls.
                if (StateOverrideValidation.GetStorageConflictError(blockStateCall.StateOverrides) is { } storageError)
                {
                    errorCode = callSemantics ? ErrorCodes.InvalidInput : ErrorCodes.InvalidParams;
                    return storageError;
                }

                TransactionWithSourceDetails[]? calls = null;

                if (blockStateCall.Calls is not null)
                {
                    calls = new TransactionWithSourceDetails[blockStateCall.Calls.Length];
                    // The calls convert against the fork of the block they are simulated in, which the
                    // normalized block overrides number and time.
                    BlockOverride overrides = blockStateCall.BlockOverrides!;
                    IReleaseSpec spec = specProvider.GetSpec(overrides.Number!.Value, overrides.Time);

                    for (int i = 0; i < blockStateCall.Calls.Length; i++)
                    {
                        TransactionForRpc callTransactionModel = readLoneBlobFeeCapAsAbsent
                            ? BlobTransactionForRpc.WithLoneBlobFeeCapOmitted(blockStateCall.Calls[i])
                            : blockStateCall.Calls[i];
                        LegacyTransactionForRpc? asLegacy = callTransactionModel as LegacyTransactionForRpc;
                        bool hadGasLimitInRequest = asLegacy?.Gas is not null;
                        bool hadNonceInRequest = asLegacy?.Nonce is not null;

                        // After London geth's preCheck compares the fees before the fork of a blob or set-code call, so a
                        // call with an explicit fee cap below its priority fee converts without the fork check and fails
                        // on the fee order when it runs.
                        RequestedFees? tipAboveFeeCap = spec.IsEip1559Enabled
                            && callTransactionModel is EIP1559TransactionForRpc { MaxFeePerGas: { } feeCap, MaxPriorityFeePerGas: { } priorityFee }
                            && feeCap < priorityFee
                                ? new RequestedFees(feeCap, priorityFee)
                                : null;
                        Result<Transaction> txResult = callTransactionModel.ToCallTransaction(spec, _rpcConfig.GasCap,
                            validateUserInput: call.Validation, validateFeeCapOrder: false, checksFork: tipAboveFeeCap is null);
                        if (!txResult.Success(out Transaction? tx, out string? error))
                        {
                            return error;
                        }

                        // An unsigned legacy transaction has a v of 0, which carries no EIP-155 chain id.
                        tx.ChainId = tx.Type == TxType.Legacy ? null : _simulateBridge.GetChainId();
                        // As in geth's call defaults, an omitted blob fee cap is zero.
                        if (tx.SupportsBlobs) tx.MaxFeePerBlobGas ??= UInt256.Zero;
                        // As in geth's call defaults, a fee cap omitted with no gasPrice to stand in for it is zero.
                        if (callTransactionModel is EIP1559TransactionForRpc { MaxFeePerGas: null, GasPrice: null } && tx.IsTipAboveFeeCap(spec))
                        {
                            tipAboveFeeCap = new RequestedFees(tx.MaxFeePerGas, tx.MaxPriorityFeePerGas);
                        }

                        calls[i] = new TransactionWithSourceDetails
                        {
                            HadGasLimitInRequest = hadGasLimitInRequest,
                            // The block checks the gas as requested, before the conversion clamped it to the RPC gas cap.
                            GasLimitToFitBlock = !callSemantics && hadGasLimitInRequest ? asLegacy!.Gas : null,
                            HadNonceInRequest = hadNonceInRequest,
                            FrameRequest = callTransactionModel as FrameTransactionForRpc,
                            TipAboveFeeCap = tipAboveFeeCap,
                            Transaction = tx
                        };
                    }
                }

                blockStateCalls.Add(new BlockStateCall<TransactionWithSourceDetails>
                {
                    BlockOverrides = blockStateCall.BlockOverrides,
                    StateOverrides = blockStateCall.StateOverrides,
                    Calls = calls
                });
            }
        }

        return new SimulatePayload<TransactionWithSourceDetails>
        {
            TraceTransfers = call.TraceTransfers,
            Validation = call.Validation,
            ReturnFullTransactionObjects = call.ReturnFullTransactionObjects,
            BlockStateCalls = blockStateCalls
        };
    }

    private static bool HasNullWithdrawal(Withdrawal?[] withdrawals)
    {
        foreach (Withdrawal? withdrawal in withdrawals)
        {
            if (withdrawal?.Address is null) return true;
        }

        return false;
    }

    /// <summary>
    /// The code of a priority fee above the fee cap: invalid params, as in geth's simulate, or invalid input for calls,
    /// as eth_call fails them.
    /// </summary>
    private int FeeOrderErrorCode => callSemantics ? ErrorCodes.InvalidInput : ErrorCodes.InvalidParams;

    public ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>> Execute(
        SimulatePayload<TransactionForRpc> call,
        BlockParameter? blockParameter,
        Dictionary<Address, AccountOverride>? stateOverride = null,
        SearchResult<BlockHeader>? searchResult = null,
        CancellationToken cancellationToken = default)
    {
        if (call.BlockStateCalls is null || call.BlockStateCalls.Count == 0)
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(SimulateErrorMessages.EmptyBlockStateCalls, ErrorCodes.InvalidParams);

        if (call.BlockStateCalls!.Count > _rpcConfig.MaxSimulateBlocksCap)
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(
                $"This node is configured to support only {_rpcConfig.MaxSimulateBlocksCap} blocks", ErrorCodes.ClientLimitExceededError);

        foreach (BlockStateCall<TransactionForRpc>? block in call.BlockStateCalls)
        {
            if (block is null || block.Calls is { } calls && Array.IndexOf(calls, null) >= 0)
                return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(
                    block is null ? SimulateErrorMessages.NullBlock : SimulateErrorMessages.NullCall, ErrorCodes.InvalidParams);

            if (block.BlockOverrides?.Withdrawals is { } withdrawals && HasNullWithdrawal(withdrawals))
                return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(SimulateErrorMessages.NullWithdrawal, ErrorCodes.InvalidParams);

            if (block.BlockOverrides?.GasLimit > long.MaxValue)
                return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(
                    $"GasLimit value is too large, max value {long.MaxValue}", ErrorCodes.ClientLimitExceededError);
        }

        string? callsLimitError = GetCallsLimitError(call.BlockStateCalls);
        if (callsLimitError is not null)
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(callsLimitError, ErrorCodes.ClientLimitExceededError);

        if (searchResult is null)
        {
            ArgumentNullException.ThrowIfNull(blockFinder);
            searchResult = blockFinder.SearchForHeader(blockParameter);
        }

        if (searchResult.Value.IsError || searchResult.Value.Object is null)
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(searchResult.Value);

        BlockHeader header = searchResult.Value.Object;

        if (!_simulateBridge.HasStateForBlock(header!))
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail($"No state available for block {header.ToString(BlockHeader.Format.FullHashAndNumber)}",
                ErrorCodes.ResourceNotFound);

        if (call.BlockStateCalls?.Count > _blocksLimit)
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(
                $"Too many blocks provided, node is configured to simulate up to {_blocksLimit} while {call.BlockStateCalls?.Count} were given",
                ErrorCodes.InvalidParams);

        if (call.BlockStateCalls is not null)
        {
            ulong lastBlockNumber = header.Number;
            ulong lastBlockTime = header.Timestamp;

            using ArrayPoolListRef<BlockStateCall<TransactionForRpc>> completeBlockStateCalls = new(call.BlockStateCalls.Count);

            foreach (BlockStateCall<TransactionForRpc>? blockToSimulate in call.BlockStateCalls)
            {
                blockToSimulate.BlockOverrides ??= new BlockOverride();
                ulong givenNumber = blockToSimulate.BlockOverrides.GetBlockNumber(lastBlockNumber);

                if (givenNumber > long.MaxValue)
                    return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail($"Block number too big {givenNumber}!", ErrorCodes.InvalidParams);

                if (givenNumber <= lastBlockNumber)
                    return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(SimulateErrorMessages.BlockNumberNotIncreasing, ErrorCodes.InvalidInputBlocksOutOfOrder);

                if (givenNumber - header.Number > (ulong)_blocksLimit)
                    return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail($"too many blocks", ErrorCodes.ClientLimitExceededError);

                for (ulong fillBlockNumber = lastBlockNumber + 1; fillBlockNumber < givenNumber; fillBlockNumber++)
                {
                    if (lastBlockTime > ulong.MaxValue - _secondsPerSlot)
                        return DefaultTimeOverflow(lastBlockTime);

                    ulong fillBlockTime = lastBlockTime + _secondsPerSlot;
                    completeBlockStateCalls.Add(new BlockStateCall<TransactionForRpc>
                    {
                        BlockOverrides = new BlockOverride { Number = fillBlockNumber, Time = fillBlockTime },
                        StateOverrides = null,
                        Calls = []
                    });
                    lastBlockTime = fillBlockTime;
                }

                blockToSimulate.BlockOverrides.Number = givenNumber;

                if (blockToSimulate.BlockOverrides.Time is { } blockTime)
                {
                    if (blockTime <= lastBlockTime)
                    {
                        return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail($"Block timestamp out of order {blockToSimulate.BlockOverrides.Time} is <= than given base timestamp of {lastBlockTime}!", ErrorCodes.BlockTimestampNotIncreased);
                    }
                    lastBlockTime = blockTime;
                }
                else
                {
                    if (lastBlockTime > ulong.MaxValue - _secondsPerSlot)
                        return DefaultTimeOverflow(lastBlockTime);

                    lastBlockTime += _secondsPerSlot;
                    blockToSimulate.BlockOverrides.Time = lastBlockTime;
                }
                lastBlockNumber = givenNumber;

                if (blockToSimulate.StateOverrides is not null)
                {
                    IReleaseSpec spec = specProvider.GetSpec(givenNumber, blockToSimulate.BlockOverrides.Time);
                    foreach ((Address address, AccountOverride? accountOverride) in blockToSimulate.StateOverrides)
                    {
                        if (accountOverride?.MovePrecompileToAddress is null) continue;

                        if (spec.IsPrecompile(address) && accountOverride.MovePrecompileToAddress == address)
                            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(
                                "MovePrecompileToAddress referenced itself in replacement",
                                ErrorCodes.MovePrecompileSelfReference);
                    }
                }

                completeBlockStateCalls.Add(blockToSimulate);
            }
            call.BlockStateCalls = [.. completeBlockStateCalls];
        }

        Result<SimulatePayload<TransactionWithSourceDetails>> prepareResult = Prepare(call, header, out int errorCode);
        return !prepareResult.Success(out SimulatePayload<TransactionWithSourceDetails>? data, out string? error)
            ? ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(error, errorCode)
            : Execute(header.Clone(), data, stateOverride, cancellationToken);
    }

    private static ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>> DefaultTimeOverflow(ulong lastBlockTime) =>
        ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(
            $"Default block timestamp after {lastBlockTime} overflows uint64",
            ErrorCodes.BlockTimestampNotIncreased);

    private ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>> Execute(
        BlockHeader header,
        SimulatePayload<TransactionWithSourceDetails> tx,
        Dictionary<Address, AccountOverride>? stateOverride,
        CancellationToken token)
    {
        SimulateOutput<TTrace> results = _simulateBridge.Simulate(header, tx, simulateBlockTracerFactory, _rpcConfig.GasCap.EffectiveGasCap(), token);

        foreach (SimulateBlockResult<TTrace> item in results.Items)
        {
            if (item is SimulateBlockResult<SimulateCallResult> result)
            {
                foreach (SimulateCallResult? call in result.Calls)
                {
                    if (call is { Error: not null } && !string.IsNullOrEmpty(call.Error.Message))
                    {
                        EvmExceptionType exception = call.Error.EvmException;
                        call.Error.Code = MapEvmExceptionType(exception);
                        if (exception != EvmExceptionType.Revert)
                        {
                            call.Error.Message = call.Error.EvmException.GetEvmExceptionDescription();
                            call.Error.Data = null;
                        }
                    }
                }
            }
        }

        int? errorCode = results.TransactionResult.TransactionExecuted
            ? null
            : MapSimulateErrorCode(results.TransactionResult);
        if (results.IsInvalidInput) errorCode = ErrorCodes.Default;

        if (results.Error is null)
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Success([.. results.Items]);

        if (errorCode is not null)
        {
            string message = MapSimulateErrorMessage(results.TransactionResult) ?? results.Error!;
            return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(message, errorCode.Value);
        }

        return ResultWrapper<IReadOnlyList<SimulateBlockResult<TTrace>>>.Fail(results.Error);
    }

    private int MapSimulateErrorCode(TransactionResult txResult)
    {
        if (txResult.Error == TransactionResult.ErrorType.TipAboveFeeCap)
        {
            return FeeOrderErrorCode;
        }

        if (txResult.Error != TransactionResult.ErrorType.None)
        {
            return TransactionErrorCodes.Get(txResult.Error) ?? ErrorCodes.InternalError;
        }

        return MapEvmExceptionType(txResult.EvmExceptionType);
    }

    /// <summary>
    /// Returns a fixed error message for some eth_simulateV1 error types,
    /// or <see langword="null"/> to keep the transaction's own error.
    /// </summary>
    private static string? MapSimulateErrorMessage(TransactionResult txResult) =>
        txResult.Error switch
        {
            TransactionResult.ErrorType.MaxFeePerGasBelowBaseFee
                or TransactionResult.ErrorType.MinerPremiumNegative
                => SimulateErrorMessages.FeeCapBelowBaseFee,
            TransactionResult.ErrorType.InsufficientSenderBalance
                or TransactionResult.ErrorType.InsufficientMaxFeePerGasForSenderBalance
                => SimulateErrorMessages.InsufficientFunds,
            _ => null
        };

    private static int MapEvmExceptionType(EvmExceptionType type) => type switch
    {
        EvmExceptionType.Revert => ErrorCodes.ExecutionReverted,
        _ => ErrorCodes.VMError
    };

    private string? GetCallsLimitError(List<BlockStateCall<TransactionForRpc>> blockStateCalls)
    {
        long count = 0;
        foreach (BlockStateCall<TransactionForRpc> blockStateCall in blockStateCalls)
        {
            int blockCount = blockStateCall.Calls?.Length ?? 0;
            if (blockCount > _callsPerBlockLimit)
                return $"too many calls in block: {blockCount} > {_callsPerBlockLimit}";

            count += blockCount;
        }

        return count > _callsLimit ? $"too many calls: {count} > {_callsLimit}" : null;
    }
}

/// <summary>
/// Canonical eth_simulateV1 error message strings shared between the executor and tests.
/// </summary>
internal static class SimulateErrorMessages
{
    /// <summary>
    /// Returned when <c>maxFeePerGas</c> is below the block <c>baseFeePerGas</c>
    /// (error code <see cref="ErrorCodes.FeeCapBelowBaseFee"/>).
    /// </summary>
    public const string FeeCapBelowBaseFee = RpcTransactionErrors.FeeCapBelowBaseFee;

    /// <summary>
    /// Returned when the sender does not have enough balance to cover gas + value
    /// (error code <see cref="ErrorCodes.InsufficientFunds"/>).
    /// </summary>
    public const string InsufficientFunds = "Insufficient funds to pay for gas fees and value for a transaction";

    /// <summary>
    /// Returned when a simulated block number is not strictly greater than the previous one
    /// (error code <see cref="ErrorCodes.InvalidInputBlocksOutOfOrder"/>). Mandated verbatim by
    /// the execution-apis spec.
    /// </summary>
    public const string BlockNumberNotIncreasing = "Block number in sequence did not increase";

    /// <summary>
    /// Returned when <c>blockStateCalls</c> is an empty array
    /// (error code <see cref="ErrorCodes.InvalidParams"/>).
    /// </summary>
    public const string EmptyBlockStateCalls = "empty input";

    /// <summary>
    /// Returned when an entry of <c>blockStateCalls</c> is <c>null</c>
    /// (error code <see cref="ErrorCodes.InvalidParams"/>).
    /// </summary>
    public const string NullBlock = "Simulated blocks must not be null.";

    /// <summary>
    /// Returned when an entry of a block's <c>calls</c> is <c>null</c>
    /// (error code <see cref="ErrorCodes.InvalidParams"/>).
    /// </summary>
    public const string NullCall = "Simulated calls must not be null.";

    /// <summary>
    /// Returned when an entry of a block's <c>withdrawals</c> override, or its address, is <c>null</c>
    /// (error code <see cref="ErrorCodes.InvalidParams"/>).
    /// </summary>
    public const string NullWithdrawal = "Simulated withdrawals and their addresses must not be null.";
}
