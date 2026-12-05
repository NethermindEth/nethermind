// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using NUnit.Framework;
using static Nethermind.Eez.Test.StreamingTestData;

namespace Nethermind.Eez.Test;

public class StreamingSessionTests
{
    private static readonly ByteString AnchorHash = Hash(1);

    [Test]
    public void Begin_ReportsOnlyAnchor_AndCopiesMutableInputs()
    {
        Begin begin = Anchor();
        StreamingSession session = new("composer", begin, Limits(), Rollup0ProvingProfile.Instance.Protocol);
        begin.AnchorHash = Hash(9);
        ServerFrame ready = session.Ready(session.Binding, 73);
        Assert.That((ready.SessionId.Length, ready.RequestId, ready.Epoch, ready.Ready.ValidatedThrough, ready.Ready.ValidatedHash),
            Is.EqualTo((32, 73UL, 1UL, 10UL, AnchorHash)));
    }

    [Test]
    public void Block_DoesNotAdvanceUntilExecutionCommits_AndRejectsWrongRoots()
    {
        StreamingSession session = Session();
        using SessionOperation operation = session.AdmitBlock(session.Binding, 7, Block(11, AnchorHash));
        Assert.That(session.Ready(session.Binding, 8).Ready.ValidatedThrough, Is.EqualTo(10));
        AssertCode(() => session.CommitBlock(operation, Executed(operation) with { PreStateRoot = Hash(99) }), StatusCode.FailedPrecondition);
        Assert.That(session.Ready(session.Binding, 8).Ready.ValidatedThrough, Is.EqualTo(10));
        ServerFrame validated = session.CommitBlock(operation, Executed(operation));
        Assert.That((validated.RequestId, validated.Validated.Number, validated.Validated.PostStateRoot), Is.EqualTo((7UL, 11UL, Hash(31))));
        AssertCode(() => session.CommitBlock(operation, Executed(operation)), StatusCode.Aborted);
    }

    [Test]
    public void Block_AdmissionAndBackendCopiesCannotChangeAcceptedIdentity()
    {
        StreamingSession session = Session();
        BlockWitness block = Block(11, AnchorHash);
        using SessionOperation operation = session.AdmitBlock(session.Binding, 1, block);
        block.Hash = Hash(99);
        BlockWitness copy = operation.Block!;
        copy.Hash = Hash(98);
        copy.Witness.State.Clear();
        Assert.That(session.CommitBlock(operation, Executed(operation)).Validated.Hash, Is.EqualTo(Hash(11)));
    }

    [Test]
    public void Duplicate_ReexecutesWitness_WithoutAppending_AndRejectsChangedRlp()
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        BlockWitness duplicate = BlockData(11, AnchorHash);
        using (SessionOperation operation = session.AdmitBlock(session.Binding, 2, duplicate))
            session.CommitBlock(operation, Executed(operation));
        Assert.That(session.Ready(session.Binding, 3).Ready.ValidatedThrough, Is.EqualTo(11));
        duplicate.Rlp = ByteString.CopyFrom([0xff]);
        AssertCode(() => session.AdmitBlock(session.Binding, 4, duplicate), StatusCode.InvalidArgument);
        Assert.That(session.Ready(session.Binding, 6).Ready.ValidatedThrough, Is.EqualTo(11), "invalid encoding cannot replace the retained prefix");
        duplicate = Block(11, AnchorHash);
        duplicate.Hash = Hash(99);
        AssertCode(() => session.AdmitBlock(session.Binding, 7, duplicate), StatusCode.FailedPrecondition);
        duplicate = Block(11, AnchorHash);
        duplicate.ParentHash = Hash(99);
        AssertCode(() => session.AdmitBlock(session.Binding, 9, duplicate), StatusCode.InvalidArgument);
        Assert.That(session.Ready(session.Binding, 10).Ready.ValidatedThrough, Is.EqualTo(11), "contradictory duplicate metadata cannot replace validated data");
        using (SessionOperation retry = session.AdmitBlock(session.Binding, 8, Block(11, AnchorHash)))
            session.CommitBlock(retry, Executed(retry));
        Add(session, 12, Hash(11));
        using SessionOperation finalize = session.AdmitFinalize(session.Binding, 5, Range(12, 12));
        Assert.That(finalize.CopyBlocks()[0].Number, Is.EqualTo(12));
    }

    [TestCase(true, TestName = "Duplicate_AtByteQuota_ReexecutesWithoutReservingAnotherBlock")]
    [TestCase(false, TestName = "Duplicate_AtWitnessQuota_ReexecutesWithoutReservingAnotherBlock")]
    public void Duplicate_AtFullQuota_ReexecutesAndKeepsTheRetainedBudget(bool byteQuota)
    {
        BlockWitness block = Block(11, AnchorHash);
        StreamingSession session = Session(new WindowLimits(2, byteQuota ? block.CalculateSize() : 10000, byteQuota ? 16 : 1));
        Add(session, 11, AnchorHash);
        Assert.That(session.Ready(session.Binding, 1).Ready.ValidatedThrough, Is.EqualTo(11), "precondition: the retained window fills its configured quota");
        using (SessionOperation duplicate = session.AdmitBlock(session.Binding, 2, block))
            Assert.That(session.CommitBlock(duplicate, Executed(duplicate)).Validated.Number, Is.EqualTo(11), "duplicate execution is verified without retaining a second copy");
        AssertCode(() => session.AdmitBlock(session.Binding, 3, Block(12, Hash(11))), StatusCode.ResourceExhausted);
        Assert.That(session.Ready(session.Binding, 4).Ready.ValidatedThrough, Is.EqualTo(11), "a duplicate does not create capacity or advance the prefix");
    }

    [Test]
    public void Duplicate_WithOversizedReplacementWitness_IsStillRejected([Values] bool byteQuota)
    {
        BlockWitness block = Block(11, AnchorHash);
        long maxBytes = byteQuota ? block.CalculateSize() : 10000;
        long maxWitnessItems = byteQuota ? 16 : 1;
        StreamingSession session = Session(new WindowLimits(2, maxBytes, maxWitnessItems));
        Add(session, 11, AnchorHash);
        block.Witness.Codes.Add(Hash(90));
        long items = (long)block.Witness.State.Count + block.Witness.Codes.Count + block.Witness.Keys.Count + block.Witness.Headers.Count;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(block.CalculateSize() > maxBytes, Is.EqualTo(byteQuota));
            Assert.That(items > maxWitnessItems, Is.EqualTo(!byteQuota));
        }
        AssertCode(() => session.AdmitBlock(session.Binding, 2, block), StatusCode.ResourceExhausted);
        Assert.That(session.Ready(session.Binding, 3).Ready.ValidatedThrough, Is.EqualTo(11), "temporary duplicate witness data remains independently bounded");
    }

    [TestCase(0, StatusCode.InvalidArgument, TestName = "Rewind_EmptyHash_RejectsWithoutChangingBinding")]
    [TestCase(31, StatusCode.InvalidArgument, TestName = "Rewind_ShortHash_RejectsWithoutChangingBinding")]
    [TestCase(33, StatusCode.InvalidArgument, TestName = "Rewind_LongHash_RejectsWithoutChangingBinding")]
    [TestCase(32, StatusCode.FailedPrecondition, TestName = "InvalidRewind_DoesNotChangeEpochOrProgress")]
    public void Rewind_MalformedHash_RejectsWithoutChangingProgress(int size, StatusCode code)
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        SessionBinding binding = session.Binding;
        AssertCode(() => session.RewindAttachment(binding, 2, size == 32 ? Hash(88) : ByteString.CopyFrom(new byte[size])), code);
        Assert.That((session.Binding, session.Ready(binding, 3).Ready.ValidatedThrough), Is.EqualTo((binding, 11UL)), "malformed controls do not fence valid work or change the cursor");
    }

    [TestCase("zeroStart", StatusCode.InvalidArgument, TestName = "Finalize_ZeroStart_RejectsMalformedRange")]
    [TestCase("anchorStart", StatusCode.OutOfRange, TestName = "Finalize_InitialAnchorStart_RejectsMalformedRange")]
    [TestCase("settlement", StatusCode.InvalidArgument)]
    [TestCase("hash", StatusCode.InvalidArgument)]
    [TestCase("bounds", StatusCode.InvalidArgument)]
    [TestCase("terminal", StatusCode.FailedPrecondition, TestName = "Finalize_MismatchedTerminalHash_IsRejectedWithoutLosingProgress")]
    public void Finalize_InvalidShape_IsRejected(string invalid, StatusCode code)
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        Finalize finalize = Range(11, 11);
        switch (invalid)
        {
            case "zeroStart": finalize.FromBlock = 0; break;
            case "anchorStart": finalize.FromBlock = 10; break;
            case "settlement": finalize.Settlement = null; break;
            case "hash": finalize.TerminalHash = ByteString.Empty; break;
            case "terminal": finalize.TerminalHash = Hash(88); break;
            default: finalize.FromBlock = 12; break;
        }
        AssertCode(() => session.AdmitFinalize(session.Binding, 2, finalize), code);
        using SessionOperation retry = session.AdmitFinalize(session.Binding, 3, Range(11, 11));
        Assert.That((retry.CopyBlocks()[0].Number, session.Ready(session.Binding, 4).Ready.ValidatedThrough), Is.EqualTo((11UL, 11UL)),
            "an invalid range does not prevent a valid proof attempt");
    }

    [Test]
    public void Resume_FencesOldAttachment_EvenWithNewEpoch_AndChecksOwner()
    {
        StreamingSession session = Session();
        SessionBinding old = session.Binding;
        SessionBinding current = session.ResumeAttachment("composer").Binding;
        AssertCode(() => session.Ready(old with { Epoch = current.Epoch }, 1), StatusCode.Aborted);
        AssertCode(() => session.ResumeAttachment("other"), StatusCode.NotFound);
        Assert.That(session.Ready(current, 1).Epoch, Is.EqualTo(2));
    }

    [Test]
    public void Rewind_FencesPendingExecution_AndKeepsWorkerSlotUntilDrain()
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        using SessionOperation pending = session.AdmitBlock(session.Binding, 2, Block(12, Hash(11)));
        ServerFrame ready = session.RewindAttachment(session.Binding, 3, AnchorHash).Response;
        Assert.That((ready.Ready.ValidatedThrough, ready.Epoch), Is.EqualTo((10UL, 2UL)));
        AssertCode(() => session.CommitBlock(pending, Executed(pending)), StatusCode.Aborted);
        AssertCode(() => session.AdmitBlock(session.Binding, 4, Block(11, AnchorHash)), StatusCode.ResourceExhausted);
        pending.Dispose();
        Add(session, 11, AnchorHash);
    }

    [Test]
    public void Finalize_SelectsSubrangeAndPredecessor_WithoutChangingProgress()
    {
        StreamingSession session = Session();
        AddRange(session, 11, 13);
        Finalize finalize = Range(12, 12);
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 4, finalize);
        finalize.Settlement.AbiCalldata = ByteString.Empty;
        operation.CopyBlocks()[0].Hash = Hash(99);
        Assert.That((operation.CopyBlocks().Length, operation.CopyBlocks()[0].Hash, operation.Predecessor!.AnchorNumber,
            operation.Predecessor.AnchorStateRoot, session.Ready(session.Binding, 5).Ready.ValidatedThrough),
            Is.EqualTo((1, Hash(12), 11UL, Hash(31), 13UL)));
        Finalize finalizeCopy = operation.Finalize!;
        finalizeCopy.Settlement.AbiCalldata = ByteString.Empty;
        finalizeCopy.FromBlock = 99;
        finalizeCopy.ToBlock = 100;
        operation.Predecessor!.AnchorHash = Hash(98);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(operation.IsFinalization, Is.True);
        Assert.That(operation.FinalizationRange, Is.EqualTo((12UL, 12UL)));
        Assert.That(operation.TerminalTimestamp, Is.EqualTo(24UL), "the selected block timestamp differs from the retained tip timestamp 26");
        Assert.That(operation.Finalize!.Settlement.AbiCalldata, Is.EqualTo(Hash(70)));
        Assert.That(operation.Predecessor!.AnchorHash, Is.EqualTo(Hash(11)));
    }

    [Test]
    public void Proof_PromotesExactPredecessor_AndPreservesLaterValidatedBlocks()
    {
        StreamingSession session = Session();
        AddRange(session, 11, 13);
        using (SessionOperation operation = session.AdmitFinalize(session.Binding, 4, Range(12, 12)))
        {
            ServerFrame proof = session.CompleteProofAndFence(operation, ValidProof()).Response;
            Assert.That((proof.Epoch, proof.RequestId), Is.EqualTo((1UL, 4UL)));
        }
        SessionBinding resumed = session.ResumeAttachment("composer").Binding;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.Ready(resumed, 5).Ready.ValidatedThrough, Is.EqualTo(13));
            Assert.That(session.RewindAttachment(resumed, 6, Hash(11)).Response.Ready.ValidatedThrough, Is.EqualTo(11));
        }
        AssertCode(() => session.RewindAttachment(session.Binding, 7, AnchorHash), StatusCode.FailedPrecondition);
    }

    [Test]
    public void Cancel_FencesPendingProof_AndRetiresSession()
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 2, Range(11, 11));
        ServerFrame cancelled = session.Cancel(session.Binding, 3);
        Assert.That((cancelled.Epoch, cancelled.RequestId, cancelled.KindCase), Is.EqualTo((1UL, 3UL, ServerFrame.KindOneofCase.Cancelled)));
        AssertCode(() => session.CompleteProofAndFence(operation, ValidProof()), StatusCode.Aborted);
        AssertCode(() => session.ResumeAttachment("composer"), StatusCode.NotFound);
    }

    [Test]
    public void FailedExecutionAndFinalize_ReleaseAdmissionForRetry()
    {
        StreamingSession session = Session();
        using (session.AdmitBlock(session.Binding, 1, Block(11, AnchorHash))) { }
        Add(session, 11, AnchorHash);
        using (SessionOperation operation = session.AdmitFinalize(session.Binding, 2, Range(11, 11)))
            AssertCode(() => session.CompleteProofAndFence(operation, new Proof()), StatusCode.Internal);
        using SessionOperation retry = session.AdmitFinalize(session.Binding, 3, Range(11, 11));
        Assert.That(retry.CopyBlocks()[0].Number, Is.EqualTo(11));
    }

    [Test]
    public void Quota_RejectionDoesNotAdvance_AndRewindReleasesCapacity()
    {
        StreamingSession session = Session(new WindowLimits(1, 1000, 16));
        Add(session, 11, AnchorHash);
        AssertCode(() => session.AdmitBlock(session.Binding, 2, Block(12, Hash(11))), StatusCode.ResourceExhausted);
        session.RewindAttachment(session.Binding, 3, AnchorHash);
        Add(session, 11, AnchorHash);
        Assert.That(session.Ready(session.Binding, 4).Ready.ValidatedThrough, Is.EqualTo(11));
    }

    [Test]
    public void MalformedRequests_DoNotAdvanceOrConsumeWorkerSlot()
    {
        StreamingSession session = Session();
        BlockWitness malformed = Block(11, AnchorHash);
        malformed.Witness = null;
        AssertCode(() => session.AdmitBlock(session.Binding, 1, malformed), StatusCode.InvalidArgument);
        AssertCode(() => session.AdmitBlock(session.Binding, 2, Block(12, AnchorHash)), StatusCode.FailedPrecondition);
        AssertCode(() => session.AdmitFinalize(session.Binding, 3, Range(11, 11)), StatusCode.FailedPrecondition);
        Add(session, 11, AnchorHash);
        Assert.That(session.Ready(session.Binding, 4).Ready.ValidatedThrough, Is.EqualTo(11));
    }

    [TestCase("number")]
    [TestCase("hash")]
    [TestCase("parent")]
    [TestCase("postroot")]
    public void ExecutionIdentityMismatch_DoesNotAdvance_AndAllowsCorrectRetry(string mismatch)
    {
        StreamingSession session = Session();
        using SessionOperation operation = session.AdmitBlock(session.Binding, 1, Block(11, AnchorHash));
        ExecutedStreamingBlock valid = Executed(operation);
        ExecutedStreamingBlock invalid = mismatch switch
        {
            "number" => valid with { Number = 12 },
            "hash" => valid with { Hash = Hash(90) },
            "parent" => valid with { ParentHash = Hash(91) },
            _ => valid with { PostStateRoot = ByteString.Empty },
        };
        AssertCode(() => session.CommitBlock(operation, invalid), StatusCode.FailedPrecondition);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(session.Ready(session.Binding, 2).Ready.ValidatedThrough, Is.EqualTo(10));
        Assert.That(session.CommitBlock(operation, valid).Validated.Number, Is.EqualTo(11));
    }

    [Test]
    public void DuplicateExecution_WithDifferentPostRoot_IsRejected()
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        using SessionOperation duplicate = session.AdmitBlock(session.Binding, 2, Block(11, AnchorHash));
        AssertCode(() => session.CommitBlock(duplicate, Executed(duplicate) with { PostStateRoot = Hash(90) }), StatusCode.FailedPrecondition);
        Assert.That(session.CommitBlock(duplicate, Executed(duplicate)).Validated.PostStateRoot, Is.EqualTo(Hash(31)));
    }

    [Test]
    public void ByteQuota_AtLimitSucceeds_OneOverIsRejected()
    {
        BlockWitness block = Block(11, AnchorHash);
        Add(Session(new WindowLimits(8, block.CalculateSize(), 16)), 11, AnchorHash);
        StreamingSession small = Session(new WindowLimits(8, block.CalculateSize() - 1, 16));
        AssertCode(() => small.AdmitBlock(small.Binding, 1, block), StatusCode.ResourceExhausted);
        Assert.That(small.Ready(small.Binding, 2).Ready.ValidatedThrough, Is.EqualTo(10));
    }

    [TestCase("codes", TestName = "WitnessQuota_AtLimitSucceeds_OneOverIsRejected")]
    [TestCase("keys")]
    [TestCase("headers")]
    public void WitnessQuota_CountsKeysAndHeaders(string collection)
    {
        StreamingSession session = Session(new WindowLimits(8, 10000, 1));
        BlockWitness oversized = Block(11, AnchorHash);
        (collection switch { "codes" => oversized.Witness.Codes, "keys" => oversized.Witness.Keys, _ => oversized.Witness.Headers }).Add(Hash(90));
        AssertCode(() => session.AdmitBlock(session.Binding, 1, oversized), StatusCode.ResourceExhausted);
        Add(session, 11, AnchorHash);
        AssertCode(() => session.AdmitBlock(session.Binding, 2, Block(12, Hash(11))), StatusCode.ResourceExhausted);
        Assert.That(session.Ready(session.Binding, 3).Ready.ValidatedThrough, Is.EqualTo(11));
    }

    [Test]
    public void Finalize_FullRetainedByteQuota_UsesIndependentSettlementBudget()
    {
        BlockWitness block = Block(11, AnchorHash);
        Finalize finalize = Range(11, 11);
        Assert.That(finalize.CalculateSize(), Is.LessThanOrEqualTo(block.CalculateSize()), "settlement fits its independent byte limit");
        StreamingSession session = Session(new WindowLimits(8, block.CalculateSize(), 16));
        Add(session, 11, AnchorHash);
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 2, finalize);
        Assert.That(operation.CopyBlocks()[0].Number, Is.EqualTo(11), "a full retained window remains finalizable");
    }

    [Test]
    public void SettlementQuota_AtLimitSucceeds_OneOverIsRejected()
    {
        Finalize finalize = Range(11, 11);
        finalize.Settlement.AbiCalldata = ByteString.CopyFrom(new byte[512]);
        StreamingSession session = Session(new WindowLimits(8, finalize.CalculateSize(), 16));
        Add(session, 11, AnchorHash);
        using (session.AdmitFinalize(session.Binding, 2, finalize)) { }
        finalize.Settlement.AbiCalldata = ByteString.CopyFrom(new byte[513]);
        AssertCode(() => session.AdmitFinalize(session.Binding, 3, finalize), StatusCode.ResourceExhausted);
        Assert.That(session.Ready(session.Binding, 4).Ready.ValidatedThrough, Is.EqualTo(11));
    }

    [Test]
    public void StaleAttachment_CannotAdmitBlocksFinalizeRewindOrCancel()
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        SessionBinding old = session.Binding;
        SessionBinding current = session.ResumeAttachment("composer").Binding;
        AssertCode(() => session.AdmitBlock(old, 2, Block(12, Hash(11))), StatusCode.Aborted);
        AssertCode(() => session.AdmitFinalize(old, 3, Range(11, 11)), StatusCode.Aborted);
        AssertCode(() => session.RewindAttachment(old, 4, AnchorHash), StatusCode.Aborted);
        AssertCode(() => session.Cancel(old, 5), StatusCode.Aborted);
        Assert.That(session.Ready(current, 6).Ready.ValidatedThrough, Is.EqualTo(11));
    }

    [TestCase("rollup")]
    [TestCase("number")]
    [TestCase("hash")]
    [TestCase("root")]
    public void Begin_InvalidAnchor_IsRejected(string invalid)
    {
        Begin begin = Anchor();
        switch (invalid)
        {
            case "rollup": begin.RollupId = 0; break;
            case "number": begin.AnchorNumber = ulong.MaxValue; break;
            case "hash": begin.AnchorHash = ByteString.Empty; break;
            default: begin.AnchorStateRoot = ByteString.Empty; break;
        }
        AssertCode(() => new StreamingSession("composer", begin, Limits(), Rollup0ProvingProfile.Instance.Protocol), StatusCode.InvalidArgument);
    }

    [TestCase("rlp", StatusCode.FailedPrecondition)]
    [TestCase("hash", StatusCode.InvalidArgument)]
    [TestCase("parentLength", StatusCode.InvalidArgument)]
    [TestCase("parent", StatusCode.FailedPrecondition)]
    [TestCase("l1", StatusCode.InvalidArgument, TestName = "AdmitBlock_Rollup0L1Evidence_IsRejectedWithoutChangingProgress")]
    public void Block_InvalidShapeOrParent_IsRejected(string invalid, StatusCode code)
    {
        StreamingSession session = Session();
        BlockWitness block = Block(11, AnchorHash);
        switch (invalid)
        {
            case "rlp": block.Rlp = ByteString.Empty; break;
            case "hash": block.Hash = ByteString.Empty; break;
            case "parentLength": block.ParentHash = ByteString.Empty; break;
            case "l1": block.Witness.L1HeadersRlp.Add(ByteString.CopyFrom([0xc0])); break;
            default: block.ParentHash = Hash(90); break;
        }
        AssertCode(() => session.AdmitBlock(session.Binding, 1, block), code);
        Assert.That(session.Ready(session.Binding, 2).Ready.ValidatedThrough, Is.EqualTo(10UL));
        Add(session, 11, AnchorHash);
    }

    [TestCase("hash")]
    [TestCase("proof")]
    public void Proof_InvalidResult_IsRejectedWithoutChangingProgress(string invalid)
    {
        StreamingSession session = Session();
        Add(session, 11, AnchorHash);
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 2, Range(11, 11));
        Proof proof = ValidProof();
        if (invalid == "hash") proof.PublicInputsHash = ByteString.Empty;
        else proof.Proof_ = ByteString.Empty;
        AssertCode(() => session.CompleteProofAndFence(operation, proof), StatusCode.Internal);
        Assert.That(session.Ready(session.Binding, 3).Ready.ValidatedThrough, Is.EqualTo(11));
    }

    [Test]
    public void Wire_KnownLiteralBytes_KeepPinnedFieldNumbers()
    {
        ClientFrame begin = ClientFrame.Parser.ParseFrom([0x10, 0x07, 0x22, 0x02, 0x08, 0x01]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((begin.RequestId, begin.Begin.RollupId, begin.KindCase), Is.EqualTo((7UL, 1UL, ClientFrame.KindOneofCase.Begin)));
            Assert.That(begin.ToByteArray(), Is.EqualTo(new byte[] { 0x10, 0x07, 0x22, 0x02, 0x08, 0x01 }));
        }
        ServerFrame cancelled = ServerFrame.Parser.ParseFrom([0x10, 0x09, 0x18, 0x02, 0x3a, 0x00]);
        Assert.That((cancelled.RequestId, cancelled.Epoch, cancelled.KindCase), Is.EqualTo((9UL, 2UL, ServerFrame.KindOneofCase.Cancelled)));
    }

    [Test]
    public void Rewind_Rollup0MalformedAncestor_IsInvalidArgument()
    {
        StreamingSession session = Session(frameBytes: 74);
        SessionBinding binding = session.Binding;
        AssertCode(() => session.RewindAttachment(binding, 2, ByteString.Empty), StatusCode.InvalidArgument);
        Assert.That((session.Binding, session.Ready(binding, 3).Ready.ValidatedThrough), Is.EqualTo((binding, 10UL)));
    }

    [Test]
    public void ConditionalQuota_ConsecutiveFullWindows_KeepSessionAndBoundEachProof([Values("blocks", "bytes", "items")] string quota)
    {
        long pairBytes = Block(11, AnchorHash).CalculateSize() + Block(12, Hash(11)).CalculateSize();
        StreamingSession session = Session(new WindowLimits(quota == "blocks" ? 2 : 8, quota == "bytes" ? pairBytes : 10000, quota == "items" ? 2 : 16));
        for (ulong first = 11; first < 17; first += 2)
        {
            AddRange(session, first, first + 1);
            AssertCode(() => session.AdmitBlock(session.Binding, 1, Block(first + 2, Hash((byte)(first + 1)))), StatusCode.ResourceExhausted);
            if (first > 11)
                AssertCode(() => session.AdmitFinalize(session.Binding, 2, Range(first - 2, first + 1)), StatusCode.ResourceExhausted);
            Complete(session, first, first + 1);
            Assert.That(session.Ready(session.Binding, 3).Ready.ValidatedThrough, Is.EqualTo(first + 1));
        }
        AssertCode(() => session.AdmitFinalize(session.Binding, 4, Range(11, 12)), StatusCode.OutOfRange);
    }

    [Test]
    public void ConditionalQuota_ProofRetryAndRewind_DoNotGrantAnotherWindow()
    {
        StreamingSession session = Session(new WindowLimits(2, 10000, 16));
        AddRange(session, 11, 12);
        Complete(session, 11, 12);
        Add(session, 13, Hash(12));
        Complete(session, 11, 11);
        Add(session, 14, Hash(13));
        AssertCode(() => session.AdmitBlock(session.Binding, 1, Block(15, Hash(14))), StatusCode.ResourceExhausted);
        using (SessionOperation duplicate = session.AdmitBlock(session.Binding, 2, Block(14, Hash(13))))
            session.CommitBlock(duplicate, Executed(duplicate));
        AssertCode(() => session.AdmitBlock(session.Binding, 3, Block(15, Hash(14))), StatusCode.ResourceExhausted);
        session.RewindAttachment(session.Binding, 4, Hash(11));
        AddRange(session, 12, 13);
        AssertCode(() => session.AdmitBlock(session.Binding, 5, Block(14, Hash(13))), StatusCode.ResourceExhausted);
        session.RewindAttachment(session.Binding, 6, AnchorHash);
        AddRange(session, 11, 12);
        AssertCode(() => session.AdmitBlock(session.Binding, 7, Block(13, Hash(12))), StatusCode.ResourceExhausted);
    }

    [Test]
    public void ConditionalQuota_FailedProofAndStaleProof_DoNotReleaseActiveBudget([Values] bool stale)
    {
        StreamingSession session = Session(new WindowLimits(1, 10000, 16));
        Add(session, 11, AnchorHash);
        using (SessionOperation operation = session.AdmitFinalize(session.Binding, 1, Range(11, 11)))
        {
            if (stale) session.ResumeAttachment("composer");
            AssertCode(() => session.CompleteProofAndFence(operation, stale ? ValidProof() : new Proof()), stale ? StatusCode.Aborted : StatusCode.Internal);
        }
        AssertCode(() => session.AdmitBlock(session.Binding, 2, Block(12, Hash(11))), StatusCode.ResourceExhausted);
        Complete(session, 11, 11);
        Add(session, 12, Hash(11));
    }

    [TestCase(0UL, 12UL, StatusCode.InvalidArgument)]
    [TestCase(12UL, 11UL, StatusCode.InvalidArgument)]
    [TestCase(10UL, 9UL, StatusCode.InvalidArgument)]
    [TestCase(10UL, 12UL, StatusCode.OutOfRange)]
    [TestCase(11UL, 13UL, StatusCode.FailedPrecondition)]
    public void ConditionalFinalize_InvalidRange_UsesRecoveryStatusWithoutChangingProgress(ulong from, ulong to, StatusCode expected)
    {
        StreamingSession session = Session();
        AddRange(session, 11, 12);
        SessionBinding binding = session.Binding;
        AssertCode(() => session.AdmitFinalize(binding, 1, Range(from, to)), expected);
        Assert.That((session.Binding, session.Ready(binding, 2).Ready.ValidatedThrough), Is.EqualTo((binding, 12UL)));
    }

    private static Proof ValidProof() => new() { PublicInputsHash = Hash(80), Proof_ = Hash(81) };

    private static void Complete(StreamingSession session, ulong from, ulong to)
    {
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 1, Range(from, to));
        session.CompleteProofAndFence(operation, ValidProof());
    }

    private static StreamingSession Session(WindowLimits? limits = null, int frameBytes = 0) =>
        new("composer", Anchor(), limits ?? Limits(), Rollup0ProvingProfile.Instance.Protocol, frameBytes);
    private static WindowLimits Limits() => new(8, 10000, 16);
    private static BlockWitness Block(ulong number, ByteString parent) => BlockData(number, parent, new ExecutionWitness { State = { Hash(60) } });
    private static Finalize Range(ulong from, ulong to) => FinalizeRange(from, to, 70);
    private static ExecutedStreamingBlock Executed(SessionOperation operation)
    {
        BlockWitness block = operation.Block!;
        return new(block.Number, block.Hash, block.ParentHash, operation.PreStateRoot, Hash((byte)(block.Number + 20))) { Timestamp = block.Number * 2 };
    }
    private static void Add(StreamingSession session, ulong number, ByteString parent)
    {
        using SessionOperation operation = session.AdmitBlock(session.Binding, number, Block(number, parent));
        session.CommitBlock(operation, Executed(operation));
    }
    private static void AddRange(StreamingSession session, ulong from, ulong to)
    {
        for (ulong number = from; number <= to; number++) Add(session, number, number == 11 ? AnchorHash : Hash((byte)(number - 1)));
    }
}
