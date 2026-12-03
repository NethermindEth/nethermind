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
/// dependency proof under <see cref="DependencyProofAggregation.BuilderOnly"/> and <see cref="DependencyProofAggregation.Mempool"/>.</summary>
/// <remarks>
/// Runs on <see cref="IBlockProcessor.TransactionsExecuted"/>, after the transactions have executed with their proofs and
/// before finalization, so the header covers the stripped transactions and the proof. Stripping changes no execution: a
/// stripped frame keeps its claim and proof length, and is charged as before. A build under a deadline never waits for the
/// prover: it schedules the block's statement and strips only the claims of the largest statement proven so far,
/// keeping the rest inline. A build without a deadline proves in place. The proof is used only when it is smaller than the
/// proofs it strips: an aggregate outweighs a few signatures.
/// <para>A transaction known only from an EIP-8437 proof wrapper arrives stripped, with no proof to fall back on, so a block
/// holding one must carry the dependency proof. When that proof is not ready under a deadline, the build is marked so that
/// <see cref="AggregatedTxBlockProducerEnv"/> rebuilds it without such transactions.</para>
/// </remarks>
/// <param name="blockTransactionsExecutor">The scope's executor; only a production executor aggregates, and a scope that
/// registers none, such as one supplying its own block processor, never does.</param>
/// <param name="production">The production state shared with <see cref="AggregatedTxPicker"/> and <see cref="AggregatingBlockImprovementContextFactory"/>.</param>
public sealed class AggregatingBlockProcessor(
    IBlockProcessor inner,
    DependencyProofCache proofCache,
    IBlocksConfig blocksConfig,
    ILogManager logManager,
    IBlockProcessor.IBlockTransactionsExecutor? blockTransactionsExecutor = null,
    AggregatedTxProduction? production = null) : IBlockProcessor
{
    private readonly ILogger _logger = logManager.GetClassLogger<AggregatingBlockProcessor>();
    private readonly AggregatedTxProduction _production = production ?? new();

    public event Action<Block>? TransactionsExecuted
    {
        add => inner.TransactionsExecuted += value;
        remove => inner.TransactionsExecuted -= value;
    }

    public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer,
        IReleaseSpec spec, CancellationToken token = default)
    {
        if (!spec.IsEip8288Enabled || blocksConfig.DependencyProofAggregation is not (DependencyProofAggregation.BuilderOnly or DependencyProofAggregation.Mempool)
            || blockTransactionsExecutor is not BlockProcessor.IBlockProductionTransactionsExecutor)
        {
            return inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
        }

        bool rebuild = _production.Excludes(suggestedBlock.Header);
        void Aggregate(Block block) => TryAggregate(block, rebuild, token);
        inner.TransactionsExecuted += Aggregate;
        try
        {
            return inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
        }
        finally
        {
            inner.TransactionsExecuted -= Aggregate;
            if (rebuild) _production.ExcludeAggregatedFor = null;
        }
    }

    /// <param name="rebuild">Whether the build leaves aggregated transactions out, so the statement covering them, scheduled
    /// by the build it replaces, is not displaced by this one's.</param>
    private void TryAggregate(Block block, bool rebuild, CancellationToken token)
    {
        Transaction[] transactions = block.Transactions;
        List<AggregatedDependency> dependencies = AggregatedDependencyProof.Strippable(transactions, out List<ReadOnlyMemory<byte>> witnesses);
        // Only a transaction known from a proof wrapper arrives stripped: an aggregate covers it instead of a proof.
        List<AggregatedDependency> unwitnessed = AggregatedDependencyProof.StrippedDependencies(transactions);
        if (unwitnessed.Count != 0) unwitnessed.RemoveAll(new HashSet<AggregatedDependency>(dependencies).Contains);
        if (dependencies.Count == 0 && unwitnessed.Count == 0) return;

        bool mustAggregate = unwitnessed.Count != 0;
        List<AggregatedDependency> canonical = Eip8288Dependencies.Canonicalize([.. dependencies, .. unwitnessed]);
        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(canonical);
        // Null when the proof covers every strippable claim.
        HashSet<AggregatedDependency>? covered = null;
        if (!proofCache.TryGetProof(depsHash, out byte[] proof))
        {
            AggregationInput? input = Plan(dependencies, witnesses, unwitnessed, canonical);
            if (input is null || token.CanBeCanceled)
            {
                if (input is not null && !rebuild) proofCache.Schedule(canonical, depsHash, input);
                // Under steady load each build's statement is new, so the block strips what an earlier proven one covers,
                // which must include every claim that arrived stripped.
                if (proofCache.LargestWithin(new HashSet<AggregatedDependency>(canonical)) is not { } statement
                    || !unwitnessed.TrueForAll(statement.DepsSet.Contains))
                {
                    Interlocked.Increment(ref Metrics.LeanRawFallbacks);
                    if (mustAggregate) NotReady(block, input is null ? null : depsHash);
                    return;
                }

                proof = statement.Proof;
                covered = statement.DepsSet;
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
                    if (mustAggregate) NotReady(block, null);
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

        if (proof.Length >= saved && !mustAggregate)
        {
            Interlocked.Increment(ref Metrics.LeanRawFallbacks);
            return;
        }

        // The token is the improvement deadline, a soft stop: a block of witnessed claims stays valid with its proofs inline.
        if (token.IsCancellationRequested && !mustAggregate) return;
        stripped.CopyTo(transactions);
        AggregatedDependencyProof.MarkProven(block);
        block.Header.TxRoot = TxTrie.CalculateRoot(transactions);
        block.DependencyProof = proof;
        block.Header.DependencyProofHash = Keccak.Compute(proof);
        block.Header.BlockDepsHash = AggregatedDependencyProof.DepsHash(transactions);
        Interlocked.Increment(ref Metrics.LeanAggregatedBlocks);
        if (_logger.IsDebug) _logger.Debug($"Stripped {covered?.Count ?? dependencies.Count} leanSPHINCS proofs of block {block.ToString(Block.Format.Short)}, saving {saved} bytes for a {proof.Length}-byte proof");
    }

    /// <summary>Folds every witness, or extends the proven statement sharing the most dependencies, whichever is estimated
    /// cheaper, together with the proven statements covering <paramref name="unwitnessed"/>.</summary>
    /// <returns>The input, or <see langword="null"/> when no statement held covers <paramref name="unwitnessed"/> any more.</returns>
    private AggregationInput? Plan(List<AggregatedDependency> deps, List<ReadOnlyMemory<byte>> witnesses, List<AggregatedDependency> unwitnessed,
        List<AggregatedDependency> required)
    {
        List<RecursiveProofInput> covering = [];
        if (unwitnessed.Count != 0)
        {
            if (proofCache.FindProvenCover(unwitnessed) is not { } statements) return null;
            foreach (DependencyProofCache.Statement statement in statements) covering.Add(new RecursiveProofInput(statement.Deps, statement.Proof));
        }

        AggregationInput best = DependencyProofAggregator.Combine(deps, witnesses, required, [.. covering]);
        if (proofCache.BestOverlap(new HashSet<AggregatedDependency>(required)) is { } parent)
        {
            AggregationInput extended = DependencyProofAggregator.Combine(deps, witnesses, required, [.. covering, new RecursiveProofInput(parent.Deps, parent.Proof)]);
            if (DependencyProofAggregator.EstimatedCost(extended) < DependencyProofAggregator.EstimatedCost(best)) best = extended;
        }

        return best;
    }

    /// <summary>Marks the build of <paramref name="block"/>, which holds aggregated transactions without a proof, for
    /// <see cref="AggregatedTxBlockProducerEnv"/> to rebuild without them.</summary>
    private void NotReady(Block block, ValueHash256? scheduled)
    {
        _production.ExcludeAggregatedFor = (block.Header.ParentHash!, block.Header.Timestamp);
        if (scheduled is { } depsHash) _production.LeftOut = new(block.Header.ParentHash!, block.Header.Timestamp, depsHash);
    }
}
