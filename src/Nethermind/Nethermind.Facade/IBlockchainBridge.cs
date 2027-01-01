// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Find;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Evm.Tracing;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Facade.Find;
using Nethermind.Facade.Simulate;
using Nethermind.Int256;
using Nethermind.Trie;
using Block = Nethermind.Core.Block;

namespace Nethermind.Facade
{
    public interface IBlockchainBridge : ILogFinder, ISimulateBridge
    {
        Block? HeadBlock { get; }
        void RecoverTxSenders(Block block);
        Address? RecoverTxSender(Transaction tx);

        /// <summary>Recovers the sender of <paramref name="tx"/>, or null when its signature recovers none.</summary>
        /// <param name="useSignatureChainId">Whether a legacy EIP-155 signature is recovered over the chain id it carries, as
        /// block processing does where the spec does not validate chain ids.</param>
        Address? RecoverTxSender(Transaction tx, bool useSignatureChainId);
        TxReceipt? GetReceipt(Hash256 txHash);
        (TxReceipt? Receipt, ulong BlockTimestamp, TxGasInfo? GasInfo, int LogIndexStart, ulong? BlockTimestampMs) GetTxReceiptInfo(Hash256 txHash);
        bool TryGetTransaction(Hash256 txHash, [NotNullWhen(true)] out TransactionLookupResult? result, bool checkTxnPool = true);

        /// <summary>Gets the transaction at <paramref name="index"/> of a stored block, decoding no other transaction.</summary>
        /// <returns>False when the block body is not stored; true otherwise, with a null transaction for an index past the end.</returns>
        bool TryGetStoredTransaction(BlockHeader header, int index, out Transaction? transaction, out int transactionCount);

        CallOutput Call(BlockHeader header, Transaction tx, Dictionary<Address, AccountOverride>? stateOverride = null, UInt256? blobBaseFeeOverride = null, BlockOverride? blockOverride = null, bool noBaseFee = false, CancellationToken cancellationToken = default, FrameTransactionForRpc? frameRequest = null);

        /// <summary>Runs the calls of <paramref name="bundles"/> in order, each on the state the one before it left.</summary>
        /// <param name="header">The block whose context the calls run in, before the overrides of their bundle.</param>
        /// <param name="bundles">The calls, which are modified.</param>
        /// <param name="replayedBlock">The block of <paramref name="header"/> when the calls run before its transaction at
        /// <paramref name="transactionIndex"/>; null when they run on the state after the block.</param>
        /// <param name="transactionIndex">The number of transactions of <paramref name="replayedBlock"/> to replay first.</param>
        /// <param name="stateOverride">Account overrides applied before the first call.</param>
        /// <param name="gasBudget">The gas all the calls may spend together. A call that needs more than is left does not run and has an error output.</param>
        /// <param name="frameGasErrorMargin">The error margin, in basis points, of the estimate that fills omitted frame gas limits.</param>
        /// <param name="cancellationToken">Cancels the replay and the calls.</param>
        /// <returns>The output of each call, reverted and failed ones included, or the error of an invalid call.
        /// A reverted call is described by its error and carries no revert data.</returns>
        Result<CallOutput[][]> CallMany(BlockHeader header, IReadOnlyList<CallBundle> bundles, Block? replayedBlock, int transactionIndex,
            Dictionary<Address, AccountOverride>? stateOverride, ulong gasBudget, int frameGasErrorMargin, CancellationToken cancellationToken);

        CallOutput EstimateGas(BlockHeader header, Transaction tx, int errorMarginBasisPoints, Dictionary<Address, AccountOverride>? stateOverride = null, UInt256? blobBaseFeeOverride = null, BlockOverride? blockOverride = null, ulong gasCap = 0, bool noBaseFee = false, CancellationToken cancellationToken = default);

        /// <summary>Fills the omitted execution and state limits of a frame transaction's frames by replaying it.</summary>
        /// <remarks>Runs in <paramref name="header"/>'s state with the overrides applied. Every probe runs the whole
        /// transaction; the filled limits are verified by a final run at the transaction's requested fees.</remarks>
        /// <param name="header">The block to estimate in; it is copied, never modified.</param>
        /// <param name="tx">The frame transaction; its frames are copied, never modified.</param>
        /// <param name="fillExecution">Per frame, indexed like <c>tx.Frames</c> and of the same length: whether to fill that
        /// frame's execution limit. Where false, the frame's limit is kept.</param>
        /// <param name="fillState">Per frame, indexed like <c>tx.Frames</c> and of the same length: whether to fill that
        /// frame's state limit. Where false, the frame's limit is kept.</param>
        /// <param name="gasCap">The most the frame limits plus signature verification work may add up to in any run, and
        /// the most the filled transaction's total gas budget may be.</param>
        /// <param name="errorMargin">In basis points: each limit's search stops once its bounds are within this fraction of
        /// the upper bound, which it returns. 0 searches exactly; it must be below 10000.</param>
        /// <param name="maxFeeAt">For a call priced per gas, the <c>max_fee</c> its prices buy over a given <c>max_gas</c>,
        /// which each run is priced at over its own <c>max_gas</c>. Search runs raise the budget as needed to fund
        /// the search tip and cap it at <see cref="FrameTxValidation.MaxAllowedFee"/>;
        /// <see langword="null"/> keeps <paramref name="tx"/>'s <c>max_fee</c>.</param>
        /// <param name="stateOverride">Account overrides applied before the estimate.</param>
        /// <param name="blockOverride">Block overrides applied to <paramref name="header"/>'s copy.</param>
        /// <param name="cancellationToken">Cancels the estimate between and within runs.</param>
        /// <param name="executionReverted"><see langword="true"/> only when the estimate fails because a frame of an
        /// otherwise valid transaction reverted, rather than ran out of gas or the transaction was invalid.</param>
        /// <returns>The frames with every requested limit filled, or the failure.</returns>
        Result<TxFrame[]> EstimateFrameGas(BlockHeader header, Transaction tx, bool[] fillExecution, bool[] fillState, ulong gasCap, int errorMargin,
            Func<ulong, UInt256>? maxFeeAt, Dictionary<Address, AccountOverride>? stateOverride, BlockOverride? blockOverride, CancellationToken cancellationToken, out bool executionReverted);

        CallOutput CreateAccessList(BlockHeader header, Transaction tx, Dictionary<Address, AccountOverride>? stateOverride, bool optimize, UInt256? blobBaseFeeOverride = null, bool noBaseFee = false, CancellationToken cancellationToken = default, FrameTransactionForRpc? frameRequest = null);

        LogFilter GetFilter(BlockParameter fromBlock, BlockParameter toBlock, HashSet<AddressAsKey>? addresses = null, IEnumerable<Hash256[]?>? topics = null);
        IEnumerable<FilterLog> GetLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default);
        IEnumerable<FilterLog> GetLogs(BlockParameter fromBlock, BlockParameter toBlock, HashSet<AddressAsKey>? addresses = null, IEnumerable<Hash256[]?>? topics = null, CancellationToken cancellationToken = default);

        /// <inheritdoc cref="Nethermind.State.IStateReader.RunTreeVisitor{TCtx}"/>
        void RunTreeVisitor<TCtx>(ITreeVisitor<TCtx> treeVisitor, BlockHeader? baseBlock, VisitingStats? diagnostics = null) where TCtx : struct, INodeContext<TCtx>;

        Witness GenerateExecutionWitness(BlockHeader parent, Block block);
        Witness GenerateExecutionWitness(BlockHeader parent, Block block, IBlockTracer tracer);
        SingleCallWitnessResult GenerateExecutionWitness(BlockHeader header, Func<IAccountStateProvider, Transaction> prepareCall, CancellationToken cancellationToken = default);

        ReadOnlyBlockAccessList? GetBlockAccessList(ulong blockNumber, Hash256 blockHash);
        MemoryManager<byte>? GetBlockAccessListRlp(ulong blockNumber, Hash256 blockHash);
    }
}
