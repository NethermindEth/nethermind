// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus;
using Nethermind.Consensus.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.JsonRpc.Data;
using Nethermind.Serialization.Json;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Serialization.Rlp;
using Nethermind.State.OverridableEnv;
using Nethermind.State.Proofs;
using Nethermind.Trie;
using Autofac.Features.AttributeFilters;

namespace Nethermind.JsonRpc.Modules.Proof
{
    /// <summary>
    /// <inheritdoc cref="IProofRpcModule"/>
    /// </summary>
    public class ProofRpcModule(
        IOverridableEnv<ITracer> tracerEnv,
        IBlockchainBridge blockchainBridge,
        IBlockFinder blockFinder,
        [KeyFilter(IReceiptFinder.RegenerableKey)] IReceiptFinder receiptFinder,
        ISpecProvider specProvider,
        IPoSSwitcher poSSwitcher,
        IJsonRpcConfig jsonRpcConfig)
        : IProofRpcModule
    {
        // Registry-resolved so AuRa chains encode headers with step + signature (see AuRaHeaderModule).
        private readonly IRlpDecoder<BlockHeader> _headerDecoder = Rlp.GetDecoderOrThrow<BlockHeader>();
        private readonly IRlpDecoder<TxReceipt> _receiptTrieDecoder = Rlp.GetDecoderOrThrow<TxReceipt>(RlpDecoderKey.Trie);
        private static ReceiptMessageDecoder SkipStateReceiptDecoder => field ??= new(skipStateAndStatus: true);
        private readonly WitnessCall _witnessCall = new(blockFinder, blockchainBridge, specProvider, poSSwitcher, jsonRpcConfig);

        public ResultWrapper<CallResultWithProof> proof_call(TransactionForRpc tx, BlockParameter blockParameter, CancellationToken cancellationToken = default) =>
            _witnessCall.Execute(tx, blockParameter, cancellationToken);

        public ResultWrapper<TransactionForRpcWithProof?> proof_getTransactionByHash(Hash256 txHash, bool includeHeader)
        {
            if (!TryResolveTransaction(txHash, out ResolvedTransaction resolved, out SearchResult<Block> failure))
            {
                return failure.IsError ? ResultWrapper<TransactionForRpcWithProof?>.Fail(failure) : ResultWrapper<TransactionForRpcWithProof?>.Success(null);
            }

            (Block block, int txIndex) = resolved;
            Transaction[] txs = block.Transactions;
            Transaction transaction = txs[txIndex];
            // The block's transaction may not carry its sender, so it is recovered here, as eth_getTransactionByHash does.
            transaction.SenderAddress ??= blockchainBridge.RecoverTxSender(transaction);

            IReleaseSpec spec = specProvider.GetSpec(block.Header);
            TransactionForRpcWithProof txWithProof = new();
            TransactionForRpcContext extraData = new(
                chainId: specProvider.ChainId,
                blockHash: block.Hash!,
                blockNumber: block.Number,
                txIndex: txIndex,
                blockTimestamp: block.Timestamp,
                baseFee: block.BaseFeePerGas,
                spec: spec,
                excessBlobGas: block.Header.ExcessBlobGas);
            txWithProof.Transaction = TransactionForRpc.FromTransaction(transaction, extraData);
            txWithProof.TxProof = BuildTxProofs(txs, txIndex);
            if (includeHeader)
            {
                txWithProof.BlockHeader = _headerDecoder.Encode(block.Header);
            }

            return ResultWrapper<TransactionForRpcWithProof?>.Success(txWithProof);
        }

        public ResultWrapper<ReceiptWithProof?> proof_getTransactionReceipt(Hash256 txHash, bool includeHeader)
        {
            if (!TryResolveTransaction(txHash, out ResolvedTransaction resolved, out SearchResult<Block> failure))
            {
                return failure.IsError ? ResultWrapper<ReceiptWithProof?>.Fail(failure) : ResultWrapper<ReceiptWithProof?>.Success(null);
            }

            (Block block, int txIndex) = resolved;
            TxReceipt[] storedReceipts = receiptFinder.Get(block);
            TxReceipt? storedReceipt = (uint)txIndex < (uint)storedReceipts.Length && storedReceipts[txIndex]?.TxHash == txHash
                ? storedReceipts[txIndex]
                : storedReceipts.ForTransaction(txHash);
            if (storedReceipt is null)
            {
                // Only a stored receipt set gets here: with receipt regeneration on, the read above has already served the
                // receipt, or failed with 4444, for a block whose receipts are not stored.
                return blockFinder.IsTransactionPruned(block, storedReceipts)
                    ? ResultWrapper<ReceiptWithProof?>.Fail(ErrorMessages.PrunedHistoryUnavailable, ErrorCodes.PrunedHistoryUnavailable)
                    : ResultWrapper<ReceiptWithProof?>.Success(null);
            }

            Transaction[] txs = block.Transactions;
            IReleaseSpec spec = specProvider.GetSpec(block.Header);

            TxReceipt[] verifiedReceipts;
            if (TryBuildReceiptProofs(spec, block.Header, txs, storedReceipts, txIndex, out byte[][]? receiptProof))
            {
                verifiedReceipts = storedReceipts;
            }
            else
            {
                // Without the parent's state the retrace fails on its first transaction with a misleading execution error.
                if (!tracerEnv.TryBuildAndOverrideAtTarget(block.Header, null, null, out Scope<ITracer>? scope))
                {
                    return ResultWrapper<ReceiptWithProof?>.Fail(
                        $"No state available to re-execute block {block.Header.ToString(BlockHeader.Format.Short)} for a receipt proof",
                        ErrorCodes.ResourceUnavailable);
                }

                TxReceipt[] tracedReceipts;
                using (scope)
                {
                    tracedReceipts = scope.Component.TraceReceipts(block);
                }

                // Backstop: a retrace that does not reproduce the block's receipts root would yield a proof of the wrong trie.
                if (!TryBuildReceiptProofs(spec, block.Header, txs, tracedReceipts, txIndex, out receiptProof))
                {
                    return ResultWrapper<ReceiptWithProof?>.Fail(
                        $"Unable to re-execute block {block.Header.ToString(BlockHeader.Format.Short)} for a receipt proof",
                        ErrorCodes.ResourceUnavailable);
                }

                verifiedReceipts = tracedReceipts;
            }

            ReceiptWithProof receiptWithProof = new();
            int logIndexStart = spec.IsEip8116Enabled ? 0 : GetLogIndexStart(verifiedReceipts, txIndex);

            TxReceipt provenReceipt = BuildProvenReceipt(spec, block, txs[txIndex], txHash, verifiedReceipts, txIndex);
            receiptWithProof.Receipt = new ReceiptForRpc(
                txHash,
                provenReceipt,
                block.Timestamp,
                txs[txIndex].GetGasInfo(spec, block.Header),
                logIndexStart);
            receiptWithProof.ReceiptProof = receiptProof;
            receiptWithProof.TxProof = BuildTxProofs(txs, txIndex);

            if (includeHeader)
            {
                receiptWithProof.BlockHeader = _headerDecoder.Encode(block.Header);
            }

            return ResultWrapper<ReceiptWithProof?>.Success(receiptWithProof);
        }

        public ResultWrapper<AccountProofWithMeta> proof_getProofWithMeta(Address accountAddress, StorageKeys storageKeys, BlockParameter? blockParameter, CancellationToken cancellationToken = default)
        {
            if (storageKeys.Count > EthRpcModule.GetProofStorageKeyLimit)
            {
                return ResultWrapper<AccountProofWithMeta>.Fail(
                    $"storageKeys: {storageKeys.Count} is over the query limit {EthRpcModule.GetProofStorageKeyLimit}.",
                    ErrorCodes.InvalidParams);
            }

            SearchResult<BlockHeader> searchResult = blockFinder.SearchForHeader(blockParameter);
            if (searchResult.IsError)
            {
                return ResultWrapper<AccountProofWithMeta>.Fail(searchResult);
            }

            BlockHeader header = searchResult.Object!;

            if (!blockchainBridge.HasStateForBlock(header!))
            {
                return ResultWrapper<AccountProofWithMeta>.Fail(
                    $"No state available for block {header!.ToString(BlockHeader.Format.Short)}",
                    ErrorCodes.ResourceUnavailable);
            }

            AccountProofCollector accountProofCollector = new(accountAddress, storageKeys, cancellationToken);
            VisitingStats diagnostics = new();
            blockchainBridge.RunTreeVisitor(accountProofCollector, header!, diagnostics: diagnostics);

            return ResultWrapper<AccountProofWithMeta>.Success(new AccountProofWithMeta
            {
                Proof = EthRpcModule.EchoStorageKeys(accountProofCollector.BuildResult(), storageKeys),
                Meta = new ProofMeta
                {
                    NodeLookups = diagnostics.NodeLookups,
                    CacheHits = diagnostics.CacheHits,
                    MaxDepth = diagnostics.MaxDepth,
                },
            });
        }

        private readonly record struct ResolvedTransaction(Block Block, int TxIndex);

        /// <remarks>
        /// <paramref name="failure"/> is populated only for a search error the caller must surface, and left default
        /// when the caller should return a null result instead.
        /// </remarks>
        private bool TryResolveTransaction(Hash256 txHash, out ResolvedTransaction resolved, out SearchResult<Block> failure)
        {
            resolved = default;
            failure = default;

            // A tx hash with no stored block never made it into the chain — mirrors the eth_ equivalents' null-on-miss result.
            Hash256? blockHash = receiptFinder.FindBlockHash(txHash);
            if (blockHash is null) return false;

            SearchResult<Block> searchResult = blockFinder.SearchForBlock(new BlockParameter(blockHash));
            if (searchResult.IsError)
            {
                // Unknown blocks yield null and mirror eth_; other search failures (e.g. pruned history) keep their error.
                // Exact only if requireCanonical is false; InvalidInput reuses -32000 — canonical lookups must compare the message.
                failure = searchResult.ErrorCode == ErrorCodes.ResourceNotFound ? default : searchResult;
                return false;
            }

            Block block = searchResult.Object!;
            int txIndex = block.GetTransactionIndex(txHash.ValueHash256);
            if (txIndex < 0)
            {
                // The resolved block may not contain this transaction — e.g. a reorg re-resolved the stored block
                // number to a different canonical block. Not an error, mirrors eth_.
                return false;
            }

            resolved = new ResolvedTransaction(block, txIndex);
            return true;
        }

        /// <summary>
        /// Counts the logs emitted ahead of <paramref name="txIndex"/> in a block-aligned receipt array verified
        /// against <see cref="BlockHeader.ReceiptsRoot"/>.
        /// </summary>
        private static int GetLogIndexStart(TxReceipt[] receipts, int txIndex)
        {
            int count = 0;
            for (int i = 0; i < txIndex; i++)
            {
                if (receipts[i]?.Logs is { } logs)
                {
                    count += logs.Length;
                }
            }

            return count;
        }

        private TxReceipt BuildProvenReceipt(
            IReleaseSpec spec,
            Block block,
            Transaction transaction,
            Hash256 txHash,
            TxReceipt[] receipts,
            int txIndex)
        {
            TxReceipt provenReceipt = new(receipts[txIndex])
            {
                TxHash = txHash,
                Index = txIndex,
                BlockHash = block.Hash,
                BlockNumber = block.Number
            };

            provenReceipt.Sender ??= transaction.SenderAddress ?? blockchainBridge.RecoverTxSender(transaction);
            if (provenReceipt.Recipient is null && !transaction.IsContractCreation)
            {
                provenReceipt.Recipient = transaction.To;
            }

            if (provenReceipt.ContractAddress is null && transaction.CreatesTopLevelContract && provenReceipt.Sender is not null)
            {
                provenReceipt.ContractAddress = ContractAddress.From(provenReceipt.Sender, transaction.Nonce);
            }

            ulong gasUsedBefore = txIndex > 0 && !spec.IsEip8116Enabled ? receipts[txIndex - 1].GasUsedTotal : 0;
            if (provenReceipt.GasUsed == 0 && provenReceipt.GasUsedTotal >= gasUsedBefore)
            {
                provenReceipt.GasUsed = provenReceipt.GasUsedTotal - gasUsedBefore;
            }

            return provenReceipt;
        }

        private bool TryBuildReceiptProofs(
            IReleaseSpec spec,
            BlockHeader header,
            Transaction[] txs,
            TxReceipt[] receipts,
            int txIndex,
            [NotNullWhen(true)] out byte[][]? receiptProof)
        {
            if (receipts.Length != txs.Length || !CanEncodeReceiptsForTrie(txs, receipts))
            {
                receiptProof = null;
                return false;
            }

            byte[][] candidate = ReceiptTrie.CalculateReceiptProofs(spec, receipts, txIndex, _receiptTrieDecoder, out Hash256 root);
            if (root != header.ReceiptsRoot && !spec.ValidateReceipts)
            {
                // Matches ReceiptsRootCalculator: pre-validateReceiptsTransition blocks may omit state root and status.
                candidate = ReceiptTrie.CalculateReceiptProofs(spec, receipts, txIndex, SkipStateReceiptDecoder, out root);
            }

            if (root != header.ReceiptsRoot)
            {
                receiptProof = null;
                return false;
            }

            receiptProof = candidate;
            return true;
        }

        private static bool CanEncodeReceiptsForTrie(Transaction[] txs, TxReceipt[] receipts)
        {
            for (int i = 0; i < receipts.Length; i++)
            {
                TxReceipt? receipt = receipts[i];
                if (receipt?.Logs is null) return false;
                if (receipt.TxHash is not null && receipt.TxHash != txs[i].Hash) return false;
                if (receipt.TxType == TxType.FrameTx && !CanEncodeFrameReceipt(receipt)) return false;
            }

            return true;
        }

        private static bool CanEncodeFrameReceipt(TxReceipt receipt)
        {
            if (receipt.Payer is null || receipt.FrameReceipts is not { Length: > 0 and <= Eip8141Constants.MaxFrames } frames)
            {
                return false;
            }

            int logsLimit = RlpLimit.ReceiptLogs.Limit;
            int totalLogs = 0;
            for (int i = 0; i < frames.Length; i++)
            {
                TxFrameReceipt? frame = frames[i];
                if (frame?.Logs is null ||
                    frame.Status is not (TxFrameReceipt.StatusFailure or TxFrameReceipt.StatusSuccess or TxFrameReceipt.StatusSkipped))
                {
                    return false;
                }

                totalLogs += frame.Logs.Length;
                if (totalLogs > logsLimit)
                {
                    return false;
                }
            }

            return true;
        }

        private static byte[][] BuildTxProofs(Transaction[] txs, int index) => TxTrie.CalculateProof(txs, index);
    }
}
