// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Blockchain.Blocks;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Core.Test;
using Nethermind.Serialization.Rlp;
using Nethermind.Core.Specs;
using Nethermind.Specs.Forks;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Processing;

/// <summary>The EIP-8141 block <c>dependency_proof</c>: its encoding, how it re-joins the block's segregated proof frames,
/// and the checks a block is held to before its transactions run.</summary>
public class FrameTxDependencyProofTests
{
    private static readonly FrameTxDependencyProof Handler = new();
    private static readonly IReleaseSpec Spec = Eip8141Prototype.Instance;

    [Test]
    public void Encode_NoProofs_IsTheEmptyProof() =>
        Assert.That(FrameTxDependencyProof.Encode([]), Is.Empty);

    [Test]
    public void TryDecode_TheEmptyProof_ListsNoProofs()
    {
        bool decoded = FrameTxDependencyProof.TryDecode([], out byte[][] proofs);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded, Is.True);
            Assert.That(proofs, Is.Empty);
        }
    }

    [Test]
    public void Encode_IsTheBareProofList()
    {
        byte[][] proofs = [[1, 2, 3], [], [0xff]];

        byte[] dependencyProof = FrameTxDependencyProof.Encode(Array.ConvertAll(proofs, static proof => (ReadOnlyMemory<byte>)proof));

        using (Assert.EnterMultipleScope())
        {
            // [0x010203, 0x, 0xff] as an RLP list: 0x83 010203, 0x80, 0x81 ff, with no version byte.
            Assert.That(dependencyProof, Is.EqualTo(new byte[] { 0xc7, 0x83, 0x01, 0x02, 0x03, 0x80, 0x81, 0xff }));
            Assert.That(FrameTxDependencyProof.TryDecode(dependencyProof, out byte[][] decoded), Is.True);
            Assert.That(decoded, Is.EqualTo(proofs));
        }
    }

    [TestCase(new byte[] { 0xc0 }, TestName = "TryDecode_AnEmptyList_IsRefused")]
    [TestCase(new byte[] { 0x00, 0xc1, 0x80 }, TestName = "TryDecode_AVersionByte_IsRefused")]
    [TestCase(new byte[] { 0xc1, 0x80, 0x80 }, TestName = "TryDecode_BytesAfterTheList_AreRefused")]
    [TestCase(new byte[] { 0xc2, 0x80 }, TestName = "TryDecode_ATruncatedList_IsRefused")]
    public void TryDecode_Malformed_IsRefused(byte[] dependencyProof) =>
        Assert.That(FrameTxDependencyProof.TryDecode(dependencyProof, out _), Is.False);

    /// <summary>The proof lists the segregated proofs in block order, readable proofs staying in their transactions,
    /// with no deduplication.</summary>
    [Test]
    public void Build_CarriesEverySegregatedProofInBlockOrderAndCommitsTheHeaderToIt()
    {
        TxFrame digestProof = FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1);
        Transaction first = FrameTxWith(TestItem.AddressA, digestProof, Readable(), FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, 2));
        Transaction second = FrameTxWith(TestItem.AddressB, digestProof);
        Transaction proofless = FrameTxWith(TestItem.AddressC);
        Block block = Build.A.Block.WithTransactions(first, second, proofless).TestObject;

        BuildProof(block);

        byte[][] expected = [digestProof.Proof.ToArray(), first.Frames![2].Proof.ToArray(), digestProof.Proof.ToArray()];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(FrameTxDependencyProof.TryDecode(block.DependencyProof!, out byte[][] proofs), Is.True);
            Assert.That(proofs, Is.EqualTo(expected));
            Assert.That(block.Header.DependencyProofHash, Is.EqualTo(Keccak.Compute(block.DependencyProof!)));
        }
    }

    [Test]
    public void Build_BlockWithoutSegregatedProofs_CommitsToTheEmptyProof()
    {
        Block block = Build.A.Block.WithTransactions(FrameTxWith(TestItem.AddressA, Readable())).TestObject;

        BuildProof(block);

        Assert.That(block.Header.DependencyProofHash, Is.EqualTo(Keccak.OfAnEmptyString));
    }

    [Test]
    public void Build_TransactionWithoutItsProofs_IsRefused()
    {
        Block block = Build.A.Block.WithTransactions(Stripped(FrameTxWith(TestItem.AddressA, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1)))).TestObject;

        Assert.That(() => BuildProof(block),
            Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(FrameTxDependencyProof.MissingProof));
    }

    [Test]
    public void Attach_RejoinsEachStrippedFrameWithItsProof()
    {
        Block produced = ProducedBlock();
        Block received = ReceivedCopy(produced);

        Attach(received);

        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < received.Transactions.Length; i++)
            {
                Transaction expected = produced.Transactions[i];
                Transaction actual = received.Transactions[i];
                Assert.That(FrameTxValidation.HasStrippedProof(actual), Is.False, $"transaction {i}");
                Assert.That(actual.Hash, Is.EqualTo(expected.Hash), $"transaction {i} hash");
                Assert.That(FrameTxSigHash.ComputeInlineHash(actual), Is.EqualTo(FrameTxSigHash.ComputeInlineHash(expected)), $"transaction {i} proofs");
            }
        }
    }

    /// <summary>Sender recovery runs before the proofs are re-joined, so the re-joined secp256k1 proof frames have their
    /// signers recovered here, off the execution thread.</summary>
    [Test]
    public void Attach_RecoversTheSignersOfTheRejoinedSecp256k1Proofs()
    {
        Block received = ReceivedCopy(ProducedBlock());

        using IDisposable attached = BlockDependencyProof.Attach(
            received, new FrameTxDependencyProof(new EthereumEcdsa(BlockchainIds.GenericNonRealNetwork)), Spec, trusted: false);

        TxFrame frame = received.Transactions[0].Frames![0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frame.TryGetSecp256k1Recovery(new ValueHash256(frame.GetProofMsg()), out Address signer), Is.True);
            Assert.That(signer, Is.EqualTo(TestItem.PrivateKeyB.Address));
        }
    }

    /// <summary>A frame that still carries its proof, as in a block the node produced, takes the block's proof once its
    /// length and digest match.</summary>
    [Test]
    public void Attach_FrameStillCarryingItsProof_TakesTheBlocksProof()
    {
        Block produced = ProducedBlock();
        string expected = Convert.ToHexString(produced.Transactions[0].Frames![0].Proof.Span);

        Attach(produced);

        Assert.That(Convert.ToHexString(produced.Transactions[0].Frames![0].Proof.Span), Is.EqualTo(expected));
    }

    public enum ProofDefect { HashMismatch, TooLarge, ProofMissing, ProofExtra, ProofLength, CommittedDigest, NonEmptyWithoutSegregatedProofs, Malformed }

    [TestCase(ProofDefect.HashMismatch, BlockDependencyProof.HashMismatch)]
    [TestCase(ProofDefect.TooLarge, BlockDependencyProof.TooLarge)]
    [TestCase(ProofDefect.ProofMissing, FrameTxDependencyProof.ProofCountMismatch)]
    [TestCase(ProofDefect.ProofExtra, FrameTxDependencyProof.ProofCountMismatch)]
    [TestCase(ProofDefect.ProofLength, FrameTxDependencyProof.ProofMismatch)]
    [TestCase(ProofDefect.CommittedDigest, FrameTxDependencyProof.ProofMismatch)]
    [TestCase(ProofDefect.NonEmptyWithoutSegregatedProofs, FrameTxDependencyProof.ProofCountMismatch)]
    [TestCase(ProofDefect.Malformed, FrameTxDependencyProof.Malformed)]
    public void Attach_ProofThatDoesNotFit_InvalidatesTheBlockAndLeavesItUntouched(ProofDefect defect, string expectedError)
    {
        Block received = ReceivedCopy(ProducedBlock());
        byte[][] proofs = ProofsOf(received.DependencyProof!);
        byte[] dependencyProof = defect switch
        {
            ProofDefect.TooLarge => new byte[Eip8141Constants.MaxDependencyProofBytes + 1],
            ProofDefect.ProofMissing => Encode(proofs[..^1]),
            ProofDefect.ProofExtra => Encode([.. proofs, proofs[0]]),
            ProofDefect.ProofLength => Encode([proofs[0][..^1], .. proofs[1..]]),
            // The second proof is the committed one.
            ProofDefect.CommittedDigest => Encode([proofs[0], Flipped(proofs[1]), .. proofs[2..]]),
            ProofDefect.Malformed => [0xc2, 0x80],
            _ => received.DependencyProof!,
        };

        if (defect == ProofDefect.NonEmptyWithoutSegregatedProofs)
        {
            received = Build.A.Block.WithTransactions(FrameTxWith(TestItem.AddressA, Readable())).TestObject;
            dependencyProof = Encode([[1]]);
        }

        received.DependencyProof = dependencyProof;
        received.Header.DependencyProofHash = defect == ProofDefect.HashMismatch ? Keccak.Zero : Keccak.Compute(dependencyProof);

        Assert.That(() => Attach(received),
            Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(expectedError));
        Assert.That(received.Transactions[0].Frames![0].IsProofStripped || defect == ProofDefect.NonEmptyWithoutSegregatedProofs, Is.True);
    }

    /// <summary>The sum of the segregated proof frames' execution limits is bounded by the block gas limit before any
    /// verifier runs.</summary>
    [TestCase(0UL, false)]
    [TestCase(1UL, true)]
    public void Attach_VerifierGasPastTheBlockGasLimit_InvalidatesTheBlock(ulong excess, bool expectedInvalid)
    {
        Block received = ReceivedCopy(ProducedBlock());
        ulong segregatedGas = 0;
        foreach (Transaction tx in received.Transactions)
        {
            foreach (TxFrame frame in tx.Frames ?? [])
            {
                if (frame.IsProofSegregated) segregatedGas += frame.ExecutionGasLimit;
            }
        }

        received.Header.GasLimit = segregatedGas - excess;

        if (expectedInvalid)
        {
            Assert.That(() => Attach(received),
                Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(FrameTxDependencyProof.VerifierGasExceedsBlockGasLimit));
        }
        else
        {
            Assert.That(() => Attach(received), Throws.Nothing);
        }
    }

    /// <summary>The proofs a dependency proof lists are counted against the block's segregated proof frames before any
    /// is decoded, so a proof listing far more allocates nothing for them.</summary>
    [Test]
    public void Attach_ProofListingMoreProofsThanFrames_IsRefusedWithoutDecodingThem()
    {
        const int listed = 1 << 20;
        Block received = ReceivedCopy(ProducedBlock());
        byte[] dependencyProof = Encode(Array.ConvertAll(new byte[listed][], static _ => Array.Empty<byte>()));

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        Assert.That(() => Handler.Attach(received, dependencyProof, trusted: false),
            Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(FrameTxDependencyProof.ProofCountMismatch));
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - allocated, Is.LessThan(listed));
    }

    [Test]
    public void Attach_UnavailableProof_ReachesNoVerdict()
    {
        Block received = ReceivedCopy(ProducedBlock());
        received.DependencyProof = null;

        Assert.That(() => Attach(received), Throws.InstanceOf<BlockDependencyProof.UnavailableException>());
    }

    /// <summary>A trusted block, as one traced, without the proof its elided frames need reaches no verdict, rather than
    /// failing those transactions as malformed; one carrying its proofs inline needs none.</summary>
    [Test]
    public void Attach_TrustedBlockWithoutItsProof_ReachesNoVerdictOnlyWhenFramesAreElided([Values] bool elided)
    {
        Block produced = ProducedBlock();
        Block block = elided ? ReceivedCopy(produced) : produced;
        block.DependencyProof = null;

        if (elided)
        {
            Assert.That(() => BlockDependencyProof.Attach(block, Handler, Spec, trusted: true), Throws.InstanceOf<BlockDependencyProof.UnavailableException>());
        }
        else
        {
            Assert.That(() => BlockDependencyProof.Attach(block, Handler, Spec, trusted: true), Throws.Nothing);
        }
    }

    [Test]
    public void Attach_BlockWithoutSegregatedProofsNeedsNoProofToBeCarried()
    {
        Block block = Build.A.Block.WithTransactions(FrameTxWith(TestItem.AddressA, Readable())).TestObject;
        block.Header.DependencyProofHash = Keccak.OfAnEmptyString;

        Assert.That(() => Attach(block), Throws.Nothing);
    }

    /// <summary>A block with nothing segregated committing to a non-empty proof waits for it, and is invalid once it
    /// arrives, as no proof fits a block without segregated proof frames.</summary>
    [Test]
    public void Attach_BlockWithoutSegregatedProofsCommittingToAnotherProof_IsInvalidOnceItArrives()
    {
        Block block = Build.A.Block.WithTransactions(FrameTxWith(TestItem.AddressA, Readable())).TestObject;
        byte[] proof = Encode([[1]]);
        block.Header.DependencyProofHash = Keccak.Compute(proof);

        Assert.That(() => Attach(block), Throws.InstanceOf<BlockDependencyProof.UnavailableException>());
        block.DependencyProof = proof;
        Assert.That(() => Attach(block),
            Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(FrameTxDependencyProof.ProofCountMismatch));
    }

    /// <summary>Restoring after execution gives each re-joined transaction back the frames it arrived with.</summary>
    [Test]
    public void Restore_GivesBackTheFramesAttachReplaced()
    {
        Block received = ReceivedCopy(ProducedBlock());
        TxFrame[] arrived = received.Transactions[0].Frames!;

        IDisposable attached = Attach(received);
        Assume.That(received.Transactions[0].Frames![0].IsProofStripped, Is.False, "precondition: the proof is re-joined");
        attached.Dispose();

        Assert.That(received.Transactions[0].Frames, Is.SameAs(arrived));
    }

    [Test]
    public void Attach_HeaderWithoutTheCommitment_IsLeftAlone()
    {
        Block block = Build.A.Block.WithTransactions(Stripped(FrameTxWith(TestItem.AddressA, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1)))).TestObject;

        Attach(block);

        Assert.That(block.Transactions[0].Frames![0].IsProofStripped, Is.True);
    }

    [Test]
    public void Budget_ChargesEverySegregatedProofAndSkipsReadableOnes()
    {
        TxFrame digestProof = FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1);
        Transaction tx = FrameTxWith(TestItem.AddressA, digestProof, Readable(), digestProof);

        bool fits = new FrameTxDependencyProof.Budget().TryFit(tx, out int addedLength, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fits, Is.True);
            Assert.That(addedLength, Is.EqualTo(2 * Rlp.LengthOf(digestProof.Proof.Span)));
        }
    }

    /// <summary>A transaction that would leave the proof unbuildable is skipped, so it cannot fail the block build.</summary>
    [TestCase(false, FrameTxDependencyProof.MissingProof)]
    [TestCase(true, BlockDependencyProof.TooLarge)]
    public void Budget_RefusesATransactionThatWouldLeaveTheProofUnbuildable(bool overCap, string expectedError)
    {
        Transaction tx = overCap
            ? FrameTxWith(TestItem.AddressA, FrameTxTestFrames.Proof(TestItem.AddressF, TestItem.AddressA.Bytes, default,
                new byte[Eip8141Constants.MaxDependencyProofBytes], gasLimit: 1))
            : Stripped(FrameTxWith(TestItem.AddressA, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1)));

        bool fits = new FrameTxDependencyProof.Budget().TryFit(tx, out _, out string error);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fits, Is.False);
            Assert.That(error, Is.EqualTo(expectedError));
        }
    }

    /// <summary>Two transactions with an uncommitted, a committed, and a readable proof frame between them, plus a
    /// frame transaction without proofs, built the way a producer builds them.</summary>
    /// <summary>The zkEVM guest receives the proofs inline and no dependency proof, so it rebuilds the one the header
    /// commits to and refuses a block whose proofs do not match it, as a node's <see cref="FrameTxDependencyProof.Attach"/>
    /// does.</summary>
    [TestCase(InlineDefect.None, null)]
    [TestCase(InlineDefect.HashMismatch, BlockDependencyProof.HashMismatch)]
    [TestCase(InlineDefect.TamperedProof, BlockDependencyProof.HashMismatch)]
    [TestCase(InlineDefect.VerifierGasPastTheGasLimit, FrameTxDependencyProof.VerifierGasExceedsBlockGasLimit)]
    [TestCase(InlineDefect.ProofStripped, FrameTxDependencyProof.MissingProof)]
    public void CheckInline_RebuildsTheCommittedProofFromTheInlineProofs(InlineDefect defect, string expectedError)
    {
        Block block = ProducedBlock();
        switch (defect)
        {
            case InlineDefect.HashMismatch:
                block.Header.DependencyProofHash = Keccak.Compute("another proof"u8);
                break;
            case InlineDefect.TamperedProof:
                TxFrame frame = block.Transactions[0].Frames![0];
                block.Transactions[0].Frames![0] = frame.Strip().WithProof(Flipped(frame.Proof.ToArray()))!;
                break;
            case InlineDefect.VerifierGasPastTheGasLimit:
                block.Header.GasLimit = block.Transactions[0].Frames![0].ExecutionGasLimit;
                break;
            case InlineDefect.ProofStripped:
                block.Transactions[0] = Stripped(block.Transactions[0]);
                break;
        }

        if (expectedError is null)
        {
            Assert.That(() => FrameTxDependencyProof.CheckInline(block), Throws.Nothing);
        }
        else
        {
            Assert.That(() => FrameTxDependencyProof.CheckInline(block),
                Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(expectedError));
        }
    }

    /// <summary>A stored block re-joined with its proof leaves the block store's cached instance without it, so cached
    /// blocks stay small.</summary>
    [Test]
    public void Attach_StoredBlockWithItsProof_LeavesTheCachedInstanceStripped()
    {
        Block produced = ProducedBlock();
        Block cached = ReceivedCopy(produced);
        cached.DependencyProof = null;
        cached.Header.Hash = cached.Header.CalculateHash();
        DependencyProofStore store = new(new TestMemDb());
        store.Insert(cached.Number, cached.Hash!, produced.DependencyProof!);

        Block withProof = store.WithProof(cached);
        Attach(withProof);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(withProof.Transactions[0].Frames![0].IsProofStripped, Is.False, "the copy is re-joined");
            Assert.That(cached.Transactions[0].Frames![0].IsProofStripped, Is.True, "the cached block keeps no proof");
        }
    }

    /// <summary>A rebuilt proof past <c>MAX_DEPENDENCY_PROOF_BYTES</c> invalidates the block in the guest too.</summary>
    [Test]
    public void CheckInline_ProofPastTheSizeCap_InvalidatesTheBlock()
    {
        byte[] proof = new byte[Eip8141Constants.MaxDependencyProofBytes];
        Transaction tx = FrameTxWith(TestItem.AddressA,
            FrameTxTestFrames.Proof(TestItem.AddressF, TestItem.AddressA.Bytes, default, proof, gasLimit: 10_000));
        Block block = Build.A.Block.WithTransactions(tx).WithGasLimit(30_000_000).TestObject;
        block.Header.DependencyProofHash = Keccak.Compute(Encode([proof]));

        Assert.That(() => FrameTxDependencyProof.CheckInline(block),
            Throws.InstanceOf<InvalidBlockException>().With.Message.Contains(BlockDependencyProof.TooLarge));
    }

    public enum InlineDefect
    {
        None,
        HashMismatch,
        TamperedProof,
        VerifierGasPastTheGasLimit,
        ProofStripped,
    }

    private static IDisposable Attach(Block block) => BlockDependencyProof.Attach(block, Handler, Spec, trusted: false);

    private static void BuildProof(Block block) => BlockDependencyProof.Build(block, Handler, Spec);

    private static Block ProducedBlock()
    {
        Transaction first = FrameTxWith(TestItem.AddressA, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyB, 1), Committed(), Readable());
        Transaction second = FrameTxWith(TestItem.AddressB, FrameTxTestFrames.DigestProof(TestItem.PrivateKeyC, 2));
        Block produced = Build.A.Block.WithTransactions(first, second, FrameTxWith(TestItem.AddressC)).WithGasLimit(30_000_000).TestObject;
        BuildProof(produced);
        return produced;
    }

    private static TxFrame Committed()
    {
        byte[] msg = new byte[Hash256.Size];
        msg[^1] = 0xab;
        return FrameTxTestFrames.Proof(TestItem.AddressF, TestItem.AddressA.Bytes, msg, [7, 7, 7], gasLimit: 10_000, FrameFlags.ProofCommit);
    }

    private static TxFrame Readable() =>
        FrameTxTestFrames.Proof(TestItem.AddressF, TestItem.AddressA.Bytes, default, [9, 9], gasLimit: 10_000, FrameFlags.ProofRead);

    private static Transaction FrameTxWith(Address sender, params TxFrame[] proofs)
    {
        Transaction tx = FrameTxTestFrames.FrameTx(sender, [.. proofs, FrameTxTestFrames.SelfVerify()]);
        tx.ChainId = TestBlockchainIds.ChainId;
        tx.Hash = tx.CalculateHash();
        return tx;
    }

    /// <summary><paramref name="tx"/> as a block carries it: its segregated proofs elided.</summary>
    private static Transaction Stripped(Transaction tx) => TxDecoder.Instance.Decode(TxDecoder.Instance.EncodeTx(tx))!;

    /// <summary>The block as a validating node receives it: the same bodies, without their segregated proofs.</summary>
    private static Block ReceivedCopy(Block produced)
    {
        Block received = Build.A.Block.WithTransactions(Array.ConvertAll(produced.Transactions, Stripped)).WithGasLimit(produced.GasLimit).TestObject;
        received.Header.DependencyProofHash = produced.Header.DependencyProofHash;
        received.DependencyProof = produced.DependencyProof;
        return received;
    }

    private static byte[][] ProofsOf(byte[] dependencyProof)
    {
        Assert.That(FrameTxDependencyProof.TryDecode(dependencyProof, out byte[][] proofs), Is.True);
        return proofs;
    }

    private static byte[] Encode(byte[][] proofs) =>
        FrameTxDependencyProof.Encode(Array.ConvertAll(proofs, static proof => (ReadOnlyMemory<byte>)proof));

    private static byte[] Flipped(byte[] proof)
    {
        byte[] flipped = (byte[])proof.Clone();
        flipped[0] ^= 0xff;
        return flipped;
    }
}
