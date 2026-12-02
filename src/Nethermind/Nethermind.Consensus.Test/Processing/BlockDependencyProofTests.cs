// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Processing;

public class BlockDependencyProofTests
{
    private static readonly IReleaseSpec Spec = Osaka.Instance;

    public enum Defect { HashMismatch, PastCeiling, PastHandlerBound }

    [Test]
    public void Attach_hands_a_proof_matching_the_header_to_the_handler([Values] bool empty)
    {
        byte[] proof = empty ? [] : [0x01];
        Block block = BlockCommittingTo(proof);
        block.DependencyProof = proof;
        TestHandler handler = new();

        using IDisposable? attached = BlockDependencyProof.Attach(block, handler, Spec, trusted: false);

        Assert.That(handler.Attached, Is.SameAs(proof));
    }

    [Test]
    public void Attach_takes_a_missing_empty_proof_as_carried()
    {
        Block block = BlockCommittingTo([]);
        TestHandler handler = new();

        BlockDependencyProof.Attach(block, handler, Spec, trusted: false);

        Assert.That(handler.Attached, Is.Empty);
    }

    [Test]
    public void Attach_reaches_no_verdict_without_a_non_empty_proof_unless_trusted([Values] bool trusted)
    {
        Block block = BlockCommittingTo([0x01]);
        TestHandler handler = new();

        if (trusted)
        {
            BlockDependencyProof.Attach(block, handler, Spec, trusted: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(handler.Calls, Is.EqualTo(1));
                Assert.That(handler.Attached, Is.Null);
            }
        }
        else
        {
            Assert.That(() => BlockDependencyProof.Attach(block, handler, Spec, trusted: false), Throws.TypeOf<BlockDependencyProof.UnavailableException>());
            Assert.That(handler.Calls, Is.Zero);
        }
    }

    /// <summary>Every header but the hash mismatch's commits to another proof, so a proof refused on its size is refused
    /// before it is hashed.</summary>
    [TestCase(Defect.HashMismatch, BlockDependencyProof.HashMismatch)]
    [TestCase(Defect.PastCeiling, BlockDependencyProof.TooLarge)]
    [TestCase(Defect.PastHandlerBound, BlockDependencyProof.TooLarge)]
    public void Attach_refuses_a_proof_the_header_or_the_active_handler_does_not_admit(Defect defect, string error)
    {
        TestHandler handler = new();
        byte[] proof = defect switch
        {
            Defect.PastCeiling => new byte[Eip8141Constants.MaxDependencyProofBytes + 1],
            Defect.PastHandlerBound => new byte[handler.MaxBytes + 1],
            _ => [0x01],
        };
        Block block = BlockCommittingTo([0x02]);
        block.DependencyProof = proof;

        Assert.That(() => BlockDependencyProof.Attach(block, handler, Spec, trusted: false),
            Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(error));
        Assert.That(handler.Calls, Is.Zero);
    }

    [Test]
    public void Attach_takes_a_trusted_proof_as_it_is()
    {
        byte[] proof = [0x02];
        Block block = BlockCommittingTo([0x01]);
        block.DependencyProof = proof;
        TestHandler handler = new();

        BlockDependencyProof.Attach(block, handler, Spec, trusted: true);

        Assert.That(handler.Attached, Is.SameAs(proof));
    }

    /// <summary>Without a handler active for the fork a node reads only the empty proof, and reaches no verdict on any
    /// other.</summary>
    [Test]
    public void Attach_without_an_active_handler_reads_only_the_empty_proof([Values] bool empty, [Values] bool registered)
    {
        byte[] proof = empty ? [] : [0x01];
        Block block = BlockCommittingTo(proof);
        block.DependencyProof = proof;
        TestHandler? handler = registered ? new(active: false) : null;

        if (empty)
        {
            Assert.That(BlockDependencyProof.Attach(block, handler, Spec, trusted: false), Is.Null);
        }
        else
        {
            Assert.That(() => BlockDependencyProof.Attach(block, handler, Spec, trusted: false),
                Throws.InstanceOf<InvalidOperationException>().And.Not.InstanceOf<InvalidBlockException>());
        }

        Assert.That(handler?.Calls ?? 0, Is.Zero);
    }

    /// <summary>A handler inactive for the fork does not narrow the transport's bound.</summary>
    [Test]
    public void Attach_bounds_the_proof_by_the_handler_only_while_it_is_active([Values] bool active)
    {
        TestHandler handler = new(active);
        byte[] proof = new byte[handler.MaxBytes + 1];
        Block block = BlockCommittingTo(proof);
        block.DependencyProof = proof;

        Assert.That(() => BlockDependencyProof.Attach(block, handler, Spec, trusted: false),
            active
                ? Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(BlockDependencyProof.TooLarge)
                : Throws.InstanceOf<InvalidOperationException>().And.Not.InstanceOf<InvalidBlockException>());
    }

    [Test]
    public void Attach_skips_a_header_without_a_dependency_proof_hash()
    {
        Block block = Build.A.Block.TestObject;
        TestHandler handler = new();

        IDisposable? attached = BlockDependencyProof.Attach(block, handler, Spec, trusted: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attached, Is.Null);
            Assert.That(handler.Calls, Is.Zero);
        }
    }

    [Test]
    public void Build_commits_the_header_to_the_active_handler_proof_or_the_empty_one([Values] bool withHandler, [Values] bool active)
    {
        Block block = Build.A.Block.TestObject;
        TestHandler? handler = withHandler ? new(active) : null;

        BlockDependencyProof.Build(block, handler, Spec);

        byte[] expected = withHandler && active ? [0x01] : [];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.DependencyProof, Is.EqualTo(expected));
            Assert.That(block.Header.DependencyProofHash, Is.EqualTo(Keccak.Compute(expected)));
        }
    }

    private static Block BlockCommittingTo(byte[] proof)
    {
        Block block = Build.A.Block.TestObject;
        block.Header.DependencyProofHash = Keccak.Compute(proof);
        return block;
    }

    private sealed class TestHandler(bool active = true) : IDependencyProofHandler
    {
        public int Calls { get; private set; }
        public byte[]? Attached { get; private set; }

        public bool IsActive(IReleaseSpec spec) => active;
        public int MaxBytes => 64;

        public IDisposable? Attach(Block block, byte[]? proof, bool trusted)
        {
            Calls++;
            Attached = proof;
            return null;
        }

        public byte[] Build(Block block) => [0x01];
    }
}
