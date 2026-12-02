// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.Tracing;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Processing;

public class DependencyProofBlockProcessorTests
{
    private static readonly IReleaseSpec Enabled = new OverridableReleaseSpec(Osaka.Instance) { IsDependencyProofEnabled = true };

    /// <summary>Without the fork that enables it, a block reaches the inner processor as it is, neither checked nor
    /// built.</summary>
    [Test]
    public void Block_before_the_dependency_proof_fork_passes_through([Values] bool producing)
    {
        TestHandler handler = new();
        InnerProcessor inner = new();
        Block block = Build.A.Block.TestObject;

        Processor(inner, handler, producing).ProcessOne(block, ProcessingOptions.None, NullBlockTracer.Instance, Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inner.Processed, Is.SameAs(block));
            Assert.That(block.Header.DependencyProofHash, Is.Null);
            Assert.That(handler.Events, Is.Empty);
        }
    }

    /// <summary>A validated block is readied before it executes and restored once its transactions have executed, before
    /// it is finalized.</summary>
    [Test]
    public void Validated_block_is_readied_until_its_transactions_have_executed()
    {
        TestHandler handler = new();
        InnerProcessor inner = new() { OnExecute = () => handler.Events.Add("executing"), OnFinalize = () => handler.Events.Add("finalizing") };

        Processor(inner, handler, producing: false).ProcessOne(BlockWithProof([0x01]), ProcessingOptions.None, NullBlockTracer.Instance, Enabled);

        Assert.That(handler.Events, Is.EqualTo(new[] { "attach", "executing", "restore", "finalizing" }));
    }

    /// <summary>A block that fails while executing is restored too.</summary>
    [Test]
    public void Validated_block_is_restored_when_processing_fails()
    {
        TestHandler handler = new();
        InnerProcessor inner = new() { OnExecute = static () => throw new InvalidOperationException("execution failed") };

        Assert.That(() => Processor(inner, handler, producing: false).ProcessOne(BlockWithProof([0x01]), ProcessingOptions.None, NullBlockTracer.Instance, Enabled),
            Throws.InvalidOperationException);
        Assert.That(handler.Events, Is.EqualTo(new[] { "attach", "restore" }));
    }

    /// <summary>A produced block commits to the proof built once its transactions have executed, before it is
    /// finalized, and is never readied.</summary>
    [Test]
    public void Produced_block_commits_to_the_proof_built_after_its_transactions()
    {
        TestHandler handler = new();
        InnerProcessor inner = new() { OnFinalize = () => handler.Events.Add("finalizing") };
        Block block = Build.A.Block.TestObject;

        Processor(inner, handler, producing: true).ProcessOne(block, ProcessingOptions.ProducingBlock, NullBlockTracer.Instance, Enabled);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(handler.Events, Is.EqualTo(new[] { "build", "finalizing" }));
            Assert.That(block.DependencyProof, Is.EqualTo(TestHandler.Proof));
            Assert.That(block.Header.DependencyProofHash, Is.EqualTo(Keccak.Compute(TestHandler.Proof)));
        }
    }

    private static DependencyProofBlockProcessor Processor(InnerProcessor inner, TestHandler handler, bool producing) =>
        new(inner, handler: handler, executor: producing
            ? Substitute.For<BlockProcessor.IBlockProductionTransactionsExecutor>()
            : Substitute.For<IBlockProcessor.IBlockTransactionsExecutor>());

    private static Block BlockWithProof(byte[] proof)
    {
        Block block = Build.A.Block.TestObject;
        block.Header.DependencyProofHash = Keccak.Compute(proof);
        block.DependencyProof = proof;
        return block;
    }

    /// <summary>Executes a block's transactions, raising <see cref="TransactionsExecuted"/>, then finalizes it, as
    /// <see cref="BlockProcessor"/> does.</summary>
    private sealed class InnerProcessor : IBlockProcessor
    {
        public Action? OnExecute { get; init; }
        public Action? OnFinalize { get; init; }
        public Block? Processed { get; private set; }

        public event Action<Block>? TransactionsExecuted;

        public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options, IBlockTracer blockTracer,
            IReleaseSpec spec, CancellationToken token = default)
        {
            Processed = suggestedBlock;
            OnExecute?.Invoke();
            TransactionsExecuted?.Invoke(suggestedBlock);
            OnFinalize?.Invoke();
            return (suggestedBlock, []);
        }
    }

    private sealed class TestHandler : IDependencyProofHandler
    {
        public static readonly byte[] Proof = [0x01];

        public List<string> Events { get; } = [];

        public bool IsActive(IReleaseSpec spec) => spec.IsDependencyProofEnabled;
        public int MaxBytes => 64;

        public IDisposable? Attach(Block block, byte[]? proof, bool trusted)
        {
            Events.Add("attach");
            return new Restore(Events);
        }

        public byte[] Build(Block block)
        {
            Events.Add("build");
            return Proof;
        }

        private sealed class Restore(List<string> events) : IDisposable
        {
            public void Dispose() => events.Add("restore");
        }
    }
}
