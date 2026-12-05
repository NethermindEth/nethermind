// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using Block = Nethermind.Core.Block;
using PostBatch = Nethermind.Eez.Execution.Settlement.PostBatch;
using static Nethermind.Eez.Test.StreamingTestData;

namespace Nethermind.Eez.Test;

[NonParallelizable]
public sealed class NativeStreamingSessionTests
{
    private const string Capture = UpstreamVectors.RollupXSigner + "native-offline-bidirectional";
    private static readonly WindowLimits DefaultLimits = new(64, 4 * 1024 * 1024, 100_000);
    private readonly List<ClientFrame> _frames = [];
    private readonly List<BlockWitness> _blocks = [];
    private NativeStreamingProfile _profile = null!;
    private StreamingBlockExecutor _executor = null!;

    internal static NativeStreamingProfile CurrentProfile() => new(
        NativeGenesisSnapshot.Load(File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "l2-genesis.json"))), L1Rules());

    [OneTimeSetUp]
    public async Task LoadUnchangedCapture()
    {
        _profile = CurrentProfile();
        _executor = new StreamingBlockExecutor(_profile, LimboLogs.Instance);
        byte[] request = File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "request.v2.protobuf"));
        Assert.That(ValueKeccak.Compute(request), Is.EqualTo(new ValueHash256("0xb2e42e07bef03c231f66973cd43afad57f3c5720d6ce7eb9e391a0e391dd3278")));
        using MemoryStream stream = new(request, writable: false);
        while (stream.Position < stream.Length)
        {
            ClientFrame frame = ClientFrame.Parser.ParseDelimitedFrom(stream);
            _frames.Add(frame);
            if (frame.Block is not null) _blocks.Add(frame.Block.Data);
        }
        Assert.That(_blocks, Has.Count.EqualTo(30));
        EezTxType.RegisterDecoders(_profile.Genesis.Rules, TxDecoder.Instance);
        await RollupXProvingProfile.Instance.InitializeAsync();
        Assert.That(KzgPolynomialCommitments.IsInitialized, Is.True, "the RollupX profile loads KZG before accepting blob-backed finalization");
    }

    [OneTimeTearDown]
    public void RestoreRecordedDecoder()
    {
        TxDecoder.Instance.RegisterDecoder(new EezNativeSystemTxDecoder(EezConstants.RollupXEezl2Address));
        TxDecoder.Instance.RegisterDecoder(new EezNativeHistoryTxDecoder());
    }

    [Test]
    public async Task Finalize_CurrentNativeCapture_UsesVersionedUnsignedPinRules(
        [Values("original", "fresh begin", "unrelated pin", "wrong L1 prefix")] string scenario)
    {
        using JsonDocument identity = JsonDocument.Parse(File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "identity.json")));
        JsonElement fields = identity.RootElement;
        EezSettlementContext context = new(fields.GetProperty("rollup_id").GetUInt64(), _profile.Genesis.Specs.ChainId,
            new Address(fields.GetProperty("proof_system").GetString()!),
            new ValueHash256(fields.GetProperty("vkey").GetString()!), _profile.Genesis.Rules.Schedule!.BlockIntervalSeconds);
        using PrivateKey key = new("8b3a350cf5c34c9194ca85829a2df0ec3153be0318b5e2d3348e872092edffba");
        NativeOfflineFinalizer finalizer = new(_profile, context, new Address(fields.GetProperty("registry_address").GetString()!),
            new Address(fields.GetProperty("rollup_manager_address").GetString()!), new EezAttestationSigner(key), LimboLogs.Instance);
        using StreamingSessionRegistry sessions = Registry();
        if (scenario == "fresh begin")
        {
            StreamingSession prior = sessions.Begin("composer", _frames[0].Begin, _frames[0].CalculateSize());
            for (int index = 0; index < _blocks.Count - 5; index++) Append(prior, _blocks[index]);
            sessions.Detach(prior, prior.Binding);
        }
        StreamingConnection connection = new(sessions, "composer", context.RollupId);
        ServerFrame previous = connection.Dispatch(_frames[0].Clone()).Response!;
        Assert.That(previous.Ready.ValidatedThrough, Is.EqualTo(_frames[0].Begin.AnchorNumber));
        foreach (BlockWitness block in _blocks)
        {
            SessionOperation append = connection.Dispatch(Frame(previous, block.Number + 1, block.Clone())).Operation!;
            try
            {
                ExecutedStreamingBlock executed = _executor.Execute(append, CancellationToken.None);
                if (scenario == "wrong L1 prefix" && ReferenceEquals(block, _blocks[0]))
                    executed = executed with { NativeBlock = executed.NativeBlock!.Value with { L1CheckpointHash = TestItem.KeccakA.ValueHash256 } };
                previous = connection.CommitBlock(append, executed);
            }
            finally { connection.FinishOperation(append); }
        }
        ClientFrame request = _frames[^1].Clone();
        request.SessionId = previous.SessionId;
        request.Epoch = previous.Epoch;
        if (scenario == "unrelated pin")
        {
            PostBatch batch = EezCalldata.DecodePostAndVerifyBatch(request.Finalize.Settlement.AbiCalldata.Span);
            request.Finalize.Settlement.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch with
            {
                ExpectedRoots = [new ExpectedRoot(context.RollupId, TestItem.KeccakA.ValueHash256)]
            }));
        }
        StreamingDispatch dispatched = connection.Dispatch(request);
        Assert.That(dispatched.Operation, Is.Not.Null, "the configured native route must reach the real finalizer");
        SessionOperation operation = dispatched.Operation!;
        try
        {
            if (scenario == "wrong L1 prefix")
            {
                RpcException? rejected = await Assert.ThrowsAsync<RpcException>(() => finalizer.Finalize(operation, CancellationToken.None));
                Assert.That(rejected!.StatusCode, Is.EqualTo(StatusCode.FailedPrecondition));
                return;
            }
            Proof proof = await finalizer.Finalize(operation, CancellationToken.None);
            ServerFrame completed = connection.CompleteProof(operation, proof);
            using JsonDocument response = JsonDocument.Parse(File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "response.json")));
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(completed.Proof, Is.EqualTo(proof), "the connection must publish the validated proof");
            Assert.That(Convert.ToHexStringLower(proof.PublicInputsHash.Span), Is.EqualTo(response.RootElement.GetProperty("public_inputs_hash").GetString()),
                "the native finalizer must reproduce the unchanged independently generated digest");
            Assert.That(Convert.ToHexStringLower(proof.Proof_.Span), Is.EqualTo(response.RootElement.GetProperty("signature").GetString()),
                "the native finalizer must reproduce the unchanged independently generated signature");
        }
        finally { connection.FinishOperation(operation); }
    }

    [Test]
    public void Append_UnchangedUpstreamCapture_ValidatesEveryBlockAndPublishesEvidenceWithItsAck()
    {
        StreamingSession session = Session();
        int headers = 0;
        foreach (BlockWitness input in _blocks)
        {
            ulong previous = session.Ready(session.Binding, 1).Ready.ValidatedThrough;
            using SessionOperation operation = Admit(session, input);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.Ready(session.Binding, 2).Ready.ValidatedThrough, Is.EqualTo(previous));
                Assert.That(operation.NativeHistoryLength, Is.EqualTo(headers));
            }
            ExecutedStreamingBlock result = _executor.Execute(operation, CancellationToken.None);
            headers += input.Witness.L1HeadersRlp.Count;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.NativeHistory!.Count, Is.EqualTo(headers));
                Assert.That(session.Ready(session.Binding, 3).Ready.ValidatedThrough, Is.EqualTo(previous), "execution alone cannot acknowledge a staged prefix");
            }
            ServerFrame ack = session.CommitBlock(operation, result);
            Block recorded = Rlp.Decode<Block>(input.Rlp.ToByteArray())!;
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(ack.Validated.Number, Is.EqualTo(input.Number));
            Assert.That(ack.Validated.Hash, Is.EqualTo(input.Hash));
            Assert.That(new ValueHash256(ack.Validated.PostStateRoot.Span), Is.EqualTo(recorded.Header.StateRoot!.ValueHash256));
        }
        Assert.That(headers, Is.GreaterThan(1), "the capture must extend its checked L1 evidence");
    }

    [Test]
    public void FailedExecutionOrHeaderSegment_CannotPublishStagedEvidence([Values("execution", "headers")] string invalid)
    {
        StreamingSession session = Session();
        BlockWitness changed = _blocks[0].Clone();
        if (invalid == "execution") changed.Rlp = ByteString.CopyFrom([0xff]);
        else changed.Witness.L1HeadersRlp.Add(ByteString.CopyFrom([0xc0]));
        using (SessionOperation rejected = Admit(session, changed))
            AssertCode(() => _executor.Execute(rejected, CancellationToken.None), StatusCode.FailedPrecondition);
        Assert.That(session.Ready(session.Binding, 1).Ready.ValidatedThrough, Is.EqualTo(_frames[0].Begin.AnchorNumber));
        using SessionOperation retry = Admit(session, _blocks[0]);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(retry.NativeHistory!.Count, Is.Zero, "a failed segment or block cannot poison the retained chain");
        Assert.That(session.CommitBlock(retry, _executor.Execute(retry, CancellationToken.None)).Validated.Hash, Is.EqualTo(_blocks[0].Hash));
    }

    [Test]
    public void ResumeRewindAndCancel_FencePendingNativeEvidence([Values("resume", "rewind", "cancel")] string control)
    {
        StreamingSession session = Session();
        int target = AppendUntilL1Evidence(session, out int before);
        using SessionOperation pending = Admit(session, _blocks[target]);
        ExecutedStreamingBlock result = _executor.Execute(pending, CancellationToken.None);
        Assert.That(result.NativeHistory!.Count, Is.GreaterThan(before));
        SessionBinding old = session.Binding;
        switch (control)
        {
            case "resume": session.ResumeAttachment("composer"); break;
            case "rewind": session.RewindAttachment(old, 90, _blocks[target - 1].Hash); break;
            default: session.Cancel(old, 90); break;
        }
        AssertCode(() => session.CommitBlock(pending, result), StatusCode.Aborted);
        if (control == "cancel")
        {
            Assert.That(session.CanRelease, Is.False);
            pending.Dispose();
            Assert.That(session.CanRelease, Is.True);
            return;
        }
        AssertCode(() => Admit(session, _blocks[target]), StatusCode.ResourceExhausted);
        pending.Dispose();
        using SessionOperation retry = Admit(session, _blocks[target]);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((retry.NativeHistoryLength, retry.NativeHistory!.Count), Is.EqualTo((before, before)));
        Assert.That(session.CommitBlock(retry, _executor.Execute(retry, CancellationToken.None)).Validated.Number, Is.EqualTo(_blocks[target].Number));
    }

    [Test]
    public void Rewind_UsesTheAcknowledgedL1CheckpointWhenReplayingTheDroppedSegment()
    {
        StreamingSession session = Session();
        int target = AppendUntilL1Evidence(session, out int before);
        Append(session, _blocks[target]);
        session.RewindAttachment(session.Binding, 90, _blocks[target - 1].Hash);
        session.ResumeAttachment("composer");
        using SessionOperation replay = Admit(session, _blocks[target]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(replay.NativeHistoryLength, Is.EqualTo(before));
            Assert.That(replay.NativeHistory!.Count, Is.GreaterThan(before), "the immutable bridge may retain a validated suffix while the execution cursor rewinds");
        }
        ExecutedStreamingBlock result = _executor.Execute(replay, CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(result.NativeHistory!.Count, Is.EqualTo(before + _blocks[target].Witness.L1HeadersRlp.Count));
        Assert.That(session.CommitBlock(replay, result).Validated.Hash, Is.EqualTo(_blocks[target].Hash));
    }

    [Test]
    public void Duplicate_RequiresAllCheckedWitnessFieldsToMatch([Values("state", "codes", "keys", "headers", "l1")] string field)
    {
        StreamingSession session = Session();
        Append(session, _blocks[0]);
        BlockWitness changed = _blocks[0].Clone();
        ExecutionWitness witness = changed.Witness;
        (field switch { "state" => witness.State, "codes" => witness.Codes, "keys" => witness.Keys, "headers" => witness.Headers, _ => witness.L1HeadersRlp })
            .Add(ByteString.CopyFrom([1]));
        AssertCode(() => Admit(session, changed), StatusCode.FailedPrecondition);
        Assert.That(session.Ready(session.Binding, 2).Ready.ValidatedHash, Is.EqualTo(_blocks[0].Hash));
    }

    [Test]
    public void FreshBegin_AfterPriorSession_RevalidatesEveryBlockIndependently([Values("different owner", "changed witness", "changed L1", "retired source")] string scenario)
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingSession prior = registry.Begin("composer", _frames[0].Begin, _frames[0].CalculateSize());
        BlockWitness block = _blocks[0].Clone();
        Append(prior, block);
        registry.Detach(prior, prior.Binding);
        StreamingSession retry = registry.Begin(scenario == "different owner" ? "other" : "composer", _frames[0].Begin, _frames[0].CalculateSize());
        if (scenario == "retired source") prior.Retire();
        if (scenario == "changed L1")
        {
            block.Witness.L1HeadersRlp.Add(ByteString.CopyFrom([0xc0]));
            AssertCode(() => Append(retry, block), StatusCode.FailedPrecondition);
            return;
        }
        if (scenario == "changed witness") block.Witness.Keys.Add(ByteString.CopyFrom(new byte[32]));
        Assert.That(Append(retry, block).Validated.Hash, Is.EqualTo(block.Hash));
    }

    [Test]
    public void Field5Quota_RejectsOneBelowTheCapturedWitness([Values] bool completeQuota)
    {
        const long items = 38;
        Assert.That((Items(_blocks[0]), _blocks[0].Witness.L1HeadersRlp.Count), Is.EqualTo((items, 1)));
        StreamingSession session = Session(new WindowLimits(64, 4 * 1024 * 1024, completeQuota ? items : items - 1));
        if (!completeQuota) AssertCode(() => Admit(session, _blocks[0]), StatusCode.ResourceExhausted);
        else Assert.That(Append(session, _blocks[0]).Validated.Hash, Is.EqualTo(_blocks[0].Hash));
    }

    [Test]
    public void Duplicate_AtFullQuota_ReusesTheValidatedArtifactWithoutAppendingL1Evidence([Values] bool byteQuota)
    {
        StreamingSession session = Session(byteQuota
            ? new WindowLimits(64, _frames[0].CalculateSize() + FrameSize(_blocks[0]), 100_000)
            : new WindowLimits(64, 4 * 1024 * 1024, Items(_blocks[0])));
        Append(session, _blocks[0]);
        using (SessionOperation duplicate = Admit(session, _blocks[0]))
        {
            Assert.That(duplicate.ReusedBlock, Is.Not.Null);
            ExecutedStreamingBlock cached = _executor.Execute(duplicate, CancellationToken.None);
            using IDisposable scope = Assert.EnterMultipleScope();
            Assert.That(cached, Is.SameAs(duplicate.ReusedBlock));
            Assert.That(session.CommitBlock(duplicate, cached).Validated.Hash, Is.EqualTo(_blocks[0].Hash));
        }
        AssertCode(() => Admit(session, _blocks[1]), StatusCode.ResourceExhausted);
    }

    [Test]
    public void Finalize_RollupXAggregateWireQuota_AcceptsExactLimitAndRejectsOneByteOver()
    {
        Finalize finalize = FinalizeOf(_blocks[0], blob: true);
        ClientFrame frame = new() { SessionId = ByteString.CopyFrom(new byte[32]), Epoch = 1, RequestId = 3, Finalize = finalize };
        StreamingSession session = Session(new WindowLimits(64, _frames[0].CalculateSize() + FrameSize(_blocks[0]) + frame.CalculateSize(), 100_000));
        Append(session, _blocks[0]);
        using (SessionOperation exact = session.AdmitFinalize(session.Binding, 3, finalize, frame.CalculateSize()))
            Assert.That(exact.TerminalTimestamp, Is.Not.Zero, "the exact aggregate wire size is admitted");
        finalize.Settlement.AbiCalldata = ByteString.CopyFrom([1, 1]);
        AssertCode(() => session.AdmitFinalize(session.Binding, 4, finalize, frame.CalculateSize()), StatusCode.ResourceExhausted);
        Assert.That(session.Ready(session.Binding, 5).Ready.ValidatedThrough, Is.EqualTo(_blocks[0].Number));
    }

    [Test]
    public void Rewind_RollupXMalformedAncestor_IsFailedPrecondition()
    {
        StreamingSession session = Session();
        SessionBinding binding = session.Binding;
        AssertCode(() => session.RewindAttachment(binding, 2, ByteString.Empty), StatusCode.FailedPrecondition);
        Assert.That((session.Binding, session.Ready(binding, 3).Ready.ValidatedThrough), Is.EqualTo((binding, _frames[0].Begin.AnchorNumber)));
    }

    [Test]
    public void RepeatControl_RollupXBinding_ReturnsOnlyItsOwnCursor()
    {
        using StreamingSessionRegistry registry = Registry();
        StreamingConnection connection = new(registry, "first", _frames[0].Begin.RollupId);
        ServerFrame ready = connection.Dispatch(_frames[0].Clone()).Response!;
        ClientFrame repeated = Frame(ready, 2, new Resume());
        ServerFrame current = connection.Dispatch(repeated).Response!;
        repeated.SessionId = ByteString.CopyFrom(new byte[32]);
        ServerFrame foreign = connection.Dispatch(repeated).Response!;
        repeated.SessionId = ready.SessionId;
        repeated.Epoch++;
        ServerFrame stale = connection.Dispatch(repeated).Response!;
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((current.SessionId.Length, foreign.SessionId.Length, stale.SessionId.Length), Is.EqualTo((32, 0, 0)));
        Assert.That((foreign.Rejected.ValidatedHash.Length, stale.Rejected.ValidatedHash.Length), Is.EqualTo((0, 0)));
    }

    [TestCase("attached", TestName = "RollupXCapacity_FinalProofDelivery_RetainsAttachment")]
    [TestCase("detached", TestName = "RollupXCapacity_CompletedDetachedProof_IsEvictable")]
    [TestCase("resumed", TestName = "RollupXCapacity_ResumedAfterProof_RejectsStaleDetach")]
    public void RollupXCapacity_CompletedProofRemainsOwnedUntilItsActualAttachmentDetaches(string state)
    {
        using StreamingSessionRegistry registry = Registry(1);
        ulong rollup = _frames[0].Begin.RollupId;
        StreamingConnection connection = new(registry, "first", rollup);
        ServerFrame ready = connection.Dispatch(_frames[0].Clone()).Response!;
        SessionOperation append = connection.Dispatch(Frame(ready, 2, _blocks[0].Clone())).Operation!;
        try { connection.CommitBlock(append, _executor.Execute(append, CancellationToken.None)); }
        finally { connection.FinishOperation(append); }
        SessionOperation operation = connection.Dispatch(Frame(ready, 3, FinalizeOf(_blocks[0], blob: true))).Operation!;
        ServerFrame proof = connection.CompleteProof(operation, SessionProof());
        connection.FinishOperation(operation);
        StreamingConnection replacement = new(registry, "first", rollup);
        if (state == "resumed")
            new StreamingConnection(registry, "first", rollup).Dispatch(new ClientFrame { SessionId = ready.SessionId, Resume = new Resume() });
        if (state != "attached") connection.Detach();
        ServerFrame result = replacement.Dispatch(_frames[0].Clone()).Response!;
        Assert.That(proof.Epoch, Is.EqualTo(ready.Epoch), "wire proof keeps its admitted epoch");
        if (state == "detached") Assert.That(result.Ready, Is.Not.Null, "completed and detached proof sessions release capacity");
        else Assert.That(result.Rejected.Code, Is.EqualTo((int)StatusCode.ResourceExhausted), "in-flight terminal delivery and a resumed owner remain protected");
    }

    [Test]
    public void CompleteProof_KeepsTheL1BridgeAndDroppedPrefixQuota([Values("bytes", "items")] string quota)
    {
        Finalize finalize = FinalizeOf(_blocks[1], blob: false);
        ClientFrame frame = new() { SessionId = ByteString.CopyFrom(new byte[32]), Epoch = 1, RequestId = 90, Finalize = finalize };
        long maxBytes = quota == "bytes" ? _frames[0].CalculateSize() + FrameSize(_blocks[0]) + FrameSize(_blocks[1]) + frame.CalculateSize() : 4 * 1024 * 1024;
        long maxItems = quota == "items" ? Items(_blocks[0]) + Items(_blocks[1]) : 100_000;
        StreamingSession session = Session(new WindowLimits(64, maxBytes, maxItems));
        Append(session, _blocks[0]);
        Append(session, _blocks[1]);
        using (SessionOperation operation = session.AdmitFinalize(session.Binding, 90, finalize, frame.CalculateSize()))
        {
            Assert.That(operation.NativeHistory!.Count, Is.EqualTo(_blocks[0].Witness.L1HeadersRlp.Count));
            // Only the session quota transition is under test; no settlement authorization or signing is claimed.
            session.CompleteProofAndFence(operation, SessionProof());
        }
        AssertCode(() => Admit(session, _blocks[2]), StatusCode.ResourceExhausted);
        Assert.That(session.RewindAttachment(session.Binding, 91, _blocks[0].Hash).Response.Ready.ValidatedThrough, Is.EqualTo(_blocks[0].Number));
    }

    [Test]
    public void BackendMustReturnCheckedEvidenceAndUseTheRegistryProfile()
    {
        StreamingSession session = Session();
        using SessionOperation operation = Admit(session, _blocks[0]);
        ExecutedStreamingBlock result = _executor.Execute(operation, CancellationToken.None);
        AssertCode(() => session.CommitBlock(operation, result with { NativeHistory = null }), StatusCode.FailedPrecondition);
        Assert.That(session.Ready(session.Binding, 1).Ready.ValidatedThrough, Is.EqualTo(_frames[0].Begin.AnchorNumber));
        StreamingBlockExecutor wrongOwner = new(new NativeStreamingProfile(_profile.Genesis, L1Rules()), LimboLogs.Instance);
        AssertCode(() => wrongOwner.Execute(operation, CancellationToken.None), StatusCode.FailedPrecondition);
        Assert.That(session.CommitBlock(operation, result).Validated.Hash, Is.EqualTo(_blocks[0].Hash));
    }

    [Test]
    public void NativeRegistryRequiresItsOwnedConfiguration_AndBindsTheFreshHistoryRuntime()
    {
        Assert.That(() => new StreamingSession("composer", _frames[0].Begin, DefaultLimits,
            RollupXProvingProfile.Instance.Protocol, _frames[0].CalculateSize()), Throws.ArgumentException);
        Assert.That(() => { using (new StreamingSessionRegistry(2, DefaultLimits, Rollup0ProvingProfile.Instance.Protocol, _profile)) { } }, Throws.ArgumentException);
        Assert.That(() => { using (new StreamingSessionRegistry(2, DefaultLimits, RollupXProvingProfile.Instance.Protocol)) { } }, Throws.ArgumentException);
        using StreamingSessionRegistry registry = Registry();
        StreamingSession session = registry.Begin("composer", _frames[0].Begin, _frames[0].CalculateSize());
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(Append(session, _blocks[0]).Validated.Hash, Is.EqualTo(_blocks[0].Hash));
        Assert.That(NativeProxyHistory.RuntimeHash,
            Is.EqualTo(new ValueHash256("0x3725e8abaa83c431d55a24c39d4327791423019e9c8a2702cc68e6201105baf7")), "the profile commits to the unchanged current upstream runtime");
    }

    private static NativeL1Rules L1Rules() => NativeL1Rules.LoadEthereum(File.ReadAllBytes(StatelessFixtures.PathOf(Capture, "l1-genesis.json")));

    private StreamingSessionRegistry Registry(int count = 2) => new(count, DefaultLimits, RollupXProvingProfile.Instance.Protocol, _profile);

    private StreamingSession Session(WindowLimits? limits = null) => new("composer", _frames[0].Begin, limits ?? DefaultLimits,
        RollupXProvingProfile.Instance.Protocol, _frames[0].CalculateSize(), _profile);

    private int AppendUntilL1Evidence(StreamingSession session, out int before)
    {
        int target = 1;
        while (_blocks[target].Witness.L1HeadersRlp.Count == 0) target++;
        before = 0;
        for (int index = 0; index < target; index++)
        {
            Append(session, _blocks[index]);
            before += _blocks[index].Witness.L1HeadersRlp.Count;
        }
        return target;
    }

    private static Finalize FinalizeOf(BlockWitness block, bool blob)
    {
        Finalize finalize = new()
        {
            FromBlock = block.Number,
            ToBlock = block.Number,
            TerminalHash = block.Hash,
            Settlement = new SettlementInput { AbiCalldata = ByteString.CopyFrom([1]) }
        };
        if (blob) finalize.Settlement.Blobs.Add(ByteString.CopyFrom([2]));
        return finalize;
    }

    private static Proof SessionProof() => new() { PublicInputsHash = ByteString.CopyFrom(new byte[32]), Proof_ = ByteString.CopyFrom([1]) };

    private static long Items(BlockWitness block) => (long)block.Witness.State.Count + block.Witness.Codes.Count
        + block.Witness.Keys.Count + block.Witness.Headers.Count + block.Witness.L1HeadersRlp.Count;

    private static int FrameSize(BlockWitness block) =>
        With(new ClientFrame { SessionId = ByteString.CopyFrom(new byte[32]), Epoch = 1, RequestId = 2 }, block).CalculateSize();

    private static SessionOperation Admit(StreamingSession session, BlockWitness input) =>
        session.AdmitBlock(session.Binding, input.Number + 1, input, FrameSize(input));

    private ServerFrame Append(StreamingSession session, BlockWitness input)
    {
        using SessionOperation operation = Admit(session, input);
        return session.CommitBlock(operation, _executor.Execute(operation, CancellationToken.None));
    }
}
