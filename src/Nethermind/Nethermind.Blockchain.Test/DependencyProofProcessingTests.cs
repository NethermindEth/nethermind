// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain.Blocks;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.Specs.Test;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test;

/// <summary>The EIP-8141 <c>dependency_proof</c> transport, with a proof version plugged in through
/// <see cref="IDependencyProofHandler"/> and without one.</summary>
public class DependencyProofProcessingTests
{
    public enum ProofDelivery { Carried, Tampered, Missing }

    /// <summary>Without the fork that enables it, a block neither builds nor checks a dependency proof, handler or not.</summary>
    [Test]
    public async Task Block_before_the_dependency_proof_fork_carries_none()
    {
        TestHandler handler = new();
        using BasicTestBlockchain chain = await CreateChain(WithDependencyProof(enabled: false), handler);

        Block block = await BuildChild(chain);
        BlockRemovedEventArgs result = await Suggest(chain, Received(block, block.DependencyProof));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.Header.DependencyProofHash, Is.Null);
            Assert.That(block.DependencyProof, Is.Null);
            Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.Success), result.Exception?.ToString());
            Assert.That(handler.Built + handler.Attached.Count, Is.Zero);
        }
    }

    /// <summary>With the fork but no handler, every block commits to the empty proof.</summary>
    [Test]
    public async Task Block_without_a_handler_commits_to_the_empty_proof()
    {
        using BasicTestBlockchain chain = await CreateChain(WithDependencyProof(), handler: null);

        Block block = await BuildChild(chain);
        BlockRemovedEventArgs result = await Suggest(chain, Received(block, null));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.DependencyProof, Is.Empty);
            Assert.That(block.Header.DependencyProofHash, Is.EqualTo(Keccak.OfAnEmptyString));
            Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.Success), result.Exception?.ToString());
        }
    }

    /// <summary>The registered handler builds the proof a produced block commits to, and a received block is judged on
    /// it: with it the block is processed and the proof stored, with one that does not match the header it is invalid,
    /// and without one it reaches no verdict and is never cached as bad.</summary>
    [Test]
    public async Task Block_is_judged_on_the_proof_its_handler_built([Values] ProofDelivery delivery)
    {
        TestHandler handler = new();
        using BasicTestBlockchain chain = await CreateChain(WithDependencyProof(), handler);
        Block block = await BuildChild(chain);
        Assume.That(block.DependencyProof, Is.EqualTo(TestHandler.ProofOf(block)), "precondition: the handler built the proof");

        byte[]? proof = delivery switch
        {
            ProofDelivery.Carried => block.DependencyProof,
            ProofDelivery.Tampered => [TestHandler.ProofVersion, 0xff],
            _ => null,
        };
        BlockRemovedEventArgs result = await Suggest(chain, Received(block, proof));

        IEnumerable<Block> badBlocks = chain.Container.Resolve<IBadBlockStore>().GetAll();
        using (Assert.EnterMultipleScope())
        {
            switch (delivery)
            {
                case ProofDelivery.Carried:
                    Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.Success), result.Exception?.ToString());
                    Assert.That(handler.Attached, Has.Member(block.DependencyProof));
                    Assert.That(handler.Restored, Is.EqualTo(handler.Attached.Count), "every readied block is restored");
                    Assert.That(chain.Container.Resolve<IDependencyProofStore>().Get(block.Number, block.Hash!), Is.EqualTo(block.DependencyProof));
                    break;
                case ProofDelivery.Tampered:
                    Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.ProcessingError));
                    Assert.That(badBlocks.Select(static b => b.Hash), Does.Contain(block.Hash));
                    break;
                default:
                    Assert.That(result.ProcessingResult, Is.EqualTo(ProcessingResult.Exception));
                    Assert.That(result.Exception, Is.TypeOf<BlockDependencyProof.UnavailableException>());
                    Assert.That(badBlocks, Is.Empty);
                    break;
            }
        }
    }

    private static IReleaseSpec WithDependencyProof(bool enabled = true) => new OverridableReleaseSpec(Eip8141Prototype.Instance) { IsDependencyProofEnabled = enabled };

    private static Task<BasicTestBlockchain> CreateChain(IReleaseSpec spec, TestHandler? handler) =>
        BasicTestBlockchain.Create(builder =>
        {
            builder.AddSingleton<ISpecProvider>(new TestSpecProvider(spec) { AllowTestChainOverride = false });
            if (handler is not null) builder.AddSingleton<IDependencyProofHandler>(handler);
        });

    private static async Task<Block> BuildChild(BasicTestBlockchain chain)
    {
        chain.Timestamper.Add(TimeSpan.FromSeconds(12));
        return (await chain.BlockProducer.BuildBlock(chain.BlockTree.Head!.Header))!;
    }

    /// <summary><paramref name="block"/> as a validating node receives it, with <paramref name="proof"/> beside it.</summary>
    private static Block Received(Block block, byte[]? proof) => new(block.Header, block.Body) { DependencyProof = proof };

    private static async Task<BlockRemovedEventArgs> Suggest(BasicTestBlockchain chain, Block block)
    {
        TaskCompletionSource<BlockRemovedEventArgs> removed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        chain.BlockProcessingQueue.BlockRemoved += (_, e) => { if (e.BlockHash == block.Hash) removed.TrySetResult(e); };
        Assert.That(chain.BlockTree.SuggestBlock(block), Is.EqualTo(AddBlockResult.Added));
        return await removed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>A proof version whose proof names its block's number, so a proof for another block does not prove it.</summary>
    private sealed class TestHandler : IDependencyProofHandler
    {
        public const byte ProofVersion = 0x7f;

        public int Built { get; private set; }
        public int Restored { get; private set; }
        public List<byte[]?> Attached { get; } = [];

        public byte Version => ProofVersion;
        public int MaxBytes => 64;

        public static byte[] ProofOf(Block block) => [ProofVersion, (byte)block.Number];

        public IDisposable? Attach(Block block, byte[]? proof, bool trusted)
        {
            if (proof is { Length: > 0 } && !proof.AsSpan().SequenceEqual(ProofOf(block))) throw new InvalidBlockException(block, "proof is for another block");
            Attached.Add(proof);
            return new Restore(this);
        }

        public byte[] Build(Block block)
        {
            Built++;
            return ProofOf(block);
        }

        private sealed class Restore(TestHandler handler) : IDisposable
        {
            public void Dispose() => handler.Restored++;
        }
    }
}
