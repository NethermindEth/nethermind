// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Data;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.JsonRpc.Modules.Eth;

public partial class EthRpcModule
{
    public ResultWrapper<CallManyResult[][]> eth_callMany(
        CallManyBundle[] bundles,
        CallManyStateContext? stateContext = null,
        Dictionary<Address, AccountOverride>? stateOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (GetBundlesError(bundles) is { } bundlesError) return bundlesError;

        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(stateContext?.BlockNumber);
        if (searchResult.IsError)
        {
            return GetFailureResult<CallManyResult[][], BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader header = searchResult.Object!;
        if (FindReplayedBlock(header, stateContext?.TransactionIndex ?? CallManyStateContext.AllTransactions, out Block? replayedBlock) is { } replayError) return replayError;

        BlockHeader? stateHeader = replayedBlock is null ? header : _blockFinder.FindParentHeader(header, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
        if (stateHeader is null || !_blockchainBridge.HasStateForBlock(stateHeader)) return GetStateFailureResult<CallManyResult[][]>(stateHeader ?? header);

        if (StateOverrideValidation.GetError(stateOverride, _specProvider.GetSpec(header)) is { } overrideError)
            return ResultWrapper<CallManyResult[][]>.Fail(overrideError.Message, overrideError.Code);

        if (PrepareBundles(bundles, header, out CallBundle[] prepared) is { } prepareError) return prepareError;

        Result<CallOutput[][]> result = _blockchainBridge.CallMany(
            header, prepared, replayedBlock, (int)(stateContext?.TransactionIndex ?? 0), stateOverride, _rpcConfig.GasCap.EffectiveGasCap(), _rpcConfig.EstimateErrorMargin, cancellationToken);
        return result.Success(out CallOutput[][]? outputs, out string? error)
            ? ResultWrapper<CallManyResult[][]>.Success(Array.ConvertAll(outputs, static bundle => Array.ConvertAll(bundle, ToCallManyResult)))
            : ResultWrapper<CallManyResult[][]>.Fail(error, ErrorCodes.ExecutionError);
    }

    private ResultWrapper<CallManyResult[][]>? GetBundlesError(CallManyBundle[]? bundles)
    {
        if (bundles is null or []) return ResultWrapper<CallManyResult[][]>.Fail("bundles are empty", ErrorCodes.InvalidParams);

        // A header holds no larger gas limit, even with an uncapped RPC gas limit.
        ulong gasCap = Math.Min(_rpcConfig.GasCap.EffectiveGasCap(), (ulong)long.MaxValue);
        long calls = 0;
        for (int i = 0; i < bundles.Length; i++)
        {
            if (bundles[i]?.Transactions is not { } transactions || Array.IndexOf(transactions, null) >= 0)
                return ResultWrapper<CallManyResult[][]>.Fail($"bundle {i} has null transactions", ErrorCodes.InvalidParams);
            if (BlockchainBridge.GetUnsupportedBlockOverrideError(bundles[i].BlockOverride) is { } blockOverrideError)
                return ResultWrapper<CallManyResult[][]>.Fail(blockOverrideError, ErrorCodes.InvalidParams);
            if (bundles[i].BlockOverride?.GasLimit > gasCap)
                return ResultWrapper<CallManyResult[][]>.Fail($"GasLimit value is too large, max value {gasCap}", ErrorCodes.InvalidInput);
            if (transactions.Length > _rpcConfig.MaxSimulateCallsPerBlockCap)
                return ResultWrapper<CallManyResult[][]>.Fail($"too many calls in bundle {i}, max {_rpcConfig.MaxSimulateCallsPerBlockCap}", ErrorCodes.ClientLimitExceededError);
            calls += transactions.Length;
        }

        return calls > _rpcConfig.MaxSimulateCallsCap
            ? ResultWrapper<CallManyResult[][]>.Fail($"too many calls, max {_rpcConfig.MaxSimulateCallsCap}", ErrorCodes.ClientLimitExceededError)
            : null;
    }

    /// <summary>Finds the block whose first <paramref name="transactionIndex"/> transactions have to be replayed.</summary>
    /// <param name="replayedBlock">Null when the calls follow every transaction, so they run on the state after the block.</param>
    private ResultWrapper<CallManyResult[][]>? FindReplayedBlock(BlockHeader header, long transactionIndex, out Block? replayedBlock)
    {
        replayedBlock = null;
        if (transactionIndex == CallManyStateContext.AllTransactions) return null;

        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(new BlockParameter(header.Hash!));
        if (searchResult.IsError) return ResultWrapper<CallManyResult[][]>.Fail(searchResult);

        int transactionCount = searchResult.Object!.Transactions.Length;
        if (transactionIndex < 0 || transactionIndex > transactionCount)
            return ResultWrapper<CallManyResult[][]>.Fail($"transactionIndex {transactionIndex} is out of range, block {header.Number} has {transactionCount} transactions", ErrorCodes.InvalidParams);

        if (transactionIndex < transactionCount) replayedBlock = searchResult.Object;
        return null;
    }

    private ResultWrapper<CallManyResult[][]>? PrepareBundles(CallManyBundle[] bundles, BlockHeader header, out CallBundle[] prepared)
    {
        prepared = new CallBundle[bundles.Length];
        CallManyTxPreparer preparer = new(_blockchainBridge, _blockFinder, _rpcConfig, _specProvider);
        for (int i = 0; i < bundles.Length; i++)
        {
            TransactionForRpc[] transactions = bundles[i].Transactions!;
            IReleaseSpec spec = GetCallSpec(_specProvider, header, bundles[i].BlockOverride);
            BundledCall[] calls = new BundledCall[transactions.Length];
            for (int j = 0; j < transactions.Length; j++)
            {
                bool noBaseFee = !transactions[j].ShouldSetBaseFee();
                if (!preparer.PrepareCall(transactions[j], spec).Success(out Transaction? transaction, out string? error))
                    return ResultWrapper<CallManyResult[][]>.Fail($"bundle {i}, transaction {j}: {error}", ErrorCodes.InvalidInput);
                // The gas cap is shared, so a call that names no gas must not be able to burn all of it where a block could not.
                if (transactions[j].Gas is null && !transaction.SupportsFrames)
                    transaction.GasLimit = Math.Min(transaction.GasLimit, bundles[i].BlockOverride?.GasLimit ?? header.GasLimit);
                calls[j] = new BundledCall(transaction, noBaseFee, transactions[j] as FrameTransactionForRpc);
            }

            prepared[i] = new CallBundle(calls, bundles[i].BlockOverride);
        }

        return null;
    }

    private static CallManyResult ToCallManyResult(CallOutput output) =>
        output.Error is null
            ? new CallManyResult { Value = output.OutputData ?? [] }
            : new CallManyResult { Error = output.Error };

    private sealed class CallManyTxPreparer(IBlockchainBridge blockchainBridge, IBlockFinder blockFinder, IJsonRpcConfig rpcConfig, ISpecProvider specProvider)
        : CallTxExecutor(blockchainBridge, blockFinder, rpcConfig, specProvider)
    {
        // Frame limits cannot be lowered to the gas cap, so the bridge reports a call above it without failing the others.
        public Result<Transaction> PrepareCall(TransactionForRpc call, IReleaseSpec spec) =>
            call is FrameTransactionForRpc ? Prepare(call, spec, gasCap: null) : Prepare(call, spec);
    }
}
