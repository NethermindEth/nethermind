// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Processing;

public class BlockDependencyProofTests
{
    private const byte Version = 0x7f;

    public enum Defect { HashMismatch, PastCeiling, PastVersionBound, UnknownVersion }

    [Test]
    public void Attach_hands_a_proof_matching_the_header_to_the_handler([Values] bool empty)
    {
        byte[] proof = empty ? [] : [Version, 0x01];
        Block block = BlockCommittingTo(proof);
        block.DependencyProof = proof;
        TestHandler handler = new();

        using IDisposable? attached = BlockDependencyProof.Attach(block, handler, trusted: false);

        Assert.That(handler.Attached, Is.SameAs(proof));
    }

    [Test]
    public void Attach_takes_a_missing_empty_proof_as_carried()
    {
        Block block = BlockCommittingTo([]);
        TestHandler handler = new();

        BlockDependencyProof.Attach(block, handler, trusted: false);

        Assert.That(handler.Attached, Is.Empty);
    }

    [Test]
    public void Attach_reaches_no_verdict_without_a_non_empty_proof_unless_trusted([Values] bool trusted)
    {
        Block block = BlockCommittingTo([Version, 0x01]);
        TestHandler handler = new();

        if (trusted)
        {
            BlockDependencyProof.Attach(block, handler, trusted: true);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(handler.Calls, Is.EqualTo(1));
                Assert.That(handler.Attached, Is.Null);
            }
        }
        else
        {
            Assert.That(() => BlockDependencyProof.Attach(block, handler, trusted: false), Throws.TypeOf<BlockDependencyProof.UnavailableException>());
            Assert.That(handler.Calls, Is.Zero);
        }
    }

    /// <summary>Every header but the hash mismatch's commits to another proof, so a proof refused on its size or version is
    /// refused before it is hashed.</summary>
    [TestCase(Defect.HashMismatch, BlockDependencyProof.HashMismatch)]
    [TestCase(Defect.PastCeiling, BlockDependencyProof.TooLarge)]
    [TestCase(Defect.PastVersionBound, BlockDependencyProof.TooLarge)]
    [TestCase(Defect.UnknownVersion, BlockDependencyProof.UnsupportedVersion)]
    public void Attach_refuses_a_proof_the_header_or_its_version_does_not_admit(Defect defect, string error)
    {
        TestHandler handler = new();
        byte[] proof = defect switch
        {
            Defect.PastCeiling => new byte[Eip8141Constants.MaxDependencyProofBytes + 1],
            Defect.PastVersionBound => Versioned(handler.MaxBytes + 1),
            Defect.UnknownVersion => [Version + 1, 0x01],
            _ => [Version, 0x01],
        };
        Block block = BlockCommittingTo([Version, 0x02]);
        block.DependencyProof = proof;

        Assert.That(() => BlockDependencyProof.Attach(block, handler, trusted: false),
            Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(error));
        Assert.That(handler.Calls, Is.Zero);
    }

    [Test]
    public void Attach_takes_a_trusted_proof_as_it_is()
    {
        byte[] proof = [Version, 0x02];
        Block block = BlockCommittingTo([Version, 0x01]);
        block.DependencyProof = proof;
        TestHandler handler = new();

        BlockDependencyProof.Attach(block, handler, trusted: true);

        Assert.That(handler.Attached, Is.SameAs(proof));
    }

    /// <summary>Without a handler a node reads only the empty proof, and reaches no verdict on any other.</summary>
    [Test]
    public void Attach_without_a_handler_reads_only_the_empty_proof([Values] bool empty)
    {
        byte[] proof = empty ? [] : [Version, 0x01];
        Block block = BlockCommittingTo(proof);
        block.DependencyProof = proof;

        if (empty)
        {
            Assert.That(BlockDependencyProof.Attach(block, null, trusted: false), Is.Null);
        }
        else
        {
            Assert.That(() => BlockDependencyProof.Attach(block, null, trusted: false),
                Throws.InstanceOf<InvalidOperationException>().And.Not.InstanceOf<InvalidBlockException>());
        }
    }

    [Test]
    public void Attach_skips_a_header_without_a_dependency_proof_hash()
    {
        Block block = Build.A.Block.TestObject;
        TestHandler handler = new();

        IDisposable? attached = BlockDependencyProof.Attach(block, handler, trusted: false);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(attached, Is.Null);
            Assert.That(handler.Calls, Is.Zero);
        }
    }

    [Test]
    public void Build_commits_the_header_to_the_handler_proof_or_the_empty_one([Values] bool withHandler)
    {
        Block block = Build.A.Block.TestObject;
        TestHandler? handler = withHandler ? new() : null;

        BlockDependencyProof.Build(block, handler);

        byte[] expected = withHandler ? [Version, 0x01] : [];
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

    private static byte[] Versioned(int length)
    {
        byte[] proof = new byte[length];
        proof[0] = Version;
        return proof;
    }

    private sealed class TestHandler : IDependencyProofHandler
    {
        public int Calls { get; private set; }
        public byte[]? Attached { get; private set; }

        public byte Version => BlockDependencyProofTests.Version;
        public int MaxBytes => 64;

        public IDisposable? Attach(Block block, byte[]? proof, bool trusted)
        {
            Calls++;
            Attached = proof;
            return null;
        }

        public byte[] Build(Block block) => [Version, 0x01];
    }
}
