// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Logging;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Taiko.BlockTransactionExecutors;
using Nethermind.Taiko.TaikoSpec;
using Nethermind.Taiko.ZkGas;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Taiko.Test;

/// <summary>
/// Unit tests for <see cref="BlockInvalidTxExecutor"/>:
/// <list type="bullet">
///   <item>Invalid transactions are silently dropped (world state rolled back).</item>
///   <item>Blob transactions are unconditionally skipped.</item>
///   <item>ZK gas block-limit: offending tx is rolled back and excluded,
///       <see cref="ZkGasMeter.IsLimitExceeded"/> is cleared. Only a tx that cannot fit after the anchor leaves the pool.</item>
///   <item>ZK gas enforcement is skipped without <c>ProcessingOptions.ProducingBlock</c>.</item>
/// </list>
/// </summary>
[TestFixture]
[Parallelizable(ParallelScope.All)]
public class BlockInvalidTxExecutorZkTests
{
    // ── helpers ───────────────────────────────────────────────────────────────

    /// <summary>Builds a minimal block containing the given transactions.</summary>
    private static Block MakeBlock(params Transaction[] txs) =>
        new BlockToProduce(Build.A.BlockHeader.WithNumber(1).TestObject, Array.ConvertAll(txs, static tx => (MempoolTransaction)tx), []);

    /// <summary>Builds a valid (non-blob) transaction stub with a given nonce (for uniqueness).</summary>
    private static Transaction MakeTx(ulong nonce = 0) =>
        Build.A.Transaction.WithSenderAddress(TestItem.AddressA).WithNonce(nonce).WithHash(TestItem.Keccaks[(int)nonce]).TestObject;

    /// <summary>Builds a blob transaction stub.</summary>
    private static Transaction MakeBlobTx() =>
        Build.A.Transaction.WithType(TxType.Blob).WithSenderAddress(TestItem.AddressA).TestObject;

    /// <summary>
    /// Creates a properly-initialised <see cref="BlockReceiptsTracer"/> for
    /// <paramref name="block"/>.
    /// </summary>
    private static BlockReceiptsTracer MakeReceiptsTracer(Block block)
    {
        BlockReceiptsTracer tracer = new();
        tracer.SetOtherTracer(NullBlockTracer.Instance);
        tracer.StartNewBlockTrace(block);
        return tracer;
    }

    /// <summary>Creates a <see cref="BlockExecutionContext"/> for the given block.</summary>
    private static BlockExecutionContext MakeBlockCtx(Block block) =>
        new(block.Header, Substitute.For<IReleaseSpec>());

    /// <summary>
    /// Spec provider that returns a Taiko release spec with <c>IsUnzenEnabled = true</c> for every
    /// query, so the producer-side ZK gas gate in <see cref="BlockInvalidTxExecutor"/> activates.
    /// </summary>
    private static ISpecProvider MakeUnzenSpecProvider()
    {
        ITaikoReleaseSpec spec = Substitute.For<ITaikoReleaseSpec>();
        spec.IsUnzenEnabled.Returns(true);
        ISpecProvider specProvider = Substitute.For<ISpecProvider>();
        specProvider.GetSpec(Arg.Any<ForkActivation>()).Returns(spec);
        return specProvider;
    }

    // ── invalid transactions ──────────────────────────────────────────────────

    /// <summary>
    /// A transaction for which Execute returns a failed result is silently dropped;
    /// only the anchor remains in the block.
    /// </summary>
    [Test]
    public void InvalidTx_IsDropped_AndDoesNotAppearInBlock()
    {
        Transaction anchor = MakeTx(0);
        Transaction bad = MakeTx(1);
        Block block = MakeBlock(anchor, bad);

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(anchor, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);
        txProcessor.Execute(bad, Arg.Any<ITxTracer>()).Returns(TransactionResult.MalformedTransaction);

        BlockReceiptsTracer receiptsTracer = MakeReceiptsTracer(block);

        BlockInvalidTxExecutor executor = new(txProcessor, Substitute.For<IWorldState>(),
            Substitute.For<ITxPool>(), LimboLogs.Instance, new TestSingleReleaseSpecProvider(London.Instance), Always.Valid, Substitute.For<IEthereumEcdsa>());
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);

        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        Assert.That(block.Transactions[0], Is.SameAs(anchor));
    }

    [TestCase(ProcessingOptions.ProducingBlock, false, TestName = "IllFormedTx_WhenProducing_IsDroppedWithoutExecution")]
    [TestCase(ProcessingOptions.None, true, TestName = "IllFormedTx_WhenNotProducing_IsLeftToBlockValidator")]
    [TestCase(ProcessingOptions.EthereumMerge, true, TestName = "IllFormedTx_WhenValidatingPayload_IsLeftToBlockValidator")]
    public void IllFormedTx_IsDroppedOnlyWhenProducing(ProcessingOptions processingOptions, bool expectKept)
    {
        Transaction anchor = MakeTx(0);
        Transaction tipAboveFeeCap = Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(TestBlockchainIds.ChainId)
            .WithNonce(1).WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(2).SignedAndResolved().TestObject;
        Transaction wellFormed = Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(TestBlockchainIds.ChainId)
            .WithNonce(1).WithMaxFeePerGas(2).WithMaxPriorityFeePerGas(1).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Block block = MakeBlock(anchor, tipAboveFeeCap, wellFormed);

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);

        using IContainer container = BuildProductionContainer(London.Instance, txProcessor);
        using ILifetimeScope scope = container.BeginLifetimeScope();
        BlockInvalidTxExecutor executor = scope.Resolve<BlockInvalidTxExecutor>();
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, processingOptions, MakeReceiptsTracer(block), CancellationToken.None);

        Transaction[] expected = expectKept ? [anchor, tipAboveFeeCap, wellFormed] : [anchor, wellFormed];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Is.EqualTo(expected), "only a block being produced leaves out an ill-formed transaction");
            txProcessor.Received(expectKept ? 1 : 0).Execute(tipAboveFeeCap, Arg.Any<ITxTracer>());
        }
    }

    [Test]
    public void SelfTransferBelowNonSelfIntrinsicGas_WhenProducing_IsKeptAfterSenderRecovery()
    {
        Transaction anchor = MakeTx(0);
        Transaction selfTransfer = Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(TestBlockchainIds.ChainId)
            .WithTo(TestItem.AddressA).WithValue(1).WithGasLimit(15_000).WithMaxFeePerGas(2).WithMaxPriorityFeePerGas(1)
            .Signed(new EthereumEcdsa(TestBlockchainIds.ChainId), TestItem.PrivateKeyA).TestObject;
        Block block = MakeBlock(anchor, selfTransfer);

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);

        using IContainer container = BuildProductionContainer(Amsterdam.Instance, txProcessor);
        using ILifetimeScope scope = container.BeginLifetimeScope();
        BlockInvalidTxExecutor executor = scope.Resolve<BlockInvalidTxExecutor>();
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, MakeReceiptsTracer(block), CancellationToken.None);

        Transaction[] expected = [anchor, selfTransfer];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Is.EqualTo(expected));
            Assert.That(selfTransfer.SenderAddress, Is.EqualTo(TestItem.AddressA));
        }
    }

    [Test]
    public void SenderIndependentFailure_WhenProducing_IsDroppedWithoutSenderRecovery()
    {
        Transaction anchor = MakeTx(0);
        Transaction tipAboveFeeCap = Build.A.Transaction.WithType(TxType.EIP1559).WithChainId(TestBlockchainIds.ChainId)
            .WithTo(TestItem.AddressB).WithGasLimit(100_000).WithMaxFeePerGas(1).WithMaxPriorityFeePerGas(2)
            .Signed(new EthereumEcdsa(TestBlockchainIds.ChainId), TestItem.PrivateKeyA).TestObject;
        Block block = MakeBlock(anchor, tipAboveFeeCap);

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);

        using IContainer container = BuildProductionContainer(Amsterdam.Instance, txProcessor);
        using ILifetimeScope scope = container.BeginLifetimeScope();
        BlockInvalidTxExecutor executor = scope.Resolve<BlockInvalidTxExecutor>();
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, MakeReceiptsTracer(block), CancellationToken.None);

        Transaction[] expected = [anchor];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions, Is.EqualTo(expected));
            Assert.That(tipAboveFeeCap.SenderAddress, Is.Null);
        }
    }

    private static IContainer BuildProductionContainer(IReleaseSpec spec, ITransactionProcessorAdapter txProcessor) => new ContainerBuilder()
        .AddModule(new TestNethermindModule(spec))
        .AddSingleton(Substitute.For<IBlockFinder>())
        .AddModule(new TaikoModule())
        .AddSingleton(Substitute.For<IBlockhashProvider>())
        .AddSingleton<ISpecProvider>(new TestSingleReleaseSpecProvider(spec))
        .AddSingleton(Substitute.For<IL1OriginStore>())
        .AddSingleton(Substitute.For<IEngineRequestsTracker>())
        .AddSingleton(txProcessor)
        .AddSingleton(Substitute.For<IWorldState>())
        .AddSingleton(Substitute.For<ITxPool>())
        .AddScoped<BlockInvalidTxExecutor>()
        .Build();

    /// <summary>
    /// When a transaction execution fails, the world state snapshot taken before
    /// the call is restored, preventing partial state writes.
    /// </summary>
    [Test]
    public void InvalidTx_WorldStateRestored()
    {
        Transaction anchor = MakeTx(0);
        Transaction bad = MakeTx(1);
        Block block = MakeBlock(anchor, bad);

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(anchor, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);
        txProcessor.Execute(bad, Arg.Any<ITxTracer>()).Returns(TransactionResult.MalformedTransaction);

        IWorldState worldState = Substitute.For<IWorldState>();
        BlockReceiptsTracer receiptsTracer = MakeReceiptsTracer(block);

        BlockInvalidTxExecutor executor = new(txProcessor, worldState, Substitute.For<ITxPool>(), LimboLogs.Instance, new TestSingleReleaseSpecProvider(London.Instance), Always.Valid, Substitute.For<IEthereumEcdsa>());
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);

        worldState.Received().Restore(Arg.Any<Snapshot>());
    }

    // ── blob transaction skipping ─────────────────────────────────────────────

    /// <summary>
    /// Blob transactions are unconditionally skipped and do not appear in the output.
    /// </summary>
    [Test]
    public void BlobTx_IsSkipped_Unconditionally()
    {
        Transaction anchor = MakeTx(0);
        Transaction blob = MakeBlobTx();
        Block block = MakeBlock(anchor, blob);

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(anchor, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);

        BlockReceiptsTracer receiptsTracer = MakeReceiptsTracer(block);

        BlockInvalidTxExecutor executor = new(txProcessor, Substitute.For<IWorldState>(),
            Substitute.For<ITxPool>(), LimboLogs.Instance, new TestSingleReleaseSpecProvider(London.Instance), Always.Valid, Substitute.For<IEthereumEcdsa>());
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);

        txProcessor.DidNotReceive().Execute(blob, Arg.Any<ITxTracer>());
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
    }

    // ── ZK gas rollback ───────────────────────────────────────────────────────

    /// <summary>
    /// When a transaction exceeds the ZK gas block limit, it is rolled back, excluded
    /// from the block, and <see cref="ZkGasMeter.IsLimitExceeded"/> is cleared by the
    /// call to <see cref="ZkGasMeter.CancelTransaction"/>.
    /// </summary>
    [Test]
    public void ZkGasLimit_Exceeded_TxRolledBack_IsLimitExceededCleared()
    {
        Transaction anchor = MakeTx(0);
        Transaction overLimit = MakeTx(1);
        Block block = MakeBlock(anchor, overLimit);

        ZkGasMeterHolder holder = new();
        ZkGasMeter meter = new();
        holder.Meter = meter;

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(anchor, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);
        txProcessor.Execute(overLimit, Arg.Any<ITxTracer>()).Returns(ci =>
        {
            meter.ChargeOpcode(0xac, ulong.MaxValue / ushort.MaxValue);
            return TransactionResult.Ok;
        });

        IWorldState worldState = Substitute.For<IWorldState>();
        BlockReceiptsTracer receiptsTracer = MakeReceiptsTracer(block);

        BlockInvalidTxExecutor executor = new(txProcessor, worldState, Substitute.For<ITxPool>(), LimboLogs.Instance, MakeUnzenSpecProvider(), Always.Valid, Substitute.For<IEthereumEcdsa>(), holder);
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);

        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Transactions[0], Is.SameAs(anchor));
            Assert.That(meter.IsLimitExceeded, Is.False, "IsLimitExceeded must not leak after rollback");
        }
        worldState.Received().Restore(Arg.Any<Snapshot>());
    }

    /// <summary>
    /// After a ZK-gas-exceeded tx is expelled the loop breaks: subsequent
    /// transactions in the block are never attempted.
    /// </summary>
    [Test]
    public void ZkGasLimit_Exceeded_BreaksLoop_SubsequentTxNotProcessed()
    {
        Transaction anchor = MakeTx(0);
        Transaction overLimit = MakeTx(1);
        Transaction subsequent = MakeTx(2);
        Block block = MakeBlock(anchor, overLimit, subsequent);

        ZkGasMeterHolder holder = new();
        ZkGasMeter meter = new();
        holder.Meter = meter;

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(anchor, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);
        txProcessor.Execute(overLimit, Arg.Any<ITxTracer>()).Returns(ci =>
        {
            meter.ChargeOpcode(0xac, ulong.MaxValue / ushort.MaxValue);
            return TransactionResult.Ok;
        });
        txProcessor.Execute(subsequent, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);

        BlockReceiptsTracer receiptsTracer = MakeReceiptsTracer(block);

        BlockInvalidTxExecutor executor = new(txProcessor, Substitute.For<IWorldState>(),
            Substitute.For<ITxPool>(), LimboLogs.Instance, MakeUnzenSpecProvider(), Always.Valid, Substitute.For<IEthereumEcdsa>(), holder);
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);

        txProcessor.DidNotReceive().Execute(subsequent, Arg.Any<ITxTracer>());
    }

    [TestCase(10UL, false, 1, 1)]
    [TestCase(10UL, true, 1, 1)]
    [TestCase(11UL, true, 2, 1)]
    [TestCase(11UL, true, 1, 0)]
    public void ZkGasLimit_Removes_only_transactions_exceeding_the_post_anchor_budget(ulong limit, bool includeEarlierTx, int charges, int removals)
    {
        Transaction anchor = MakeTx(0);
        Transaction earlier = MakeTx(1);
        Transaction overLimit = MakeTx(includeEarlierTx ? 2UL : 1UL);
        Block block = includeEarlierTx ? MakeBlock(anchor, earlier, overLimit) : MakeBlock(anchor, overLimit);

        ZkGasMeterHolder holder = new();
        ZkGasBlockTracer zkTracer = new(NullBlockTracer.Instance, holder, limit, txIntrinsicZkGas: 1, opcodeMultipliers: new ushort[] { 0, 1 });
        using BlockReceiptsTracer receiptsTracer = new();
        receiptsTracer.SetOtherTracer(zkTracer);
        receiptsTracer.StartNewBlockTrace(block);

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(Arg.Any<Transaction>(), Arg.Any<ITxTracer>()).Returns(ci =>
        {
            // Each transaction costs one intrinsic unit. Both nine-unit charges can be rejected independently.
            if (ci.Arg<Transaction>() == overLimit)
            {
                for (int i = 0; i < charges; i++)
                {
                    zkTracer.Meter.ChargeOpcode(0x01, 9);
                }
            }

            return TransactionResult.Ok;
        });

        ITxPool txPool = Substitute.For<ITxPool>();

        BlockInvalidTxExecutor executor = new(txProcessor, Substitute.For<IWorldState>(), txPool, LimboLogs.Instance, MakeUnzenSpecProvider(), Always.Valid, Substitute.For<IEthereumEcdsa>(), holder);
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);

        Assert.That(block.Transactions, Has.Length.EqualTo(includeEarlierTx ? 2 : 1));
        txPool.Received(removals).RemoveTransaction(overLimit.Hash);
        txPool.DidNotReceive().RemoveTransaction(anchor.Hash);
        if (includeEarlierTx) txPool.DidNotReceive().RemoveTransaction(earlier.Hash);
    }

    // ── ZK enforcement disabled during validation ─────────────────────────────

    /// <summary>
    /// Without <c>ProcessingOptions.ProducingBlock</c>, ZK gas enforcement is disabled.
    /// Both transactions are executed even though <see cref="ZkGasMeter.IsLimitExceeded"/>
    /// would be set during tx2.
    /// </summary>
    [Test]
    public void ZkGas_NotEnforced_WhenNotProducingBlock([Values(ProcessingOptions.None, ProcessingOptions.EthereumMerge)] ProcessingOptions options)
    {
        Transaction anchor = MakeTx(0);
        Transaction tx2 = MakeTx(1);
        Block block = MakeBlock(anchor, tx2);

        ZkGasMeterHolder holder = new();
        ZkGasMeter meter = new();
        holder.Meter = meter;

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(anchor, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);
        txProcessor.Execute(tx2, Arg.Any<ITxTracer>()).Returns(ci =>
        {
            meter.ChargeOpcode(0xac, ulong.MaxValue / ushort.MaxValue);
            return TransactionResult.Ok;
        });

        BlockReceiptsTracer receiptsTracer = MakeReceiptsTracer(block);

        BlockInvalidTxExecutor executor = new(txProcessor, Substitute.For<IWorldState>(),
            Substitute.For<ITxPool>(), LimboLogs.Instance, new TestSingleReleaseSpecProvider(London.Instance), Always.Valid, Substitute.For<IEthereumEcdsa>(), holder);
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, options, receiptsTracer, CancellationToken.None);

        Assert.That(block.Transactions, Has.Length.EqualTo(2));
        txProcessor.Received(1).Execute(tx2, Arg.Any<ITxTracer>());
    }

    // ── post-execute limit break ──────────────────────────────────────────────

    /// <summary>
    /// When the anchor itself causes <see cref="ZkGasMeter.IsLimitExceeded"/> to be set,
    /// the anchor is preserved (it is mandatory and cannot be evicted), but subsequent
    /// transactions are skipped via the pre-loop guard at the next iteration.
    /// This mirrors alethia-reth (<c>!is_anchor_transaction</c> clause in
    /// <c>try_execute_filtered</c>, <c>crates/block/src/executor.rs</c>): the anchor
    /// must always survive so that <c>TaikoBlockValidator</c> does not silently reject
    /// the block for missing it. The block-level ZK gas check in
    /// <see cref="TaikoBlockProcessor"/> will surface the misconfiguration during
    /// validation.
    /// </summary>
    [Test]
    public void ZkGasExceededByAnchor_AnchorPreserved_Tx2NeverExecuted()
    {
        Transaction anchor = MakeTx(0);
        Transaction tx2 = MakeTx(1);
        Block block = MakeBlock(anchor, tx2);

        ZkGasMeterHolder holder = new();
        ZkGasMeter meter = new();
        holder.Meter = meter;

        ITransactionProcessorAdapter txProcessor = Substitute.For<ITransactionProcessorAdapter>();
        txProcessor.Execute(anchor, Arg.Any<ITxTracer>()).Returns(ci =>
        {
            meter.ChargeOpcode(0xac, ulong.MaxValue / ushort.MaxValue);
            return TransactionResult.Ok;
        });
        txProcessor.Execute(tx2, Arg.Any<ITxTracer>()).Returns(TransactionResult.Ok);

        IWorldState worldState = Substitute.For<IWorldState>();
        ITxPool txPool = Substitute.For<ITxPool>();
        BlockReceiptsTracer receiptsTracer = MakeReceiptsTracer(block);

        BlockInvalidTxExecutor executor = new(txProcessor, worldState, txPool, LimboLogs.Instance, MakeUnzenSpecProvider(), Always.Valid, Substitute.For<IEthereumEcdsa>(), holder);
        executor.SetBlockExecutionContext(MakeBlockCtx(block));

        executor.ProcessTransactions(block, ProcessingOptions.ProducingBlock, receiptsTracer, CancellationToken.None);

        // Anchor is preserved.
        Assert.That(block.Transactions, Has.Length.EqualTo(1));
        Assert.That(block.Transactions[0], Is.SameAs(anchor));

        // tx2 is never attempted (pre-loop guard at i == 1 fires).
        txProcessor.DidNotReceive().Execute(tx2, Arg.Any<ITxTracer>());

        // Anchor must NOT be removed from the pool nor rolled back from state.
        txPool.DidNotReceive().RemoveTransaction(anchor.Hash);
        worldState.DidNotReceive().Restore(Arg.Any<Snapshot>());
    }
}
