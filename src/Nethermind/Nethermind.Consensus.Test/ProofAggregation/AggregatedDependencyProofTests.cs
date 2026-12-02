// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.ProofAggregation;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Container;
using Nethermind.Core.Threading;
using Nethermind.Core.Timers;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.BlockProduction;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State.Proofs;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.ProofAggregation;

/// <summary>The EIP-8288 aggregated dependency proof: its encoding, its checks on a received block, and its production
/// under each <see cref="DependencyProofAggregation"/> mode.</summary>
public class AggregatedDependencyProofTests
{
    private static readonly IReleaseSpec Spec = Eip8288Prototype.Instance;

    /// <summary>EIP-8288 <c>get_deps_hash</c>: Keccak-256 of each dependency's message then key, deduplicated and sorted by
    /// message then key, not in leanVM's key-then-message claim order.</summary>
    [Test]
    public void DepsHash_IsKeccakOfMessageThenKeyInMessageOrder()
    {
        // K1 < K2 and M1 > M2, so (M2, K2) sorts first.
        AggregatedDependency first = Eip8288Dependencies.Map(TestItem.KeccakA.ValueHash256, TestItem.KeccakH.ValueHash256);
        AggregatedDependency second = Eip8288Dependencies.Map(TestItem.KeccakH.ValueHash256, TestItem.KeccakA.ValueHash256);
        Assume.That(TestItem.KeccakA.ValueHash256.CompareTo(TestItem.KeccakH.ValueHash256), Is.Negative);

        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash([first, second, first]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(depsHash, Is.EqualTo(ValueKeccak.Compute(Bytes.Concat(
                TestItem.KeccakA.Bytes, TestItem.KeccakH.Bytes, TestItem.KeccakH.Bytes, TestItem.KeccakA.Bytes))));
            Assert.That(Eip8288Dependencies.ComputeDepsHash([]), Is.EqualTo(Keccak.OfAnEmptyString.ValueHash256));
        }
    }

    /// <summary>The proof stands in for the stripped leanSPHINCS proofs only; every other proof stays inline.</summary>
    [Test]
    public void Verify_ProvesTheStrippedFramesOnly()
    {
        FakeLeanProofVerifier verifier = new();
        Block received = ReceivedAggregated();

        Verify(received, verifier);

        TxFrame[] frames = received.Transactions[0].Frames!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frames.Select(static f => f.IsProofStripped), Is.EqualTo(new[] { true, false, true, false }));
            Assert.That(frames.Select(static f => f.IsProofAggregated), Is.EqualTo(new[] { true, false, true, false }));
        }
    }

    public enum Defect { ProofRejected, ProofOfOtherClaims, Malformed, EmptyProof, NothingStripped, TooLarge, HashMismatch, DepsHashMismatch }

    [TestCase(Defect.ProofRejected, AggregatedDependencyProof.InvalidProof)]
    [TestCase(Defect.ProofOfOtherClaims, AggregatedDependencyProof.InvalidProof)]
    [TestCase(Defect.Malformed, AggregatedDependencyProof.InvalidProof)]
    // A header committing to the empty proof over stripped frames, as a synced block defaults to.
    [TestCase(Defect.EmptyProof, AggregatedDependencyProof.InvalidProof)]
    [TestCase(Defect.NothingStripped, AggregatedDependencyProofHandler.UnexpectedProof)]
    [TestCase(Defect.TooLarge, BlockDependencyProof.TooLarge)]
    [TestCase(Defect.HashMismatch, BlockDependencyProof.HashMismatch)]
    [TestCase(Defect.DepsHashMismatch, AggregatedDependencyProof.DepsHashMismatch)]
    public void Verify_ProofThatDoesNotFit_InvalidatesTheBlock(Defect defect, string expectedError)
    {
        FakeLeanProofVerifier verifier = new() { Reject = defect == Defect.ProofRejected };
        Block received = defect == Defect.NothingStripped ? Build.A.Block.WithTransactions(MixedTx()).TestObject : ReceivedAggregated();
        switch (defect)
        {
            case Defect.ProofOfOtherClaims:
                Commit(received, Aggregate(Build.A.Block.WithTransactions(Eip8288Dependencies.Strip(OtherTx())).TestObject));
                break;
            case Defect.Malformed:
                Commit(received, [1]);
                break;
            case Defect.EmptyProof:
                Commit(received, []);
                break;
            case Defect.NothingStripped:
                Commit(received, [1]);
                break;
            case Defect.TooLarge:
                Commit(received, new byte[Eip8288Constants.MaxDependencyProofBytes + 1]);
                break;
            case Defect.HashMismatch:
                received.Header.DependencyProofHash = Keccak.OfAnEmptyString;
                break;
            case Defect.DepsHashMismatch:
                received.Header.BlockDepsHash = Keccak.OfAnEmptyString;
                break;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Verify(received, verifier),
                Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(expectedError));
            Assert.That(received.Transactions[0].Frames!, Has.All.Matches<TxFrame>(static f => !f!.IsProofAggregated));
        }
    }

    /// <summary>A verifier that fails rather than reject, or no handler at all, reaches no verdict, so the block is not marked invalid.</summary>
    [Test]
    public void Verify_VerifierFault_ReachesNoVerdict()
    {
        Block received = ReceivedAggregated();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Verify(received, new FakeLeanProofVerifier { Fault = true }), Throws.Exception.Not.InstanceOf<InvalidBlockException>());
            Assert.That(() => BlockDependencyProof.Attach(received, handler: null, Spec, trusted: false), Throws.Exception.Not.InstanceOf<InvalidBlockException>());
        }
    }

    /// <summary>A block read back without its proof reaches no verdict unless it strips nothing and commits to the empty proof,
    /// and one processed without validation is trusted.</summary>
    [Test]
    public void Verify_ProofNotCarried_ReachesNoVerdictUnlessNothingIsStripped()
    {
        Block stripped = ReceivedAggregated();
        stripped.DependencyProof = null;
        Block plain = Build.A.Block.WithTransactions(MixedTx()).TestObject;
        plain.Header.DependencyProofHash = Keccak.OfAnEmptyString;
        plain.Header.BlockDepsHash = Keccak.OfAnEmptyString;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => Verify(stripped, new FakeLeanProofVerifier()), Throws.TypeOf<InvalidOperationException>());
            Assert.That(() => Verify(plain, new FakeLeanProofVerifier()), Throws.Nothing);
            Assert.That(() => Verify(stripped, new FakeLeanProofVerifier { Fault = true }, trusted: true), Throws.Nothing);
            Assert.That(stripped.Transactions[0].Frames![0].IsProofAggregated, Is.True);
        }
    }

    /// <summary>A builder's deadline-bound production uses a proof proven off the deadline, and a node receiving the block
    /// over the wire verifies it through its own processors, on either access list execution path, with the transaction
    /// keeping its hash.</summary>
    [Test]
    public async Task BlockProcessor_ProducesAndProcessesAnAggregatedBlock([Values] bool parallelExecution, [Values] bool fromProofWrapper)
    {
        Address sender = TestItem.AddressD;
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        List<MempoolTransaction> pending = [];
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddModule(new Eip8288Module())
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Spec) { AllowTestChainOverride = false })
            .Intercept<IBlocksConfig>(blocksConfig =>
            {
                blocksConfig.ParallelExecution = parallelExecution;
                blocksConfig.DependencyProofAggregation = fromProofWrapper ? DependencyProofAggregation.Mempool : DependencyProofAggregation.BuilderOnly;
            })
            .AddSingleton(cache)
            .AddDecorator<IPrecompileProvider>((_, inner) => new FakeLeanSphincsPrecompileProvider(inner, verifier))
            .AddDecorator<IBlockProducerTxSourceFactory>((_, _) => new PendingTxSourceFactory(pending))
            .WithGenesisPostProcessor((_, state, specProvider) =>
            {
                state.CreateAccount(sender, 100.Ether);
                state.InsertCode(sender, Prepare.EvmCode
                    .PushData((byte)FrameFlags.ApproveExecutionAndPayment).PushData(0).PushData(0).Op(Instruction.APPROVE).Done, specProvider.GenesisSpec);
            }));

        Transaction tx = MixedTx(sender, FrameTxTestFrames.SelfVerify(gasLimit: 50_000));
        tx.ChainId = chain.SpecProvider.ChainId;
        tx.GasPrice = tx.DecodedMaxFeePerGas = 1.GWei;
        tx.MaxFee = 1.Ether;
        FrameTxTestFrames.SignSecp256k1(tx, TestItem.PrivateKeyA, proofIndex: 1);
        Transaction secpProven = Decode(Encode(tx));
        FrameTxId.Assign(secpProven, stable: true);
        // Proven off the payload deadline, as a scheduled statement is, so the deadline-bound build uses it.
        List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize(AggregatedDependencyProof.Strippable([secpProven], out _));
        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(deps);
        if (fromProofWrapper)
        {
            // A transaction known from an EIP-8437 proof wrapper arrives stripped, so only the proof below covers it; uncovered,
            // it is unavailable rather than invalid.
            Transaction stripped = Eip8288Dependencies.Strip(secpProven);
            Assert.That(chain.TxPool.SubmitTx(stripped, TxHandlingOptions.None), Is.EqualTo(AcceptTxResult.AggregateNotCovered));
            Eip8288Dependencies.MarkAggregated(stripped);
            secpProven = stripped;
        }

        pending.Add(secpProven);
        cache.Remember(deps, depsHash, verifier.ProveAggregate(new AggregationInput { Claims = deps }));

        BlockHeader parent = chain.BlockTree.Head!.Header;
        chain.Timestamper.Add(TimeSpan.FromSeconds(12));
        using CancellationTokenSource deadline = new();
        Block produced = (await chain.BlockProducer.BuildBlock(parent, cancellationToken: deadline.Token))!;
        Assert.That(produced.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { secpProven.Hash }), "precondition: the transaction is included");

        Block received = Rlp.Decode<Block>(Rlp.Encode(produced))!;
        received.DependencyProof = produced.DependencyProof;
        received.BlockAccessList = Rlp.Decode<ReadOnlyBlockAccessList>(produced.EncodedBlockAccessList!);
        IBlockAccessListManager balManager = ((MainProcessingContext)chain.MainProcessingContext).LifetimeScope.Resolve<IBlockAccessListManager>();
        TxReceipt[] receipts;
        using (chain.MainWorldState.BeginScope(parent))
        {
            (_, receipts) = chain.BlockProcessor.ProcessOne(received, ProcessingOptions.ReadOnlyChain, NullBlockTracer.Instance, chain.SpecProvider.GetSpec(produced.Header), CancellationToken.None);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(balManager.ParallelExecutionEnabled, Is.EqualTo(parallelExecution), "precondition: the block runs on the path the configuration selects");
            Assert.That(produced.DependencyProof, Is.Not.Empty);
            Assert.That(received.Hash, Is.EqualTo(produced.Hash));
            Assert.That(received.Transactions[0].Hash, Is.EqualTo(secpProven.Hash));
            Assert.That(received.Transactions[0].Frames!.Count(static f => f.IsProofStripped && f.IsProofAggregated), Is.EqualTo(2));
            Assert.That(receipts.Single().TxHash, Is.EqualTo(secpProven.Hash));
            Assert.That(receipts.Single().StatusCode, Is.EqualTo(TxFrameReceipt.StatusSuccess));
        }
    }

    [Test]
    public void Production_None_KeepsTheProofsInline()
    {
        FakeLeanProofVerifier verifier = new();
        Block produced = Produce(DependencyProofAggregation.None, verifier, deadline: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.DependencyProof, Is.Empty);
            Assert.That(produced.Transactions[0].Frames!, Has.All.Matches<TxFrame>(static f => !f!.IsProofStripped));
            Assert.That(verifier.ProofCalls, Is.Zero);
        }
    }

    [Test]
    public void Production_BuilderOnly_StripsTheProofsAReceivingNodeAccepts()
    {
        FakeLeanProofVerifier verifier = new();
        Transaction complete = MixedTx();
        Block produced = Produce(DependencyProofAggregation.BuilderOnly, verifier, deadline: false);
        Block received = Rlp.Decode<Block>(Rlp.Encode(produced))!;
        received.DependencyProof = produced.DependencyProof;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.DependencyProof, Is.Not.Empty);
            Assert.That(produced.Header.DependencyProofHash, Is.EqualTo(Keccak.Compute(produced.DependencyProof!)));
            Assert.That(produced.Header.BlockDepsHash, Is.EqualTo(AggregatedDependencyProof.DepsHash(produced.Transactions)));
            Assert.That(produced.Header.TxRoot, Is.EqualTo(TxTrie.CalculateRoot(produced.Transactions)));
            Assert.That(produced.Transactions[0].Hash, Is.EqualTo(FrameTxId.Compute(complete, stable: true)));
            Assert.That(produced.Transactions[0].Frames!.Select(static f => f.IsProofStripped), Is.EqualTo(new[] { true, false, true, false }));
            Assert.That(() => Verify(received, verifier), Throws.Nothing);
        }
    }

    /// <summary>A build under a deadline never waits for the prover: it keeps the proofs inline, and a later build of the
    /// same claims uses the proof proven meanwhile.</summary>
    [Test]
    public void Production_BuilderOnly_UnderADeadline_KeepsProofsInlineUntilTheProofIsReady()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        Block first = Produce(DependencyProofAggregation.BuilderOnly, verifier, deadline: true, cache);
        Assert.That(() => !cache.IsScheduled && verifier.ProofCalls > 0, Is.True.After(5000, 10));
        Block second = Produce(DependencyProofAggregation.BuilderOnly, verifier, deadline: true, cache);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.DependencyProof, Is.Empty);
            Assert.That(second.DependencyProof, Is.Not.Empty);
        }
    }

    /// <summary>Under a deadline, a build whose claims grew past every proven statement strips those the largest one covers,
    /// keeping the new ones inline, and a receiving node accepts it.</summary>
    [Test]
    public void Production_BuilderOnly_UnderADeadline_StripsTheClaimsAProvenStatementCovers()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        Produce(DependencyProofAggregation.BuilderOnly, verifier, deadline: true, cache);
        Assert.That(() => !cache.IsScheduled && verifier.ProofCalls > 0, Is.True.After(5000, 10));

        Block produced = Produce(DependencyProofAggregation.BuilderOnly, verifier, deadline: true, cache, MixedTx(), OtherTx());
        Block received = Rlp.Decode<Block>(Rlp.Encode(produced))!;
        Commit(received, produced.DependencyProof!);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.Transactions[0].Frames!.Count(static f => f.IsProofStripped), Is.EqualTo(2));
            Assert.That(produced.Transactions[1].Frames!.Count(static f => f.IsProofStripped), Is.Zero, "a claim no proven statement covers stays inline");
            Assert.That(() => Verify(received, verifier), Throws.Nothing);
        }
    }

    /// <summary>A payload built once over a quiet pool keeps its proofs inline, and is rebuilt stripped once the proof its
    /// build scheduled is ready, not when an unrelated statement proven before it completes.</summary>
    [Test]
    [CancelAfter(30000)]
    public async Task Production_BuilderOnly_QuietPool_GetPayloadCarriesTheProofOnceReady([Values] bool anotherStatementProving)
    {
        using ManualResetEventSlim ownGate = new(), otherGate = new();
        FakeLeanProofVerifier verifier = new();
        verifier.ProvingGates[DepsHash(MixedTx())] = ownGate;
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        ValueHash256 otherHash = default;
        if (anotherStatementProving)
        {
            List<AggregatedDependency> otherDeps = Eip8288Dependencies.Canonicalize(AggregatedDependencyProof.Strippable([OtherTx()], out _));
            otherHash = Eip8288Dependencies.ComputeDepsHash(otherDeps);
            verifier.ProvingGates[otherHash] = otherGate;
            cache.Schedule(otherDeps, otherHash, new AggregationInput { Claims = otherDeps });
        }

        AggregatingProducer producer = new(verifier, cache);
        TimeSpan slot = TimeSpan.FromSeconds(12);
        CapturingImprovementContextFactory factory = new(new AggregatingBlockImprovementContextFactory(
            new BlockImprovementContextFactory(producer, slot), cache,
            new BlocksConfig { DependencyProofAggregation = DependencyProofAggregation.BuilderOnly }, new TestSpecProvider(Spec), LimboLogs.Instance));
        using PayloadPreparationService service = new(producer, Substitute.For<ITxPool>(), factory, Substitute.For<ITimerFactory>(), LimboLogs.Instance, slot);

        string payloadId = service.StartPreparingPayload(Build.A.BlockHeader.TestObject, new PayloadAttributes { Timestamp = 100 });
        Assert.That(() => factory.Last?.ImprovementTask.IsCompleted == true && cache.IsScheduled, Is.True.After(5000, 10));
        byte[] first = factory.Last!.Best.CurrentBestBlock!.DependencyProof!;
        if (anotherStatementProving)
        {
            otherGate.Set();
            // The first build's own statement waits behind the unrelated one, which must not spend the rebuild.
            Assert.That(() => cache.TryGetProof(otherHash, out _), Is.True.After(5000, 10));
            await Task.Delay(500);
            Assert.That(producer.Builds, Is.EqualTo(1), "no rebuild for a statement the payload does not need");
        }

        ownGate.Set();
        Assert.That(() => factory.Last.Best.CurrentBestBlock!.DependencyProof!.Length, Is.GreaterThan(0).After(5000, 10));
        IBlockProductionContext? payload = await service.GetPayload(payloadId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Is.Empty, "precondition: the first build keeps its proofs inline");
            Assert.That(payload!.CurrentBestBlock!.DependencyProof, Is.Not.Empty);
            Assert.That(producer.Builds, Is.EqualTo(2), "one build, and one rebuild once the proof is ready");
        }
    }

    /// <summary>A payload whose proof-wrapper transaction could not be proven in time is built without it, then rebuilt with
    /// it and the dependency proof once the statement that build scheduled is proven, not when an unrelated one completes.</summary>
    [Test]
    [CancelAfter(30000)]
    public async Task Production_Mempool_QuietPool_GetPayloadCarriesTheWrapperTransactionOnceProven([Values] bool anotherStatementProving)
    {
        using ManualResetEventSlim otherGate = new();
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        ValueHash256 otherHash = default;
        if (anotherStatementProving)
        {
            List<AggregatedDependency> otherDeps = Eip8288Dependencies.Canonicalize(AggregatedDependencyProof.Strippable([OtherTx()], out _));
            otherHash = Eip8288Dependencies.ComputeDepsHash(otherDeps);
            verifier.ProvingGates[otherHash] = otherGate;
            cache.Schedule(otherDeps, otherHash, new AggregationInput());
        }

        Transaction aggregated = AggregatedTxProductionTests.CoveredPiecewise(cache, verifier,
            FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB), (TestItem.KeccakE, TestItem.KeccakF)));
        Transaction raw = FrameTxTestFrames.LeanSphincsTx(1, false, (TestItem.KeccakC, TestItem.KeccakD));
        using ManualResetEventSlim gate = new();
        verifier.ProvingGates[Eip8288Dependencies.ComputeDepsHash(Eip8288Dependencies.Canonicalize(
            [.. ProofWrapperCodec.AggregatedDependencies(aggregated), .. ProofWrapperCodec.AggregatedDependencies(raw)]))] = gate;
        AggregatedTxProduction production = new();
        MempoolProducer producer = new(cache, production, aggregated, raw);
        TimeSpan slot = TimeSpan.FromSeconds(12);
        CapturingImprovementContextFactory factory = new(new AggregatingBlockImprovementContextFactory(
            new BlockImprovementContextFactory(producer, slot), cache,
            new BlocksConfig { DependencyProofAggregation = DependencyProofAggregation.Mempool }, new TestSpecProvider(Spec), LimboLogs.Instance, production));
        using PayloadPreparationService service = new(producer, Substitute.For<ITxPool>(), factory, Substitute.For<ITimerFactory>(), LimboLogs.Instance, slot);

        string payloadId = service.StartPreparingPayload(Build.A.BlockHeader.TestObject, new PayloadAttributes { Timestamp = 100 });
        Assert.That(() => factory.Last?.ImprovementTask.IsCompleted == true && cache.IsScheduled, Is.True.After(5000, 10));
        Block first = factory.Last!.Best.CurrentBestBlock!;
        if (anotherStatementProving)
        {
            otherGate.Set();
            // The statement covering the wrapper transaction waits behind the unrelated one, which must not spend the rebuild.
            Assert.That(() => cache.TryGetProof(otherHash, out _), Is.True.After(5000, 10));
            await Task.Delay(500);
            Assert.That(producer.Builds, Is.EqualTo(1), "no rebuild for a statement the payload does not need");
        }

        gate.Set();
        Assert.That(() => factory.Last.Best.CurrentBestBlock!.DependencyProof!.Length, Is.GreaterThan(0).After(5000, 10));
        IBlockProductionContext? payload = await service.GetPayload(payloadId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Transactions.Select(static t => t.Hash), Is.EqualTo(new[] { raw.Hash }), "precondition: the first build leaves the wrapper transaction out");
            Assert.That(payload!.CurrentBestBlock!.DependencyProof, Is.Not.Empty);
            Assert.That(payload.CurrentBestBlock.Transactions.Select(static t => t.Hash), Is.EquivalentTo(new[] { aggregated.Hash, raw.Hash }));
            Assert.That(producer.Builds, Is.EqualTo(2), "one build, and one rebuild once the proof is ready");
        }
    }

    /// <summary>A later context of the same payload whose build already carries the dependency proof does not rebuild for
    /// the left-out statement an earlier build recorded.</summary>
    [Test]
    [CancelAfter(30000)]
    public async Task Production_Mempool_LeftOutStatementAlreadyUsed_DoesNotRebuildAnAggregatedPayload()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        Transaction aggregated = AggregatedTxProductionTests.Covered(cache, verifier, FrameTxTestFrames.LeanSphincsTx(0, true, (TestItem.KeccakA, TestItem.KeccakB)));
        Transaction raw = FrameTxTestFrames.LeanSphincsTx(1, false, (TestItem.KeccakC, TestItem.KeccakD));
        List<AggregatedDependency> deps = Eip8288Dependencies.Canonicalize(
            [.. ProofWrapperCodec.AggregatedDependencies(aggregated), .. ProofWrapperCodec.AggregatedDependencies(raw)]);
        ValueHash256 depsHash = Eip8288Dependencies.ComputeDepsHash(deps);
        cache.Remember(deps, depsHash, verifier.ProveAggregate(new AggregationInput { Claims = deps }));
        BlockHeader parent = Build.A.BlockHeader.TestObject;
        AggregatedTxProduction production = new() { LeftOut = new(parent.Hash!, 100, depsHash) };
        MempoolProducer producer = new(cache, production, aggregated, raw);
        TimeSpan slot = TimeSpan.FromSeconds(12);
        CapturingImprovementContextFactory factory = new(new AggregatingBlockImprovementContextFactory(
            new BlockImprovementContextFactory(producer, slot), cache,
            new BlocksConfig { DependencyProofAggregation = DependencyProofAggregation.Mempool }, new TestSpecProvider(Spec), LimboLogs.Instance, production));
        using PayloadPreparationService service = new(producer, Substitute.For<ITxPool>(), factory, Substitute.For<ITimerFactory>(), LimboLogs.Instance, slot);

        service.StartPreparingPayload(parent, new PayloadAttributes { Timestamp = 100 });
        Assert.That(() => factory.Last?.ImprovementTask.IsCompleted == true, Is.True.After(5000, 10));
        await Task.Delay(500);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(factory.Last!.Best.CurrentBestBlock!.DependencyProof, Is.Not.Empty, "precondition");
            Assert.That(producer.Builds, Is.EqualTo(1));
        }
    }

    /// <summary>The builder and the mempool aggregation proving the same pending set back to back run the prover once.</summary>
    [Test]
    public void ProveAggregate_SameStatementBackToBack_ReusesTheProof()
    {
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        List<AggregatedDependency> claims = Eip8288Dependencies.Canonicalize(AggregatedDependencyProof.Strippable([MixedTx()], out _));

        byte[] first = cache.ProveAggregate(new AggregationInput { Claims = claims });
        byte[] second = cache.ProveAggregate(new AggregationInput { Claims = claims });
        cache.ProveAggregate(new AggregationInput { Claims = [Eip8288Dependencies.Map(TestItem.KeccakH.ValueHash256, TestItem.KeccakG.ValueHash256)] });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second, Is.SameAs(first));
            Assert.That(verifier.ProofCalls, Is.EqualTo(2), "a different statement is still proven");
        }
    }

    [Test]
    public void Production_BuilderOnly_KeepsProofsInlineWhenTheProverFails()
    {
        Block produced = Produce(DependencyProofAggregation.BuilderOnly, new FakeLeanProofVerifier { Fault = true }, deadline: false);

        Assert.That(produced.DependencyProof, Is.Empty);
    }

    [Test]
    public void Production_BuilderOnly_KeepsProofsInlineWhenTheStarkIsLarger()
    {
        Block produced = Produce(DependencyProofAggregation.BuilderOnly, new FakeLeanProofVerifier { ProofLength = 3 * Eip8141Constants.LeanSphincsSignatureSize }, deadline: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(produced.DependencyProof, Is.Empty);
            Assert.That(produced.Transactions[0].Frames!, Has.All.Matches<TxFrame>(static f => !f!.IsProofStripped));
        }
    }

    /// <summary>Signatures fold in the fewest equal leaves within the leaf bound and aggregates merge at most
    /// <see cref="DependencyProofAggregator.FanIn"/> to a step; an input within both bounds takes one step.</summary>
    [TestCase(1, 0, new[] { 1 }, 1)]
    [TestCase(256, 0, new[] { 256 }, 1)]
    [TestCase(257, 0, new[] { 129, 128 }, 3)]
    [TestCase(500, 0, new[] { 250, 250 }, 3)]
    [TestCase(500, 3, new[] { 250, 250 }, 3)]
    [TestCase(20, 16, new[] { 20 }, 1)]
    [TestCase(17, 17, new[] { 17 }, 4)]
    [TestCase(0, 40, new int[0], 4)]
    public void Prove_FoldsSignaturesInTheFewestEqualLeaves(int signatures, int recursive, int[] leaves, int calls)
    {
        FakeLeanProofVerifier verifier = new();
        List<AggregatedDependency> deps = [];
        List<ReadOnlyMemory<byte>> witnesses = [];
        for (int i = 0; i < signatures; i++)
        {
            deps.Add(Eip8288Dependencies.Map(TestItem.KeccakA.ValueHash256, Keccak.Compute(BitConverter.GetBytes(i)).ValueHash256));
            witnesses.Add(new byte[Eip8141Constants.LeanSphincsSignatureSize]);
        }

        List<RecursiveProofInput> children = [];
        for (int i = 0; i < recursive; i++)
        {
            List<AggregatedDependency> inner = [Eip8288Dependencies.Map(TestItem.KeccakB.ValueHash256, Keccak.Compute(BitConverter.GetBytes(-1 - i)).ValueHash256)];
            children.Add(new RecursiveProofInput(inner, verifier.ProveAggregate(new AggregationInput { Claims = inner })));
        }

        verifier.ProvingInputs.Clear();
        List<AggregatedDependency> all = [.. deps];
        foreach (RecursiveProofInput child in children) all.AddRange(child.InnerDeps);
        List<AggregatedDependency> claims = Eip8288Dependencies.Canonicalize(all);
        byte[] proof = DependencyProofAggregator.Prove(new AggregationInput { Deps = deps, Witnesses = witnesses, RecursiveProofs = children, Claims = claims }, verifier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.VerifyAggregate(proof, claims), Is.True);
            Assert.That(verifier.ProvingInputs.Where(static i => i.Deps.Count != 0).Select(static i => i.Deps.Count), Is.EqualTo(leaves));
            Assert.That(verifier.ProvingInputs, Has.Count.EqualTo(calls), "proving steps");
            Assert.That(verifier.ProvingInputs.Select(static i => i.RecursiveProofs.Count), Has.All.LessThanOrEqualTo(DependencyProofAggregator.FanIn));
            Assert.That(verifier.ProvingInputs.Select(static i => i.Claims.Count), Has.All.Positive, "leanVM refuses a step proving nothing");
        }
    }

    /// <summary>A step proves exactly the claims it lists: a merge keeps only the statement's claims, so an aggregate
    /// proving more is narrowed rather than carried.</summary>
    [Test]
    public void Prove_DiscardsWhatTheStatementDoesNotList()
    {
        FakeLeanProofVerifier verifier = new();
        AggregatedDependency kept = Eip8288Dependencies.Map(TestItem.KeccakA.ValueHash256, TestItem.KeccakB.ValueHash256);
        AggregatedDependency dropped = Eip8288Dependencies.Map(TestItem.KeccakC.ValueHash256, TestItem.KeccakD.ValueHash256);
        List<AggregatedDependency> both = Eip8288Dependencies.Canonicalize([kept, dropped]);
        RecursiveProofInput parent = new(both, verifier.ProveAggregate(new AggregationInput { Claims = both }));

        AggregationInput input = DependencyProofAggregator.Combine([], [], [kept], parent);
        byte[] proof = DependencyProofAggregator.Prove(input, verifier);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(input.Claims, Is.EqualTo(new[] { kept }));
            Assert.That(verifier.VerifyAggregate(proof, [kept]), Is.True);
            Assert.That(verifier.VerifyAggregate(proof, both), Is.False, "an aggregate proves exactly its claims");
        }
    }

    /// <summary>Produces a block of <see cref="MixedTx()"/> through the aggregating decorator, its inner processor committing
    /// the header to the empty proof, as production does.</summary>
    private static Block Produce(DependencyProofAggregation mode, FakeLeanProofVerifier verifier, bool deadline, DependencyProofCache? cache = null,
        params Transaction[] transactions)
    {
        // A copy, as each build takes its own transactions from the pool: stripping replaces the block's entries.
        Block block = Build.A.Block.WithTransactions(transactions.Length == 0 ? [MixedTx()] : [.. transactions]).TestObject;
        IBlockProcessor inner = Substitute.For<IBlockProcessor>();
        inner.ProcessOne(default!, default, default!, default!, default).ReturnsForAnyArgs(call =>
        {
            Block processed = call.Arg<Block>();
            BlockDependencyProof.Build(processed, new AggregatedDependencyProofHandler(verifier), Spec);
            inner.TransactionsExecuted += Raise.Event<Action<Block>>(processed);
            return (processed, Array.Empty<TxReceipt>());
        });

        AggregatingBlockProcessor processor = new(inner, cache ?? new DependencyProofCache(verifier, LimboLogs.Instance),
            new BlocksConfig { DependencyProofAggregation = mode }, LimboLogs.Instance, Substitute.For<BlockProcessor.IBlockProductionTransactionsExecutor>());
        using CancellationTokenSource cts = new();
        (Block produced, _) = processor.ProcessOne(block, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, Spec, deadline ? cts.Token : CancellationToken.None);
        return produced;
    }

    /// <summary>A block of <see cref="MixedTx()"/> stripped and proven, as a validating node receives it.</summary>
    private static Block ReceivedAggregated()
    {
        Block stripped = Build.A.Block.WithTransactions(Eip8288Dependencies.Strip(MixedTx())).TestObject;
        Block received = Rlp.Decode<Block>(Rlp.Encode(stripped))!;
        Commit(received, Aggregate(received));
        return received;
    }

    private static ValueHash256 DepsHash(Transaction tx) =>
        Eip8288Dependencies.ComputeDepsHash(Eip8288Dependencies.Canonicalize(AggregatedDependencyProof.Strippable([tx], out _)));

    private static byte[] Aggregate(Block block) =>
        new FakeLeanProofVerifier().ProveAggregate(new AggregationInput { Claims = AggregatedDependencyProof.StrippedDependencies(block.Transactions) });

    private static void Verify(Block block, FakeLeanProofVerifier verifier, bool trusted = false) =>
        BlockDependencyProof.Attach(block, new AggregatedDependencyProofHandler(verifier), Spec, trusted);

    /// <summary>Commits <paramref name="block"/>'s header to <paramref name="proof"/> and to its stripped frames' dependencies.</summary>
    private static void Commit(Block block, byte[] proof)
    {
        block.DependencyProof = proof;
        block.Header.DependencyProofHash = Keccak.Compute(proof);
        block.Header.BlockDepsHash = AggregatedDependencyProof.DepsHash(block.Transactions);
    }

    /// <summary>One transaction with two strippable leanSPHINCS proofs, over the signature hash and an explicit message,
    /// around a secp256k1 one, which stays inline.</summary>
    private static Transaction MixedTx(Address? sender = null, TxFrame? verify = null)
    {
        Transaction tx = FrameTxTestFrames.FrameTx(sender ?? TestItem.AddressA,
            FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakA.Bytes, default),
            FrameTxTestFrames.Secp256k1Proof(TestItem.AddressA),
            FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakC.Bytes, TestItem.KeccakD.Bytes),
            verify ?? FrameTxTestFrames.SelfVerify());
        tx.ChainId = TestBlockchainIds.ChainId;
        tx.Hash = FrameTxId.Compute(tx, stable: true);
        return tx;
    }

    private static Transaction OtherTx()
    {
        Transaction tx = FrameTxTestFrames.FrameTx(TestItem.AddressB, FrameTxTestFrames.LeanSphincsProof(TestItem.KeccakE.Bytes, default), FrameTxTestFrames.SelfVerify());
        tx.ChainId = TestBlockchainIds.ChainId;
        return tx;
    }

    private static byte[] Encode(Transaction tx) => TxDecoder.Instance.Encode(tx, RlpBehaviors.SkipTypedWrapping);

    /// <summary>A first build that strips only what an older statement covers awaits the statement of all its claims, the
    /// stripped ones included, and is rebuilt fully stripped once that is proven.</summary>
    [Test]
    [CancelAfter(30000)]
    public async Task Production_BuilderOnly_QuietPool_PartlyStrippedPayloadIsRebuiltOnceItsStatementIsProven()
    {
        using ManualResetEventSlim gate = new();
        FakeLeanProofVerifier verifier = new();
        DependencyProofCache cache = new(verifier, LimboLogs.Instance);
        List<AggregatedDependency> older = Eip8288Dependencies.Canonicalize(AggregatedDependencyProof.Strippable([MixedTx()], out _));
        ValueHash256 olderHash = Eip8288Dependencies.ComputeDepsHash(older);
        cache.Remember(older, olderHash, verifier.ProveAggregate(new AggregationInput { Claims = older }));
        verifier.ProvingGates[Eip8288Dependencies.ComputeDepsHash(
            Eip8288Dependencies.Canonicalize(AggregatedDependencyProof.Strippable([MixedTx(), OtherTx()], out _)))] = gate;

        AggregatingProducer producer = new(verifier, cache, MixedTx(), OtherTx());
        TimeSpan slot = TimeSpan.FromSeconds(12);
        CapturingImprovementContextFactory factory = new(new AggregatingBlockImprovementContextFactory(
            new BlockImprovementContextFactory(producer, slot), cache,
            new BlocksConfig { DependencyProofAggregation = DependencyProofAggregation.BuilderOnly }, new TestSpecProvider(Spec), LimboLogs.Instance));
        using PayloadPreparationService service = new(producer, Substitute.For<ITxPool>(), factory, Substitute.For<ITimerFactory>(), LimboLogs.Instance, slot);

        string payloadId = service.StartPreparingPayload(Build.A.BlockHeader.TestObject, new PayloadAttributes { Timestamp = 100 });
        Assert.That(() => factory.Last?.ImprovementTask.IsCompleted == true && cache.IsScheduled, Is.True.After(5000, 10));
        Block first = factory.Last!.Best.CurrentBestBlock!;
        gate.Set();
        Assert.That(() => factory.Last.Best.CurrentBestBlock!.Transactions[1].Frames!.Any(static f => f.IsProofStripped), Is.True.After(5000, 10));
        IBlockProductionContext? payload = await service.GetPayload(payloadId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Transactions[1].Frames!.Any(static f => f.IsProofStripped), Is.False, "precondition: the first build strips only the older statement");
            Assert.That(first.DependencyProof, Is.Not.Empty);
            Assert.That(payload!.CurrentBestBlock!.Transactions[1].Frames!.Any(static f => f.IsProofStripped), Is.True);
            Assert.That(producer.Builds, Is.EqualTo(2), "one build, and one rebuild once the whole statement is proven");
        }
    }

    private static Transaction Decode(byte[] encoded)
    {
        RlpReader reader = new(encoded);
        return TxDecoder.Instance.Decode(ref reader, RlpBehaviors.SkipTypedWrapping)!;
    }

    /// <summary>Builds every payload as <see cref="Produce"/> does, used enough gas to improve on the empty block.</summary>
    private sealed class AggregatingProducer(FakeLeanProofVerifier verifier, DependencyProofCache cache, params Transaction[] transactions) : IBlockProducer
    {
        private int _builds;

        public int Builds => Volatile.Read(ref _builds);

        public Task<Block?> BuildBlock(BlockHeader? parentHeader = null, IBlockTracer? blockTracer = null, PayloadAttributes? payloadAttributes = null,
            IBlockProducer.Flags flags = IBlockProducer.Flags.None, CancellationToken cancellationToken = default)
        {
            if (flags.HasFlag(IBlockProducer.Flags.PrepareEmptyBlock)) return Task.FromResult<Block?>(Build.A.Block.TestObject);

            Interlocked.Increment(ref _builds);
            Block produced = Produce(DependencyProofAggregation.BuilderOnly, verifier, cancellationToken.CanBeCanceled, cache, transactions);
            produced.Header.GasUsed = 21_000;
            return Task.FromResult<Block?>(produced);
        }
    }

    /// <summary>Builds payloads of a proof-wrapper transaction and a complete one, retrying without the former as
    /// <see cref="AggregatedTxBlockProducer"/> does when its proof is not ready.</summary>
    private sealed class MempoolProducer(DependencyProofCache cache, AggregatedTxProduction production, Transaction aggregated, Transaction raw) : IBlockProducer
    {
        private int _builds;

        public int Builds => Volatile.Read(ref _builds);

        public Task<Block?> BuildBlock(BlockHeader? parentHeader = null, IBlockTracer? blockTracer = null, PayloadAttributes? payloadAttributes = null,
            IBlockProducer.Flags flags = IBlockProducer.Flags.None, CancellationToken cancellationToken = default)
        {
            if (flags.HasFlag(IBlockProducer.Flags.PrepareEmptyBlock)) return Task.FromResult<Block?>(Build.A.Block.TestObject);

            Interlocked.Increment(ref _builds);
            Block Block(params Transaction[] transactions) =>
                Build.A.Block.WithParent(parentHeader!).WithTimestamp(payloadAttributes!.Timestamp).WithTransactions(transactions).TestObject;

            Block produced = AggregatedTxProductionTests.Produce(cache, production, cancellationToken.CanBeCanceled, Block(aggregated, raw));
            if (production.NeedsRebuild(produced.Header))
                produced = AggregatedTxProductionTests.Produce(cache, production, cancellationToken.CanBeCanceled, Block(raw));

            produced.Header.GasUsed = 21_000UL * (ulong)produced.Transactions.Length;
            return Task.FromResult<Block?>(produced);
        }
    }

    private sealed class CapturingImprovementContextFactory(IBlockImprovementContextFactory inner) : IBlockImprovementContextFactory
    {
        private IBlockImprovementContext? _last;

        public IBlockImprovementContext? Last => Volatile.Read(ref _last);

        public IBlockImprovementContext StartBlockImprovementContext(Block? currentBestBlock, BlockHeader parentHeader, PayloadAttributes payloadAttributes,
            DateTimeOffset startDateTime, UInt256 currentBlockFees, SharedCancellationTokenSource cts) =>
            _last = inner.StartBlockImprovementContext(currentBestBlock, parentHeader, payloadAttributes, startDateTime, currentBlockFees, cts);
    }

    /// <summary>Runs the leanSPHINCS verifier precompile on <see cref="FakeLeanProofVerifier"/>, which no platform lacks.</summary>
    private sealed class FakeLeanSphincsPrecompileProvider(IPrecompileProvider inner, ILeanSphincsVerifier verifier) : IPrecompileProvider
    {
        private readonly FrozenDictionary<AddressAsKey, CodeInfo> _precompiles = new Dictionary<AddressAsKey, CodeInfo>(inner.GetPrecompiles())
        {
            [Eip8141Constants.LeanSphincsVerifierAddress] = new(new LeanSphincsVerifierPrecompile(verifier))
        }.ToFrozenDictionary();

        public FrozenDictionary<AddressAsKey, CodeInfo> GetPrecompiles() => _precompiles;
    }

    /// <summary>Hands block production the transactions of a test directly, as a pool would once they are admitted.</summary>
    private sealed class PendingTxSourceFactory(List<MempoolTransaction> pending) : IBlockProducerTxSourceFactory, ITxSource
    {
        public ITxSource Create() => this;

        public bool SupportsBlobs => false;

        public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit,
            PayloadAttributes? payloadAttributes = null, bool filterSource = false) => pending;
    }
}
