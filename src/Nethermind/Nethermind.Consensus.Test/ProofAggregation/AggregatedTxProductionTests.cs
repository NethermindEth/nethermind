// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.ProofAggregation;

/// <summary>Building blocks from transactions known only from EIP-8437 proof wrappers.</summary>
public class AggregatedTxProductionTests
{
    private static readonly IReleaseSpec Spec = Eip8288Prototype.Instance;

    [Test]
    public void Production_AggregatedTx_ExtendsTheProofCoveringIt()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        Transaction aggregated = Covered(cache, verifier, FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB)));
        Transaction raw = FrameTxTestFrames.LeanSphincsTx(1, false, (TestItem.KeccakC, TestItem.KeccakD));

        Block produced = Produce(cache, new AggregatedTxProduction(), deadline: false, aggregated, raw);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.DependencyProof![0], Is.EqualTo(Eip8288Constants.DependencyProofVersionAggregated));
            Assert.That(produced.Transactions, Has.All.Matches<Transaction>(static tx => !Eip8288Dependencies.HasStrippableFrame(tx!)),
                "the raw transaction is stripped too");
        }

        Block received = Received(produced);
        Assert.That(() => BlockDependencyProof.Attach(received, new AggregatedDependencyProofHandler(verifier), trusted: false), Throws.Nothing);
        Assert.That(received.Transactions.SelectMany(static tx => tx.Frames!).Where(static f => f.IsProofStripped),
            Has.All.Matches<TxFrame>(static f => f!.IsProofAggregated));
    }

    [Test]
    public void Production_AggregatedTx_UnderADeadline_FailsTheBuildUntilItsProofIsReady()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        AggregatedTxProduction production = new();
        Transaction aggregated = CoveredPiecewise(cache, verifier,
            FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB), (TestItem.KeccakE, TestItem.KeccakF)));
        Transaction raw = FrameTxTestFrames.LeanSphincsTx(1, false, (TestItem.KeccakC, TestItem.KeccakD));

        Assert.That(() => Produce(cache, production, deadline: true, aggregated, raw), Throws.InstanceOf<AggregatedProofNotReadyException>());
        Assert.That(production.ExcludeAggregatedFor, Is.Not.Null, "the rebuild leaves the aggregated transaction out");
        Assert.That(() => !cache.IsScheduled && verifier.ProofCalls > 1, Is.True.After(5000, 10));

        Block produced = Produce(cache, production, deadline: true, aggregated, raw);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(production.ExcludeAggregatedFor, Is.Null);
            Assert.That(produced.DependencyProof![0], Is.EqualTo(Eip8288Constants.DependencyProofVersionAggregated));
        }
    }

    /// <summary>Under a deadline, a wrapper transaction one proven statement covers lands at once with that proof, the raw
    /// transaction's claims staying inline.</summary>
    [Test]
    public void Production_AggregatedTx_UnderADeadline_LandsWithTheStatementCoveringIt()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        Transaction aggregated = Covered(cache, verifier, FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB)));
        Transaction raw = FrameTxTestFrames.LeanSphincsTx(1, false, (TestItem.KeccakC, TestItem.KeccakD));

        Block produced = Produce(cache, new AggregatedTxProduction(), deadline: true, aggregated, raw);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.DependencyProof![0], Is.EqualTo(Eip8288Constants.DependencyProofVersionAggregated));
            Assert.That(produced.Transactions[1].Frames!.Any(static f => f.IsProofStripped), Is.False, "the raw claims stay inline");
        }
    }

    [Test]
    public void Production_AggregatedTxNoProofCovers_FailsTheBuild()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        Transaction aggregated = Eip8288Dependencies.Strip(FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB)));

        Assert.That(() => Produce(cache, new AggregatedTxProduction(), deadline: false, aggregated), Throws.InstanceOf<AggregatedProofNotReadyException>());
    }

    public enum Case { Covered, NotCovered, Excluded, ExcludedOtherBlock, NotMempoolMode, Raw }

    [TestCase(Case.Covered, BlockProcessor.TxAction.Add)]
    [TestCase(Case.NotCovered, BlockProcessor.TxAction.Skip)]
    [TestCase(Case.Excluded, BlockProcessor.TxAction.Skip)]
    [TestCase(Case.ExcludedOtherBlock, BlockProcessor.TxAction.Add)]
    [TestCase(Case.NotMempoolMode, BlockProcessor.TxAction.Skip)]
    [TestCase(Case.Raw, BlockProcessor.TxAction.Add)]
    public void Picker_PicksAnAggregatedTxOnlyWhenAProofCoversIt(Case @case, BlockProcessor.TxAction expected)
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB));
        if (@case != Case.Raw) tx = Eip8288Dependencies.Strip(tx);
        if (@case != Case.NotCovered) Remember(cache, verifier, tx);
        Block block = Build.A.Block.TestObject;
        BlockProcessor.IBlockProductionTransactionPicker inner = Substitute.For<BlockProcessor.IBlockProductionTransactionPicker>();
        inner.CanAddTransaction(default!, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(new BlockProcessor.AddingTxEventArgs(0, tx, block, []));
        AggregatedTxPicker picker = new(inner, new TestSingleReleaseSpecProvider(Spec),
            new BlocksConfig { DependencyProofAggregation = @case == Case.NotMempoolMode ? DependencyProofAggregation.BuilderOnly : DependencyProofAggregation.Mempool },
            cache, new AggregatedTxProduction
            {
                ExcludeAggregatedFor = @case switch
                {
                    Case.Excluded => (block.Header.ParentHash!, block.Header.Timestamp),
                    Case.ExcludedOtherBlock => (block.Header.ParentHash!, block.Header.Timestamp + 1),
                    _ => null,
                }
            });

        BlockProcessor.AddingTxEventArgs args = picker.CanAddTransaction(block, tx, new HashSet<Transaction>(), Substitute.For<IReadOnlyStateProvider>(), 0, 0);

        Assert.That(args.Action, Is.EqualTo(expected));
    }

    [Test]
    public void GossipPolicy_KeepsAggregatedTransactionsOutOfAnnouncements()
    {
        Transaction tx = FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB));
        AggregatedTxGossipPolicy policy = new();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.ShouldGossipTransaction(tx), Is.True);
            Assert.That(policy.ShouldGossipTransaction(Eip8288Dependencies.Strip(tx)), Is.False);
        }
    }

    /// <summary><paramref name="tx"/> stripped, as a proof wrapper hands it, with a proof covering it remembered.</summary>
    internal static Transaction Covered(DependencyProofCache cache, FakeLeanProofVerifier verifier, Transaction tx)
    {
        Remember(cache, verifier, tx);
        Transaction stripped = Eip8288Dependencies.Strip(tx);
        Eip8288Dependencies.MarkAggregated(stripped);
        return stripped;
    }

    /// <summary>As <see cref="Covered"/>, but with one proof per claim, so no proven statement alone covers the transaction.</summary>
    internal static Transaction CoveredPiecewise(DependencyProofCache cache, FakeLeanProofVerifier verifier, Transaction tx)
    {
        foreach (AggregatedDependency dependency in ProofWrapperCodec.AggregatedDependencies(tx))
        {
            ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash([dependency]);
            cache.Remember([dependency], depsHash, verifier.ProveDependencyProof(depsHash, Eip8288Constants.AggregatedVk, new AggregationInput()));
        }

        Transaction stripped = Eip8288Dependencies.Strip(tx);
        Eip8288Dependencies.MarkAggregated(stripped);
        return stripped;
    }

    /// <summary>Remembers a proof covering <paramref name="tx"/>'s aggregatable proof frames.</summary>
    private static void Remember(DependencyProofCache cache, FakeLeanProofVerifier verifier, Transaction tx)
    {
        List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize(ProofWrapperCodec.AggregatedDependencies(tx));
        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(deps);
        cache.Remember(deps, depsHash, verifier.ProveDependencyProof(depsHash, Eip8288Constants.AggregatedVk, new AggregationInput()));
    }

    internal static Block Produce(DependencyProofCache cache, AggregatedTxProduction production, bool deadline, params Transaction[] transactions) =>
        Produce(cache, production, deadline, Build.A.Block.WithTransactions(transactions).TestObject);

    internal static Block Produce(DependencyProofCache cache, AggregatedTxProduction production, bool deadline, Block block)
    {
        IBlockProcessor inner = Substitute.For<IBlockProcessor>();
        inner.ProcessOne(default!, default, default!, default!, default).ReturnsForAnyArgs(call =>
        {
            Block processed = call.Arg<Block>();
            BlockDependencyProof.Build(processed, handler: null);
            inner.TransactionsExecuted += Raise.Event<Action<Block>>(processed);
            return (processed, Array.Empty<TxReceipt>());
        });

        AggregatingBlockProcessor processor = new(inner, cache, new BlocksConfig { DependencyProofAggregation = DependencyProofAggregation.Mempool },
            LimboLogs.Instance, Substitute.For<BlockProcessor.IBlockProductionTransactionsExecutor>(), production);
        using CancellationTokenSource cts = new();
        return processor.ProcessOne(block, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, Spec, deadline ? cts.Token : CancellationToken.None).Block;
    }

    /// <summary>The block as a validating node receives it, its stripped frames not yet proven.</summary>
    private static Block Received(Block produced)
    {
        Transaction[] transactions = new Transaction[produced.Transactions.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            RlpReader reader = new(TxDecoder.Instance.Encode(produced.Transactions[i], RlpBehaviors.SkipTypedWrapping));
            transactions[i] = TxDecoder.Instance.Decode(ref reader, RlpBehaviors.SkipTypedWrapping)!;
        }

        Block received = Build.A.Block.WithTransactions(transactions).TestObject;
        received.DependencyProof = produced.DependencyProof;
        received.Header.DependencyProofHash = produced.Header.DependencyProofHash;
        return received;
    }
}
