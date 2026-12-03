// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;
using Metrics = Nethermind.Blockchain.Metrics;

namespace Nethermind.Consensus.ProofAggregation;

/// <summary>Strips the aggregatable leanSPHINCS proofs of a block being produced and proves their claims with an EIP-8288
/// dependency proof under <see cref="DependencyProofAggregation.BuilderOnly"/>.</summary>
/// <remarks>
/// Runs on <see cref="IBlockProcessor.TransactionsExecuted"/>, after the transactions have executed with their proofs and
/// before finalization, so the header covers the stripped transactions and the proof. Stripping changes no execution: a
/// stripped frame keeps its claim and proof length, and is charged as before. A build under a deadline never waits for the
/// prover: it schedules the block's statement and strips only the claims of the largest statement proven so far,
/// keeping the rest inline. A build without a deadline proves in place. The proof is used only when it is smaller than the
/// proofs it strips: an aggregate outweighs a few signatures.
/// </remarks>
/// <param name="blockTransactionsExecutor">The scope's executor; only a production executor aggregates, and a scope that
/// registers none, such as one supplying its own block processor, never does.</param>
public sealed class AggregatingBlockProcessor(
    IBlockProcessor inner,
    DependencyProofCache proofCache,
    IBlocksConfig blocksConfig,
    ILogManager logManager,
    IBlockProcessor.IBlockTransactionsExecutor? blockTransactionsExecutor = null) : IBlockProcessor
{
    private readonly ILogger _logger = logManager.GetClassLogger<AggregatingBlockProcessor>();

    public event Action<Block>? TransactionsExecuted
    {
        add => inner.TransactionsExecuted += value;
        remove => inner.TransactionsExecuted -= value;
    }

    public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer,
        IReleaseSpec spec, CancellationToken token = default)
    {
        if (!spec.IsEip8288Enabled || blocksConfig.DependencyProofAggregation != DependencyProofAggregation.BuilderOnly
            || blockTransactionsExecutor is not BlockProcessor.IBlockProductionTransactionsExecutor)
        {
            return inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
        }

        void Aggregate(Block block) => TryAggregate(block, token);
        inner.TransactionsExecuted += Aggregate;
        try
        {
            return inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
        }
        finally
        {
            inner.TransactionsExecuted -= Aggregate;
        }
    }

    private void TryAggregate(Block block, CancellationToken token)
    {
        Transaction[] transactions = block.Transactions;
        List<AggregatedDependency> dependencies = AggregatedDependencyProof.Strippable(transactions, out List<ReadOnlyMemory<byte>> witnesses);
        if (dependencies.Count == 0) return;

        List<AggregatedDependency> canonical = Eip8288Dependencies.Canonicalize(dependencies);
        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(canonical);
        // Null when the proof covers every strippable claim.
        HashSet<AggregatedDependency>? covered = null;
        if (!proofCache.TryGetProof(depsHash, out byte[] proof))
        {
            AggregationInput input = Plan(dependencies, witnesses, canonical);
            if (token.CanBeCanceled)
            {
                proofCache.Schedule(canonical, depsHash, input);
                // Under steady load each build's statement is new, so the block strips what an earlier proven one covers.
                if (proofCache.LargestWithin(new HashSet<AggregatedDependency>(canonical)) is not { } statement)
                {
                    Interlocked.Increment(ref Metrics.LeanRawFallbacks);
                    return;
                }

                proof = statement.Proof;
                covered = [.. statement.Deps];
            }
            else
            {
                try
                {
                    proof = DependencyProofAggregator.Prove(input, proofCache, token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // The block is already valid with its proofs inline, so a prover failure costs only the aggregation.
                    if (_logger.IsWarn) _logger.Warn($"EIP-8288 aggregation of block {block.ToString(Block.Format.Short)} failed, keeping proofs inline: {exception.Message}");
                    Interlocked.Increment(ref Metrics.LeanRawFallbacks);
                    return;
                }

                proofCache.Remember(canonical, depsHash, proof);
            }
        }

        Transaction[] stripped = new Transaction[transactions.Length];
        long saved = 0;
        for (int i = 0; i < transactions.Length; i++)
        {
            stripped[i] = covered is null ? Eip8288Dependencies.Strip(transactions[i]) : AggregatedDependencyProof.StripCovered(transactions[i], covered);
            if (ReferenceEquals(stripped[i], transactions[i])) continue;

            stripped[i].Hash = transactions[i].Hash;
            saved += TxDecoder.Instance.GetLength(transactions[i], RlpBehaviors.None) - TxDecoder.Instance.GetLength(stripped[i], RlpBehaviors.None);
        }

        if (proof.Length >= saved)
        {
            Interlocked.Increment(ref Metrics.LeanRawFallbacks);
            return;
        }

        // The token is the improvement deadline, a soft stop: the block stays valid with its proofs inline.
        if (token.IsCancellationRequested) return;
        stripped.CopyTo(transactions);
        AggregatedDependencyProof.MarkProven(block);
        block.Header.TxRoot = TxTrie.CalculateRoot(transactions);
        block.DependencyProof = proof;
        block.Header.DependencyProofHash = Keccak.Compute(proof);
        block.Header.BlockDepsHash = AggregatedDependencyProof.DepsHash(transactions);
        Interlocked.Increment(ref Metrics.LeanAggregatedBlocks);
        if (_logger.IsDebug) _logger.Debug($"Stripped {covered?.Count ?? dependencies.Count} leanSPHINCS proofs of block {block.ToString(Block.Format.Short)}, saving {saved} bytes for a {proof.Length}-byte proof");
    }

    /// <summary>Folds every witness, or extends the proven statement sharing the most dependencies, whichever is estimated cheaper.</summary>
    private AggregationInput Plan(List<AggregatedDependency> deps, List<ReadOnlyMemory<byte>> witnesses, List<AggregatedDependency> required)
    {
        AggregationInput best = DependencyProofAggregator.Combine(deps, witnesses, required);
        if (proofCache.BestOverlap(new HashSet<AggregatedDependency>(required)) is { } parent)
        {
            AggregationInput extended = DependencyProofAggregator.Combine(deps, witnesses, required, new RecursiveProofInput(parent.Deps, parent.Proof));
            if (DependencyProofAggregator.EstimatedCost(extended) < DependencyProofAggregator.EstimatedCost(best)) best = extended;
        }

        return best;
    }
}
