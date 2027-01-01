// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.JsonRpc.Modules.Eth;

public partial class EthRpcModule
{
    public ResultWrapper<CallBundleResponse> eth_callBundle(CallBundleRequest bundle, CancellationToken cancellationToken = default)
    {
        if (bundle.Txs is null or []) return ResultWrapper<CallBundleResponse>.Fail("bundle missing txs", ErrorCodes.InvalidParams);
        if (bundle.BlockNumber is null or 0) return ResultWrapper<CallBundleResponse>.Fail("bundle missing blockNumber", ErrorCodes.InvalidParams);

        // BlockOverride takes no gas limit above long.MaxValue.
        ulong gasCap = Math.Min(_rpcConfig.GasCap.EffectiveGasCap(), long.MaxValue);
        if (bundle.GasLimit > gasCap)
            return ResultWrapper<CallBundleResponse>.Fail($"GasLimit value is too large, max value {gasCap}", ErrorCodes.InvalidInput);

        SearchResult<BlockHeader> searchResult = _blockFinder.SearchForHeader(bundle.StateBlockNumber);
        if (searchResult.IsError)
        {
            return GetFailureResult<CallBundleResponse, BlockHeader>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedHeadersYet());
        }

        BlockHeader stateBlock = searchResult.Object!;
        if (!_blockchainBridge.HasStateForBlock(stateBlock)) return GetStateFailureResult<CallBundleResponse>(stateBlock);

        Transaction[] transactions = new Transaction[bundle.Txs.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            if (bundle.Txs[i] is not { } rlp || DecodeRawTransaction(rlp) is not { } decoded)
                return ResultWrapper<CallBundleResponse>.Fail($"transaction {i}: Invalid RLP.", ErrorCodes.TransactionRejected, isRequestError: true);
            transactions[i] = decoded.Transaction;
        }

        BlockOverride block = new()
        {
            Number = bundle.BlockNumber,
            Time = bundle.Timestamp,
            GasLimit = bundle.GasLimit,
            FeeRecipient = bundle.Coinbase,
            BaseFeePerGas = bundle.BaseFee
        };

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (bundle.Timeout is { } milliseconds and > 0 and <= int.MaxValue) timeout.CancelAfter((int)milliseconds);

        Result<BundleSimulation> result = _blockchainBridge.CallBundle(stateBlock, transactions, block, gasCap, timeout.Token);
        return result.Success(out BundleSimulation? simulation, out string? error)
            ? ResultWrapper<CallBundleResponse>.Success(CreateCallBundleResponse(simulation, stateBlock.Number))
            : ResultWrapper<CallBundleResponse>.Fail(error, ErrorCodes.TransactionRejected, isRequestError: true);
    }

    private static CallBundleResponse CreateCallBundleResponse(BundleSimulation simulation, ulong stateBlockNumber)
    {
        IReadOnlyList<BundledTransactionResult> results = simulation.Results;
        CallBundleTransactionResult[] transactions = new CallBundleTransactionResult[results.Count];
        KeccakHash bundleHash = KeccakHash.Create();
        UInt256 totalFees = UInt256.Zero;
        ulong totalGasUsed = 0;
        ulong totalBlobGasUsed = 0;
        for (int i = 0; i < transactions.Length; i++)
        {
            BundledTransactionResult result = results[i];
            Transaction transaction = result.Transaction;
            UInt256 fees = result.GasPrice * result.GasUsed;
            totalFees += fees;
            totalGasUsed += result.GasUsed;
            ulong blobGasUsed = BlobGasCalculator.CalculateBlobGas(transaction);
            totalBlobGasUsed += blobGasUsed;
            bundleHash.Update(transaction.Hash!.Bytes);
            transactions[i] = new CallBundleTransactionResult
            {
                CoinbaseDiff = result.CoinbaseDiff.ToString(),
                EthSentToCoinbase = result.CoinbaseDiff.SaturatingSub(fees).ToString(),
                FromAddress = transaction.SenderAddress!,
                GasFees = fees.ToString(),
                GasPrice = PerGas(result.CoinbaseDiff, result.GasUsed).ToString(),
                GasUsed = result.GasUsed,
                BlobGasUsed = blobGasUsed == 0 ? null : blobGasUsed,
                ToAddress = transaction.To?.ToString() ?? "0x",
                TxHash = transaction.Hash!,
                Value = result.Error is null ? result.Output : null,
                Error = result.Error,
                Revert = result.Error is null || result.Output.Length == 0 ? null : result.Output
            };
        }

        return new CallBundleResponse
        {
            BundleHash = new Hash256(bundleHash.GenerateValueHash()),
            BundleGasPrice = PerGas(simulation.CoinbaseDiff, totalGasUsed).ToString(),
            CoinbaseDiff = simulation.CoinbaseDiff.ToString(),
            EthSentToCoinbase = simulation.CoinbaseDiff.SaturatingSub(totalFees).ToString(),
            GasFees = totalFees.ToString(),
            Results = transactions,
            StateBlockNumber = stateBlockNumber,
            TotalBlobGasUsed = totalBlobGasUsed == 0 ? null : totalBlobGasUsed,
            TotalGasUsed = totalGasUsed
        };
    }

    /// <remarks>Some chains have transactions that use no gas, such as the signing transactions of XDC.</remarks>
    private static UInt256 PerGas(in UInt256 amount, ulong gas) => gas == 0 ? UInt256.Zero : amount / gas;
}
