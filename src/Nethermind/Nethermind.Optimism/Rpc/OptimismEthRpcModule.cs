// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Filters;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Client;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.FeeHistory;
using Nethermind.JsonRpc.Modules.Eth.GasPrice;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Serialization.Json;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.TxPool;
using Nethermind.Wallet;

namespace Nethermind.Optimism.Rpc;

public class OptimismEthRpcModule(
    IJsonRpcConfig rpcConfig,
    IBlockchainBridge blockchainBridge,
    FilterStore filterStore,
    FilterManager filterManager,
    IBlockFinder blockFinder,
    IBlockTree blockTree,
    IReceiptFinder receiptFinder,
    IStateReader stateReader,
    ITxPool txPool,
    ITxSender txSender,
    IWallet wallet,
    ILogManager logManager,
    ISpecProvider specProvider,
    IGasPriceOracle gasPriceOracle,
    IEthSyncingInfo ethSyncingInfo,
    IFeeHistoryOracle feeHistoryOracle,
    IProtocolsManager protocolsManager,
    IForkInfo forkInfo,
    ulong? secondsPerSlot,
    IJsonRpcClient? sequencerRpcClient,
    IEthereumEcdsa ecdsa,
    ITxSealer sealer,
    IOptimismSpecHelper opSpecHelper,
    HeadBlockSignal headBlockSignal,
    IEthCapabilitiesProvider capabilitiesProvider,
    IBlockForRpcFactory blockForRpcFactory,
    ForwardedNonceTracker nonceTracker)
    : EthRpcModule(rpcConfig,
        blockchainBridge,
        filterStore,
        filterManager,
        blockFinder,
        blockTree,
        receiptFinder,
        stateReader,
        txPool,
        txSender,
        wallet,
        logManager,
        specProvider,
        gasPriceOracle,
        ethSyncingInfo,
        feeHistoryOracle,
        protocolsManager,
        forkInfo,
        secondsPerSlot,
        headBlockSignal,
        capabilitiesProvider,
        blockForRpcFactory), IOptimismEthRpcModule
{
    internal ForwardedNonceTracker NonceTracker => nonceTracker;

    /// <remarks>
    /// Every OP block has zero excess blob gas (see <see cref="OptimismHeaderValidator"/>), and after Jovian
    /// <see cref="BlockHeader.BlobGasUsed"/> holds the DA footprint rather than blob gas.
    /// </remarks>
    protected override ulong? GetNextExcessBlobGas(BlockHeader head, IReleaseSpec spec) => 0;

    public override ResultWrapper<IEnumerable<ReceiptForRpc>?> eth_getBlockReceipts(BlockParameter blockParameter)
    {
        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter);
        if (searchResult.IsError)
        {
            return GetBlockSearchErrorResult<IEnumerable<ReceiptForRpc>?>(searchResult);
        }

        Block? block = searchResult.Object!;
        Transaction[] transactions = block.Transactions;
        TxReceipt[] receipts = _receiptFinder.Get(block);
        if (receipts.Length != transactions.Length)
        {
            return GetMissingReceiptsResult(_blockFinder, block);
        }

        IReleaseSpec spec = _specProvider.GetSpec(block.Header);

        L1BlockGasInfo l1BlockGasInfo = new(block, opSpecHelper);
        UInt256? feePerBlobGas = null;

        // EIP-8116: logIndex counts within the receipt.
        ReceiptsForRpc<OptimismReceiptForRpc> result = new(receipts, transactions, spec.IsEip8116Enabled, (target, receipt, tx, logIndexStart) =>
            target.Populate(
                tx.Hash!,
                receipt,
                block.Timestamp,
                tx.GetGasInfo(spec, block.Header, ref feePerBlobGas),
                receipt is OptimismTxReceipt ? l1BlockGasInfo.GetTxGasInfo(tx) : null,
                logIndexStart));

        return ResultWrapper<IEnumerable<ReceiptForRpc>?>.Success(result);
    }

    public override async Task<ResultWrapper<Hash256>> eth_sendTransaction(SignableTransactionForRpc rpcTx) =>
        ReportUnknownAccountFirst(rpcTx, await SignAndForwardTransaction(rpcTx));

    private async Task<ResultWrapper<Hash256>> SignAndForwardTransaction(SignableTransactionForRpc rpcTx)
    {
        if (await CheckAndFillSendTransaction(rpcTx) is { } sendError)
            return sendError;

        if (rpcTx is not LegacyTransactionForRpc { From: { } from } legacy)
            return (await SignAndSend(rpcTx)).Result;

        // Sends from one account run one at a time: the next fills its nonce after this one is in the pool or with the sequencer.
        using IDisposable senderLock = await nonceTracker.LockSenderAsync(from);

        // A node that forwards to the sequencer has no pool (NullTxPool), so the tracker stands in for it.
        ulong? nextNonce = sequencerRpcClient is null ? null : GetNextForwardedNonce(from, legacy.Nonce is not null);
        ulong nonce = legacy.Nonce ??= nextNonce ?? _txPool.GetLatestPendingNonce(from);

        (ResultWrapper<Hash256> result, bool signedByNode) = await SignAndSend(rpcTx);
        // Only a transaction this node signed is counted: a request that brings its own signature keeps it, so its from need
        // not be the account that signed it. Nor is a nonce other than the one the tracker gave: a replacement below it, or a
        // nonce past a gap, which waits at the sequencer.
        if (signedByNode && nonce == nextNonce && result.Result.ResultType == ResultType.Success)
            nonceTracker.OnForwarded(from, nonce);

        return result;
    }

    private ulong? GetNextForwardedNonce(Address from, bool hasNonce)
    {
        try
        {
            return nonceTracker.GetNextNonce(from);
        }
        // The next nonce is read only to count the forward. A request that has its nonce does not need it, so it is forwarded
        // uncounted whatever stops the read: missing or corrupt state, a flat snapshot that cannot be gathered, a closing store.
        catch (Exception e) when (hasNonce)
        {
            if (_logger.IsDebug) _logger.Debug($"Forwarding a transaction of {from} uncounted, as its next nonce cannot be read: {e.Message}");
            return null;
        }
    }

    private async Task<(ResultWrapper<Hash256> Result, bool SignedByNode)> SignAndSend(SignableTransactionForRpc rpcTx)
    {
        Result<Transaction> txResult = rpcTx.ToValidatedTransaction();
        if (!txResult.Success(out Transaction? tx, out string? error))
        {
            return (ResultWrapper<Hash256>.Fail(error, ErrorCodes.InvalidInput), false);
        }

        tx.ChainId = _blockchainBridge.GetChainId();
        if (tx.SenderAddress is null)
        {
            if (!ecdsa.TryRecoverAddress(tx, out Address? senderAddress))
            {
                return (ResultWrapper<Hash256>.Fail(TxPoolErrorMessages.FailedToRecoverSender, ErrorCodes.TransactionRejected), false);
            }

            tx.SenderAddress = senderAddress;
        }

        // The sealer keeps a signature the request brought; it signs with the wallet only a transaction without one.
        bool unsigned = tx.Signature is null;
        if (!sealer.TrySeal(tx, TxHandlingOptions.None))
            return (ResultWrapper<Hash256>.Fail("authentication needed: password or unlock", ErrorCodes.AccountLocked), false);

        bool signedByNode = unsigned && tx.Signature is not null;
        return (await eth_sendRawTransaction(Rlp.Encode(tx, RlpBehaviors.SkipTypedWrapping)), signedByNode);
    }

    public override async Task<ResultWrapper<Hash256>> eth_sendRawTransaction(byte[] transaction)
    {
        if (sequencerRpcClient is null)
        {
            return await base.eth_sendRawTransaction(transaction);
        }

        // Like op-geth, reject bytes that are not a transaction here instead of waiting on the sequencer for the answer.
        if (DecodeRawTransaction(transaction) is null)
        {
            return InvalidRawTransaction();
        }

        string? response = await sequencerRpcClient.Post(nameof(eth_sendRawTransaction), transaction);
        JsonRpcResponse<Hash256>? forwarded = null;
        if (!string.IsNullOrWhiteSpace(response))
        {
            try
            {
                forwarded = TypeInfoJsonSerializer.Deserialize<JsonRpcResponse<Hash256>>(response, EthereumJsonSerializer.JsonOptions);
            }
            catch (JsonException e)
            {
                if (_logger.IsWarn) _logger.Warn($"Sequencer returned a non-JSON-RPC response to eth_sendRawTransaction: {e.Message}");
            }
        }

        // Relay the sequencer's rejection (nonce too low, underpriced, ...) so wallets can act on it. It keeps its WARN:
        // a sequencer also answers -32000 for its own failures, so the code does not tell them apart from rejections.
        if (forwarded?.Error is { } error)
        {
            return ResultWrapper<Hash256>.Fail(error.Message ?? "Sequencer rejected the transaction", error.Code);
        }

        return forwarded?.Result is { } result ? ResultWrapper<Hash256>.Success(result) : ResultWrapper<Hash256>.Fail("Failed to forward transaction");
    }

    /// <inheritdoc/>
    /// <remarks>
    /// A node that forwards to the sequencer has no pool (<c>NullTxPool</c>), whose pending nonce is always 0. On such
    /// a node the pending nonce is the head nonce raised past the forwards of <c>eth_sendTransaction</c> that the
    /// sequencer accepted and the head does not include yet; a send still at the sequencer counts once answered.
    /// </remarks>
    public override ResultWrapper<UInt256> eth_getTransactionCount(Address address, BlockParameter? blockParameter) =>
        sequencerRpcClient is not null && blockParameter == BlockParameter.Pending
            ? ResultWrapper<UInt256>.Success(nonceTracker.GetPendingNonce(address))
            : base.eth_getTransactionCount(address, blockParameter);

    /// <inheritdoc/>
    /// <remarks>
    /// The base fill keeps an explicit nonce and takes a missing one from the pool, which a node that forwards to the
    /// sequencer does not have. Such a node fills a missing nonce with the pending nonce of <c>from</c>, reading a
    /// missing <c>from</c> as the zero address, as the base fill does.
    /// </remarks>
    public override async Task<ResultWrapper<FillTransactionResult>> eth_fillTransaction(SignableTransactionForRpc rpcTx)
    {
        if (sequencerRpcClient is not null && rpcTx is LegacyTransactionForRpc { Nonce: null } legacy)
            legacy.Nonce = nonceTracker.GetPendingNonce(legacy.From ?? Address.Zero);

        return await base.eth_fillTransaction(rpcTx);
    }

    public override ResultWrapper<ReceiptForRpc?> eth_getTransactionReceipt(Hash256 txHash)
    {
        (TxReceipt? receipt, ulong blockTimestamp, TxGasInfo? gasInfo, int logIndexStart) = _blockchainBridge.GetTxReceiptInfo(txHash);
        if (receipt is null || gasInfo is null)
        {
            return GetMissingTransactionReceiptResult(txHash);
        }

        SearchResult<Block> foundBlock = _blockFinder.SearchForBlock(new(receipt.BlockHash!));
        if (foundBlock.Object is null)
        {
            return GetMissingTransactionReceiptResult(txHash);
        }

        Block block = foundBlock.Object;
        L1BlockGasInfo l1GasInfo = new(block, opSpecHelper);
        OptimismReceiptForRpc result =
            receipt is OptimismTxReceipt optimismTxReceipt
                ? new OptimismReceiptForRpc(
                        txHash,
                        optimismTxReceipt,
                        blockTimestamp,
                        gasInfo.Value,
                        l1GasInfo.GetTxGasInfo(block.Transactions.First(tx => tx.Hash == txHash)),
                        logIndexStart)
                : new OptimismReceiptForRpc(
                        txHash,
                        receipt,
                        blockTimestamp,
                        gasInfo.Value,
                        logIndexStart);
        return ResultWrapper<ReceiptForRpc?>.Success(result);
    }

    public override ResultWrapper<TransactionForRpc?> eth_getTransactionByHash(Hash256 transactionHash)
    {
        if (!_blockchainBridge.TryGetTransaction(transactionHash, out TransactionLookupResult? transactionResult, checkTxnPool: true))
        {
            return ResultWrapper<TransactionForRpc?>.Success(null);
        }

        TransactionLookupResult result = transactionResult!.Value;
        Transaction transaction = result.Transaction!;

        RecoverTxSenderIfNeeded(transaction);
        TransactionForRpcContext extraData = result.ExtraData;
        TransactionForRpc transactionModel = TransactionForRpc.FromTransaction(
            transaction: transaction,
            extraData: extraData);
        if (transactionModel is DepositTransactionForRpc depositTx)
        {
            depositTx.DepositReceiptVersion = (extraData.Receipt as OptimismTxReceipt)?.DepositReceiptVersion;
        }
        if (_logger.IsTrace) _logger.Trace($"eth_getTransactionByHash request {transactionHash}, result: {transactionModel.Hash}");
        return ResultWrapper<TransactionForRpc?>.Success(transactionModel);
    }

    protected override ResultWrapper<TransactionForRpc?> GetTransactionByBlockAndIndex(BlockParameter blockParameter, UInt256 positionIndex)
    {
        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter);
        if (searchResult.IsError || searchResult.Object is null)
        {
            return GetFailureResult<TransactionForRpc?, Block>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedBodiesYet());
        }

        Block block = searchResult.Object;
        if (positionIndex >= block!.Transactions.Length)
        {
            return ResultWrapper<TransactionForRpc?>.Success(null);
        }

        Transaction transaction = block.Transactions[(int)positionIndex];
        TxReceipt? receipt = TryGetMatchingReceipt(_receiptFinder.Get(block), transaction, (int)positionIndex);
        transaction.SenderAddress ??= receipt?.Sender;
        RecoverTxSenderIfNeeded(transaction);

        TransactionForRpc transactionModel = TransactionForRpc.FromTransaction(
            transaction,
            new(
                chainId: _specProvider.ChainId,
                blockHash: block.Hash!,
                blockNumber: block.Number,
                txIndex: (int)positionIndex,
                blockTimestamp: block.Timestamp,
                baseFee: block.BaseFeePerGas,
                spec: _specProvider.GetSpec(block.Header),
                receipt: receipt));
        if (transactionModel is DepositTransactionForRpc depositTx)
        {
            depositTx.DepositReceiptVersion = (receipt as OptimismTxReceipt)?.DepositReceiptVersion;
        }

        return ResultWrapper<TransactionForRpc?>.Success(transactionModel);
    }

    protected override ResultWrapper<BlockForRpc?> GetBlock(BlockParameter blockParameter, bool returnFullTransactionObjects)
    {
        SearchResult<Block> searchResult = _blockFinder.SearchForBlock(blockParameter, true);
        if (searchResult.IsError)
        {
            return GetFailureResult<BlockForRpc?, Block>(searchResult, _ethSyncingInfo.SyncMode.HaveNotSyncedBodiesYet());
        }

        Block? block = searchResult.Object;

        if (block is null)
        {
            return ResultWrapper<BlockForRpc?>.Success(null);
        }

        BlockForRpc result = _blockForRpcFactory.Create(block, includeFullTransactionData: false, _specProvider, skipTxs: returnFullTransactionObjects);

        if (returnFullTransactionObjects)
        {
            if (block.Transactions.Length == 0)
            {
                result.Transactions = Array.Empty<TransactionForRpc>();
            }
            else
            {
                _blockchainBridge.RecoverTxSenders(block);
                TxReceipt[] receipts = _receiptFinder.Get(block);
                Transaction[] transactions = block.Transactions;
                TransactionForRpc[] txs = new TransactionForRpc[transactions.Length];
                IReleaseSpec spec = _specProvider.GetSpec(block.Header);
                for (int i = 0; i < txs.Length; i++)
                {
                    Transaction tx = transactions[i];
                    TxReceipt? receipt = TryGetMatchingReceipt(receipts, tx, i);
                    TransactionForRpc rpcTx = TransactionForRpc.FromTransaction(
                        tx,
                        new(
                            chainId: _specProvider.ChainId,
                            blockHash: block.Hash!,
                            blockNumber: block.Number,
                            txIndex: i,
                            blockTimestamp: block.Timestamp,
                            baseFee: block.BaseFeePerGas,
                            spec: spec,
                            receipt: receipt));

                    if (rpcTx is DepositTransactionForRpc depositTx)
                    {
                        depositTx.DepositReceiptVersion = (receipt as OptimismTxReceipt)?.DepositReceiptVersion;
                    }

                    txs[i] = rpcTx;
                }

                result.Transactions = txs;
            }
        }

        return ResultWrapper<BlockForRpc?>.Success(result);
    }

    private static TxReceipt? TryGetMatchingReceipt(TxReceipt[] receipts, Transaction tx, int txIndex)
    {
        TxReceipt? indexedReceipt = txIndex < receipts.Length ? receipts[txIndex] : null;
        if (indexedReceipt?.TxHash == tx.Hash)
        {
            return indexedReceipt;
        }

        if (tx.Hash is not Hash256 txHash)
        {
            return null;
        }

        for (int i = 0; i < receipts.Length; i++)
        {
            TxReceipt receipt = receipts[i];
            if (receipt.TxHash == txHash)
            {
                return receipt;
            }
        }

        return null;
    }
}
