// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Posting;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;

namespace Nethermind.Eez.Sequencer;

/// <summary>
/// Produces the blocks of an L1 slot that hold pool transactions, the Live and Future blocks, with the header derivation
/// rebuilds: every field <see cref="IDerivedHeaderRules"/> decides, an empty extra data and the configured beneficiary, both of which the
/// batch's DA carries. The pool's own rules keep system and blob transactions out, and the production executor
/// leaves out a transaction that does not execute instead of failing the block. The block's transactions stay within
/// the DA budget per block, so no calldata a user sends can grow a slot past what one batch settles.
/// </summary>
public sealed class LiveBlockProducer(
    IBlockProducerEnvFactory envFactory,
    IDerivedHeaderRules headerRules,
    Address beneficiary,
    int daBytesPerBlock,
    Func<MempoolTransaction, bool>? canInclude = null) : ILiveBlockSource
{
    private readonly IBlockProducerEnv _env = envFactory.CreatePersistent();

    /// <returns>The processed block on <paramref name="parent"/>, not yet inserted, or <see langword="null"/> when processing fails.</returns>
    public Block? Produce(BlockHeader parent, CancellationToken token)
    {
        (BlockHeader header, IReleaseSpec spec) = headerRules.Build(parent, beneficiary, [], Keccak.Zero);
        Withdrawal[]? withdrawals = headerRules.Withdrawals(spec);
        header.WithdrawalsRoot = withdrawals is null ? null : WithdrawalTrie.CalculateRoot(withdrawals);
        IEnumerable<MempoolTransaction> pool = _env.TxSource.GetTransactions(parent, header, header.GasLimit, null, filterSource: true);
        BlockToProduce block = new(header, WithinDa(pool, daBytesPerBlock, canInclude), [], withdrawals);
        return _env.ChainProcessor.Process(block, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, token);
    }

    Task<Block?> ILiveBlockSource.Produce(BlockHeader parent, BlockAsk ask, CancellationToken token) => Task.FromResult(Produce(parent, token));

    /// <summary>The transactions, in order, that fit <paramref name="budget"/> bytes of DA; a larger one is skipped for smaller ones after it.</summary>
    private static IEnumerable<MempoolTransaction> WithinDa(IEnumerable<MempoolTransaction> transactions, int budget, Func<MempoolTransaction, bool>? canInclude)
    {
        long left = budget;
        foreach (MempoolTransaction transaction in transactions)
        {
            if (canInclude is not null && !canInclude(transaction)) continue;
            int size = TxDecoder.Instance.GetLength(transaction.Transaction, RlpBehaviors.SkipTypedWrapping) + PostBatchGas.DaTransactionOverhead;
            if (size <= left)
            {
                left -= size;
                yield return transaction;
            }
        }
    }
}
