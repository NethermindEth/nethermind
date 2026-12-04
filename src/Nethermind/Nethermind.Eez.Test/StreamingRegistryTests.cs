// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Int256;
using L1PostingContext = Nethermind.Eez.Prove.V2.L1PostingContext;
using SettlementBatch = Nethermind.Eez.Execution.Settlement.PostBatch;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class StreamingRegistryTests
{
    [Test]
    public void RegistryCountLimit_RejectsBeyondCapWhileEverySessionIsAttached()
    {
        using StreamingSessionRegistry registry = Registry(1);
        registry.Begin("first", Anchor());
        AssertCode(() => registry.Begin("second", Anchor()), StatusCode.ResourceExhausted);
    }

    [Test]
    public void Cancel_ReleasesIdleSlot_ButPendingWorkerKeepsIt()
    {
        using StreamingSessionRegistry registry = Registry(1);
        StreamingSession session = registry.Begin("first", Anchor());
        using SessionOperation pending = session.AdmitBlock(session.Binding, 1, Block());
        session.Cancel(session.Binding, 2);
        AssertCode(() => registry.Begin("second", Anchor()), StatusCode.ResourceExhausted);
        pending.Dispose();
        StreamingSession second = registry.Begin("second", Anchor());
        second.Cancel(second.Binding, 1);
        Assert.That(registry.Begin("third", Anchor()).Id.Length, Is.EqualTo(32));
    }

    [Test]
    public void Dispose_FencesWorkers_AndRejectsFurtherAccess()
    {
        StreamingSessionRegistry registry = Registry(1);
        StreamingSession session = registry.Begin("first", Anchor());
        using SessionOperation pending = session.AdmitBlock(session.Binding, 1, Block());
        registry.Dispose();
        registry.Dispose();
        AssertCode(() => session.CommitBlock(pending, Executed(pending)), StatusCode.Aborted);
        Assert.Throws<ObjectDisposedException>(() => registry.Begin("first", Anchor()));
    }

    [TestCase("empty", StatusCode.InvalidArgument)]
    [TestCase("short", StatusCode.InvalidArgument)]
    [TestCase("long", StatusCode.InvalidArgument)]
    [TestCase("foreign", StatusCode.PermissionDenied)]
    [TestCase("zeroEpoch", StatusCode.PermissionDenied)]
    [TestCase("futureEpoch", StatusCode.PermissionDenied)]
    [TestCase("begin", StatusCode.InvalidArgument)]
    [TestCase("resume", StatusCode.InvalidArgument)]
    public void Connection_UnauthorizedEnvelope_ReportsNoSessionProgress(string invalid, StatusCode code)
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ClientFrame frame = Frame(ready, 7);
        frame.Cancel = new Cancel();
        switch (invalid)
        {
            case "empty": frame.SessionId = ByteString.Empty; break;
            case "short": frame.SessionId = ByteString.CopyFrom(new byte[31]); break;
            case "long": frame.SessionId = ByteString.CopyFrom(new byte[33]); break;
            case "foreign": frame.SessionId = Hash(99); break;
            case "zeroEpoch": frame.Epoch = 0; break;
            case "futureEpoch": frame.Epoch = ulong.MaxValue; break;
            case "begin": frame.Begin = Anchor(); break;
            default: frame.Resume = new Resume(); break;
        }
        ServerFrame rejected = connection.Dispatch(frame).Response!;
        Assert.That((rejected.RequestId, rejected.SessionId.IsEmpty, rejected.Epoch, rejected.Rejected.Code,
            rejected.Rejected.ValidatedThrough, rejected.Rejected.ValidatedHash.IsEmpty, rejected.Rejected.Details.IsEmpty),
            Is.EqualTo((7UL, true, 0UL, (int)code, 0UL, true, true)));
        connection.CheckResponse(rejected);
        ServerFrame valid = connection.Dispatch(Frame(ready, 8)).Response!;
        Assert.That((valid.Rejected.Code, valid.SessionId, valid.Epoch, valid.Rejected.ValidatedThrough),
            Is.EqualTo(((int)StatusCode.Unimplemented, ready.SessionId, ready.Epoch, 10UL)), "invalid envelopes leave the saved authorized binding usable");
    }

    [TestCase(false, StatusCode.Unimplemented, TestName = "Connection_UnsupportedBlobs_AreRejectedBeforeMissingRange")]
    [TestCase(true, StatusCode.InvalidArgument, TestName = "Connection_MalformedPostingContext_IsRejectedBeforeMissingRange")]
    public void Connection_UnsupportedSettlement_DoesNotAdmitUnvalidatedRange(bool context, StatusCode code)
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        SettlementInput settlement = new() { AbiCalldata = context ? Hash(50) : BlobBatch() };
        if (context) settlement.PostingContext = new L1PostingContext();
        else settlement.Blobs.Add(Hash(60));
        ClientFrame frame = Frame(ready, 7);
        frame.Finalize = new Finalize { FromBlock = 12, ToBlock = 12, TerminalHash = Hash(12), Settlement = settlement };
        StreamingDispatch rejected = connection.Dispatch(frame);
        Assert.That((rejected.Operation, rejected.Response!.Rejected.Code, rejected.Response.Rejected.ValidatedThrough),
            Is.EqualTo(((SessionOperation?)null, (int)code, 10UL)));
        ClientFrame block = Frame(ready, 8);
        block.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() };
        SessionOperation operation = connection.Dispatch(block).Operation!;
        connection.FinishOperation(operation);
    }

    [TestCase(false, StatusCode.Aborted)]
    [TestCase(true, StatusCode.PermissionDenied)]
    public void Connection_RetiredAttachment_ReturnsRepeatedUnboundRejections(bool copyNewEpoch, StatusCode code)
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection original = new(registry, "first", 1);
        ServerFrame ready = original.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ServerFrame newer = new StreamingConnection(registry, "first", 1).Dispatch(new ClientFrame { SessionId = ready.SessionId, Resume = new Resume() }).Response!;
        ClientFrame old = Frame(ready, 7);
        old.Cancel = new Cancel();
        if (copyNewEpoch) old.Epoch = newer.Epoch;
        StreamingDispatch retired = original.Dispatch(old);
        Assert.That((retired.EndStream, retired.Response!.SessionId.IsEmpty, retired.Response.Epoch, retired.Response.RequestId,
            retired.Response.Rejected.Code, retired.Response.Rejected.ValidatedThrough, retired.Response.Rejected.ValidatedHash.IsEmpty),
            Is.EqualTo((false, true, 0UL, 7UL, (int)code, 0UL, true)), "copying a fresh epoch does not authorize an old transport");
        old.RequestId++;
        StreamingDispatch again = original.CheckDataFrame(old)!;
        Assert.That((again.EndStream, again.Response!.Rejected.Code, again.Response.RequestId), Is.EqualTo((false, (int)code, 8UL)));
        (StreamingSession session, SessionBinding binding, _) = registry.ResumeAttachment("first", ready.SessionId, 1);
        Assert.That(session.Ready(binding, 9).Ready.ValidatedThrough, Is.EqualTo(10), "retired Cancel cannot mutate the active session");
    }

    [Test]
    public void Resume_CapturesRevocationForExactlyItsReturnedBinding()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingSession session = registry.Begin("first", Anchor());
        (StreamingSession first, SessionBinding binding, Task revoked) = registry.ResumeAttachment("first", session.Id, 1);
        Assert.That((ReferenceEquals(first, session), binding.Epoch, revoked.IsCompleted), Is.EqualTo((true, 2UL, false)));
        (StreamingSession second, SessionBinding next, Task nextRevoked) = registry.ResumeAttachment("first", session.Id, 1);
        Assert.That((ReferenceEquals(second, session), next.Epoch, revoked.IsCompleted, nextRevoked.IsCompleted), Is.EqualTo((true, 3UL, true, false)),
            "a later takeover revokes only the fence paired with the earlier binding");
        AssertCode(() => session.Ready(binding, 7), StatusCode.Aborted);
        Assert.That(session.Ready(next, 8).Ready.ValidatedThrough, Is.EqualTo(10));
    }

    [Test]
    public void Connection_CorrelatesUnknownOperation_AndPreservesProgress()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame unbound = connection.Dispatch(new ClientFrame { RequestId = 4 }).Response!;
        Assert.That((unbound.RequestId, unbound.Epoch, unbound.SessionId.IsEmpty, unbound.Rejected.Code),
            Is.EqualTo((4UL, 0UL, true, (int)StatusCode.Unimplemented)));
        ServerFrame ready = connection.Dispatch(new ClientFrame { RequestId = 5, Begin = Anchor() }).Response!;
        ServerFrame rejected = connection.Dispatch(Frame(ready, 6)).Response!;
        Assert.That((rejected.RequestId, rejected.SessionId, rejected.Epoch, rejected.Rejected.ValidatedThrough, rejected.Rejected.ValidatedHash),
            Is.EqualTo((6UL, ready.SessionId, ready.Epoch, 10UL, Hash(1))));
    }

    [TestCase(0UL, TestName = "Connection_ZeroRollup_ReturnsUnsupportedProfile")]
    [TestCase(2UL, TestName = "Connection_UnknownRollup_ReturnsUnsupportedProfile")]
    public void Connection_UnsupportedRollup_RemainsUnboundAndAllowsCorrectBegin(ulong rollup)
    {
        using StreamingSessionRegistry registry = Registry(1);
        StreamingConnection connection = new(registry, "first", 1);
        Begin begin = Anchor();
        begin.RollupId = rollup;
        ServerFrame rejected = connection.Dispatch(new ClientFrame { RequestId = 7, Begin = begin }).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((rejected.RequestId, rejected.SessionId.IsEmpty, rejected.Epoch, rejected.Rejected.Code, rejected.Rejected.ValidatedHash.IsEmpty),
            Is.EqualTo((7UL, true, 0UL, (int)StatusCode.Unimplemented, true)), "unsupported rollups never obtain a binding or consume session capacity");
            Assert.That(connection.Dispatch(new ClientFrame { RequestId = 8, Begin = Anchor() }).Response!.Ready.ValidatedThrough,
                Is.EqualTo(10), "a valid Begin succeeds after the unsupported request");
        }
    }

    [TestCase("Block", TestName = "Connection_BlockBeforeBegin_ReturnsMalformedEnvelope")]
    [TestCase("Finalize", TestName = "Connection_FinalizeBeforeBegin_ReturnsMalformedEnvelope")]
    [TestCase("Rewind", TestName = "Connection_RewindBeforeBegin_ReturnsMalformedEnvelope")]
    [TestCase("Cancel", TestName = "Connection_CancelBeforeBegin_ReturnsMalformedEnvelope")]
    public void Connection_OperationBeforeBegin_ReturnsUnboundRejection(string kind)
    {
        using StreamingSessionRegistry registry = Registry(1);
        StreamingConnection connection = new(registry, "first", 1);
        ClientFrame frame = new() { RequestId = 7 };
        switch (kind)
        {
            case "Block": frame.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() }; break;
            case "Finalize": frame.Finalize = new Finalize(); break;
            case "Rewind": frame.Rewind = new Rewind { AncestorHash = Hash(1) }; break;
            default: frame.Cancel = new Cancel(); break;
        }
        ServerFrame rejected = connection.Dispatch(frame).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((rejected.RequestId, rejected.SessionId.IsEmpty, rejected.Epoch, rejected.Rejected.Code),
            Is.EqualTo((7UL, true, 0UL, (int)StatusCode.InvalidArgument)), "operations without Begin or Resume cannot mutate any session");
            Assert.That(connection.Dispatch(new ClientFrame { RequestId = 8, Begin = Anchor() }).Response!.Ready.ValidatedThrough,
                Is.EqualTo(10), "the malformed envelope leaves admission available");
        }
    }

    [Test]
    public void Connection_OnlyResumeBySameTransportOwner_CanTakeAttachment()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection original = new(registry, "first", 1);
        ServerFrame ready = original.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        StreamingConnection other = new(registry, "other", 1);
        ServerFrame rejected = other.Dispatch(new ClientFrame { SessionId = ready.SessionId, RequestId = 7, Resume = new Resume() }).Response!;
        Assert.That((rejected.SessionId.IsEmpty, rejected.Epoch, rejected.Rejected.Code), Is.EqualTo((true, 0UL, (int)StatusCode.NotFound)));
        StreamingConnection resumed = new(registry, "first", 1);
        ServerFrame newer = resumed.Dispatch(new ClientFrame { SessionId = ready.SessionId, RequestId = 8, Resume = new Resume() }).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(newer.Epoch, Is.EqualTo(2));
            Assert.That(original.Dispatch(Frame(newer, 9)).Response!.Rejected.Code, Is.EqualTo((int)StatusCode.PermissionDenied));
        }
    }

    [Test]
    public void Connection_RewindFencesWork_AndWorkerFinishesBeforeRetry()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ClientFrame block = Frame(ready, 7);
        block.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() };
        SessionOperation operation = connection.Dispatch(block).Operation!;
        ClientFrame duplicateId = Frame(ready, 7);
        duplicateId.Cancel = new Cancel();
        Assert.That(connection.Dispatch(duplicateId).Response!.Rejected.Code, Is.EqualTo((int)StatusCode.InvalidArgument));
        ClientFrame rewind = Frame(ready, 8);
        rewind.Rewind = new Rewind { AncestorHash = Hash(1) };
        ServerFrame newer = connection.Dispatch(rewind).Response!;
        AssertCode(() => connection.CommitBlock(operation, Executed(operation)), StatusCode.Aborted);
        ClientFrame retry = Frame(newer, 9);
        retry.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() };
        Assert.That(connection.Dispatch(retry).Response!.Rejected.Code, Is.EqualTo((int)StatusCode.ResourceExhausted));
        connection.FinishOperation(operation);
        SessionOperation next = connection.Dispatch(retry).Operation!;
        Assert.That(connection.CommitBlock(next, Executed(next)).Validated.Number, Is.EqualTo(11));
        connection.FinishOperation(next);
    }

    [Test]
    public void Connection_CancelEndsStream_WithoutReleasingRunningWorker()
    {
        using StreamingSessionRegistry registry = Registry(1);
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ClientFrame block = Frame(ready, 1);
        block.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() };
        SessionOperation operation = connection.Dispatch(block).Operation!;
        ClientFrame cancel = Frame(ready, 2);
        cancel.Cancel = new Cancel();
        Assert.That(connection.Dispatch(cancel).EndStream, Is.True);
        AssertCode(() => connection.CommitBlock(operation, Executed(operation)), StatusCode.Aborted);
        AssertCode(() => registry.Begin("second", Anchor()), StatusCode.ResourceExhausted);
        connection.FinishOperation(operation);
        Assert.That(registry.Begin("second", Anchor()).Id.Length, Is.EqualTo(32));
    }

    [Test]
    public void Connection_ResumeWrongRollup_DoesNotFenceOriginalAttachment()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection original = new(registry, "first", 1);
        ServerFrame ready = original.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        StreamingConnection wrong = new(registry, "first", 2);
        ServerFrame rejected = wrong.Dispatch(new ClientFrame { SessionId = ready.SessionId, RequestId = 7, Resume = new Resume() }).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((rejected.SessionId.IsEmpty, rejected.Epoch, rejected.Rejected.Code), Is.EqualTo((true, 0UL, (int)StatusCode.NotFound)));
            Assert.That(original.Dispatch(Frame(ready, 8)).Response!.Epoch, Is.EqualTo(1));
        }
    }

    [Test]
    public void Connection_DetachFencesLateWork_AndPreservesSessionForResume()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection original = new(registry, "first", 1);
        ServerFrame ready = original.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ClientFrame block = Frame(ready, 1);
        block.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() };
        SessionOperation pending = original.Dispatch(block).Operation!;
        original.Detach();
        AssertCode(() => original.CommitBlock(pending, Executed(pending)), StatusCode.Aborted);
        original.FinishOperation(pending);
        StreamingConnection resumed = new(registry, "first", 1);
        ServerFrame newer = resumed.Dispatch(new ClientFrame { SessionId = ready.SessionId, Resume = new Resume() }).Response!;
        Assert.That((newer.Epoch, newer.Ready.ValidatedThrough), Is.EqualTo((2UL, 10UL)));
    }

    [TestCase("id")]
    [TestCase("epoch")]
    public void Connection_WrongFrameBinding_DoesNotChangeProgress(string wrong)
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ClientFrame cancel = Frame(ready, 7);
        cancel.Cancel = new Cancel();
        if (wrong == "id") cancel.SessionId = Hash(99);
        else cancel.Epoch++;
        ServerFrame rejected = connection.Dispatch(cancel).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((rejected.SessionId.IsEmpty, rejected.Epoch, rejected.RequestId, rejected.Rejected.Code, rejected.Rejected.ValidatedThrough, rejected.Rejected.ValidatedHash.IsEmpty),
            Is.EqualTo((true, 0UL, 7UL, (int)StatusCode.PermissionDenied, 0UL, true)));
            Assert.That(connection.Dispatch(Frame(ready, 8)).Response!.Rejected.Code, Is.EqualTo((int)StatusCode.Unimplemented));
        }
    }

    [Test]
    public void Connection_FinalizeProof_EndsStream_AndKeepsSessionResumable()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        Commit(connection, ready, 1);
        ClientFrame finalize = Frame(ready, 2);
        finalize.Finalize = new Finalize
        {
            FromBlock = 11,
            ToBlock = 11,
            TerminalHash = Hash(11),
            Settlement = new SettlementInput { AbiCalldata = Hash(50) },
        };
        SessionOperation pending = connection.Dispatch(finalize).Operation!;
        Assert.That(pending.CopyBlocks()[0].Number, Is.EqualTo(11));
        ServerFrame response = connection.CompleteProof(pending, new Proof { PublicInputsHash = Hash(70), Proof_ = Hash(71) });
        Assert.That((response.RequestId, response.Epoch), Is.EqualTo((2UL, 1UL)));
        Assert.Throws<InvalidOperationException>(() => connection.Dispatch(Frame(ready, 3)));
        connection.FinishOperation(pending);
        StreamingConnection resumed = new(registry, "first", 1);
        ServerFrame newer = resumed.Dispatch(new ClientFrame { SessionId = ready.SessionId, Resume = new Resume() }).Response!;
        Assert.That(newer.Ready.ValidatedThrough, Is.EqualTo(11));
    }

    [Test]
    public void Connection_BackendRejection_IsCorrelated_AndAllowsRetryAfterDrain()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ClientFrame block = Frame(ready, 1);
        block.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() };
        SessionOperation pending = connection.Dispatch(block).Operation!;
        ServerFrame rejected = connection.RejectOperation(pending, new Status(StatusCode.FailedPrecondition, "execution rejected"));
        Assert.That((rejected.RequestId, rejected.Rejected.Code, rejected.Rejected.ValidatedThrough, rejected.Rejected.ValidatedHash),
            Is.EqualTo((1UL, (int)StatusCode.FailedPrecondition, 10UL, Hash(1))));
        connection.FinishOperation(pending);
        Commit(connection, ready, 2);
        ServerFrame unsupported = connection.Dispatch(Frame(ready, 3)).Response!;
        Assert.That((unsupported.Rejected.Code, unsupported.Rejected.ValidatedThrough, unsupported.Rejected.ValidatedHash),
            Is.EqualTo(((int)StatusCode.Unimplemented, 11UL, Hash(11))));
    }

    [Test]
    public void Capacity_DetachedOldestSessionIsEvictedWithoutTouchingActiveSessions()
    {
        using StreamingSessionRegistry registry = Registry(2);
        StreamingConnection first = new(registry, "first", 1);
        ServerFrame firstReady = first.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        first.Detach();
        StreamingConnection active = new(registry, "first", 1);
        ServerFrame activeReady = active.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        ServerFrame replacement = new StreamingConnection(registry, "second", 1).Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacement.Ready, Is.Not.Null);
            AssertCode(() => registry.ResumeAttachment("first", firstReady.SessionId, 1), StatusCode.NotFound);
            Assert.That(registry.ResumeAttachment("first", activeReady.SessionId, 1).Session.Id, Is.EqualTo(activeReady.SessionId));
        }
    }

    [Test]
    public void Capacity_SessionStillOwned_IsNotEvicted([Values("active", "resumed")] string state)
    {
        using StreamingSessionRegistry registry = Registry(1);
        StreamingConnection first = new(registry, "first", 1);
        ServerFrame ready = first.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        if (state == "resumed")
            new StreamingConnection(registry, "first", 1).Dispatch(new ClientFrame { SessionId = ready.SessionId, Resume = new Resume() });
        if (state != "active") first.Detach();
        StreamingConnection other = new(registry, "second", 1);
        ServerFrame rejected = other.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        Assert.That(rejected.Rejected.Code, Is.EqualTo((int)StatusCode.ResourceExhausted), "capacity cannot evict an attached session, whoever asks");
    }

    [Test]
    public void Capacity_DetachedSessionWithRunningWorker_IsEvictedAndFencesLateWork()
    {
        using StreamingSessionRegistry registry = Registry(1);
        StreamingSession first = registry.Begin("first", Anchor());
        using SessionOperation pending = first.AdmitBlock(first.Binding, 2, Block());
        registry.Detach(first, first.Binding);
        StreamingSession replacement = registry.Begin("second", Anchor());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replacement.Id, Is.Not.EqualTo(first.Id), "upstream evicts any disconnected session, even with work still draining");
            AssertCode(() => first.CommitBlock(pending, Executed(pending)), StatusCode.Aborted);
            AssertCode(() => registry.ResumeAttachment("first", first.Id, 1), StatusCode.NotFound);
        }
    }

    [Test]
    public void Capacity_FailedBegin_KeepsTheDetachedSessionResumable()
    {
        using StreamingSessionRegistry registry = Registry(1);
        StreamingConnection first = new(registry, "first", 1);
        ServerFrame ready = first.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        first.Detach();
        Begin invalid = Anchor();
        invalid.AnchorHash = ByteString.Empty;
        AssertCode(() => registry.Begin("second", invalid), StatusCode.InvalidArgument);
        Assert.That(registry.ResumeAttachment("first", ready.SessionId, 1).Session.Id, Is.EqualTo(ready.SessionId),
            "an invalid Begin is rejected before it can evict retained progress");
    }

    [Test]
    public void RepeatControl_Rollup0Binding_RetainsEmptyErrorCursor_ForeignBindingNeverDisclosesIt()
    {
        const int expectedLength = 0;
        using StreamingSessionRegistry registry = Registry(2);
        StreamingConnection connection = new(registry, "first", 1);
        ServerFrame ready = connection.Dispatch(new ClientFrame { RequestId = 1, Begin = Anchor() }).Response!;
        ClientFrame repeated = Frame(ready, 2);
        repeated.Resume = new Resume();
        ServerFrame current = connection.Dispatch(repeated).Response!;
        repeated.SessionId = Hash(99);
        ServerFrame foreign = connection.Dispatch(repeated).Response!;
        repeated.SessionId = ready.SessionId;
        repeated.Epoch++;
        ServerFrame stale = connection.Dispatch(repeated).Response!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That((current.SessionId.Length, foreign.SessionId.Length, stale.SessionId.Length), Is.EqualTo((expectedLength, 0, 0)));
            Assert.That((foreign.Rejected.ValidatedHash.Length, stale.Rejected.ValidatedHash.Length), Is.EqualTo((0, 0)));
        }
    }

    [Test]
    public void Capacity_OldestCreatedDetachedSession_IsEvictedFirst()
    {
        using StreamingSessionRegistry registry = Registry(2);
        StreamingConnection a = new(registry, "first", 1);
        ServerFrame aReady = a.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        StreamingConnection b = new(registry, "first", 1);
        ServerFrame bReady = b.Dispatch(new ClientFrame { Begin = Anchor() }).Response!;
        b.Detach();
        a.Detach();
        Assert.That(new StreamingConnection(registry, "first", 1).Dispatch(new ClientFrame { Begin = Anchor() }).Response!.Ready, Is.Not.Null);
        AssertCode(() => registry.ResumeAttachment("first", aReady.SessionId, 1), StatusCode.NotFound);
        Assert.That(registry.ResumeAttachment("first", bReady.SessionId, 1).Session.Id, Is.EqualTo(bReady.SessionId),
            "eviction follows creation order, as upstream does, not detach order");
    }

    [TestCase(false, 64, 128, TestName = "Caps_Rollup0_MatchesUpstream")]
    [TestCase(true, 8, 8, TestName = "Caps_RollupX_MatchesUpstream")]
    public void Caps_EachProfile_MatchesUpstream(bool rollupX, int sessions, int streams)
    {
        StreamingProfile profile = rollupX ? RollupXProvingProfile.Instance : Rollup0ProvingProfile.Instance;
        Assert.That((profile.MaxSessions, profile.MaxStreams), Is.EqualTo((sessions, streams)));
    }

    internal static ByteString BlobBatch() => ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(
        new SettlementBatch([], [], [], UInt256.Zero, UInt256.Zero, [], [], [UInt256.Zero], [], [], 0, false)));

    private static void Commit(StreamingConnection connection, ServerFrame ready, ulong requestId)
    {
        ClientFrame block = Frame(ready, requestId);
        block.Block = new Nethermind.Eez.Prove.V2.Block { Data = Block() };
        SessionOperation operation = connection.Dispatch(block).Operation!;
        connection.CommitBlock(operation, Executed(operation));
        connection.FinishOperation(operation);
    }

    private static StreamingSessionRegistry Registry(int count = 4) => new(count, new WindowLimits(8, 1000, 16), Rollup0ProvingProfile.Instance.Protocol);
    private static Begin Anchor() => new() { RollupId = 1, AnchorNumber = 10, AnchorHash = Hash(1), AnchorStateRoot = Hash(2) };
    private static ClientFrame Frame(ServerFrame ready, ulong requestId) => new() { SessionId = ready.SessionId, Epoch = ready.Epoch, RequestId = requestId };
    private static ByteString Hash(byte value)
    {
        byte[] bytes = new byte[32];
        bytes.AsSpan().Fill(value);
        return ByteString.CopyFrom(bytes);
    }
    private static BlockWitness Block() => new()
    {
        Number = 11,
        Hash = Hash(11),
        ParentHash = Hash(1),
        Rlp = Hash(11),
        Witness = new ExecutionWitness(),
    };
    private static ExecutedStreamingBlock Executed(SessionOperation operation) => new(11, Hash(11), Hash(1), operation.PreStateRoot, Hash(31));
    private static void AssertCode(Action action, StatusCode code) => Assert.That(Assert.Throws<RpcException>(action)!.StatusCode, Is.EqualTo(code));
}
