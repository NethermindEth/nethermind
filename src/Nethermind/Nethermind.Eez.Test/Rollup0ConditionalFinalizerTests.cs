// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Prove;
using Nethermind.Eez.Prove.V2;
using L1PostingContext = Nethermind.Eez.Prove.V2.L1PostingContext;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using NUnit.Framework;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;
using SettlementBatch = Nethermind.Eez.Execution.Settlement.PostBatch;
using StreamBlock = Nethermind.Eez.Prove.V2.Block;

namespace Nethermind.Eez.Test;

[TestFixture(StatelessFixtures.Window84, 79, 84)]
public class Rollup0ConditionalFinalizerTests(string fixture, int from, int to)
{
    private readonly string _fixture = fixture;
    private RecordedWindow _window = null!;
    private EezSettlementContext _context = null!;
    private Begin _predecessor = null!;
    private Rollup0ConditionalFinalizer _finalizer = null!;
    private StreamingBlockExecutor _executor = null!;

    [SetUp]
    public void SetUp()
    {
        _window = AttesterTests.Window(_fixture);
        SettlementBatch recorded = EezCalldata.DecodePostAndVerifyBatch(_window.Calldata.Span);
        _window.Calldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(recorded with { Proofs = [[]] }));
        BlockHeader parent = Rlp.Decode<BlockHeader>(_window.Blocks[0].Witness.Headers.Single().ToByteArray())!;
        ISpecProvider specs = StatelessFixtures.ReadSpecProvider(_fixture, "chain-config.json");
        JsonElement oracle = StatelessFixtures.ReadJson(_fixture, "oracle.json");
        _context = new EezSettlementContext(1, specs.ChainId, new Address(oracle.GetProperty("proof_system").GetString()!),
            new ValueHash256(oracle.GetProperty("proof_system_vkey").GetString()!), 2);
        _predecessor = new Begin
        {
            RollupId = 1,
            AnchorNumber = parent.Number,
            AnchorHash = ByteString.CopyFrom(parent.Hash!.Bytes),
            AnchorStateRoot = ByteString.CopyFrom(parent.StateRoot!.Bytes)
        };
        _finalizer = new Rollup0ConditionalFinalizer(new AttestationPipeline(specs, _context, LimboLogs.Instance), new EezAttestationSigner(AttesterServer.AttesterKey));
        _executor = new StreamingBlockExecutor(specs, EezChainRules.Rollup0, LimboLogs.Instance);
    }

    [Test]
    public async Task Run_RecordedWindowWithOwnedEvidence_ReturnsIndependentReferenceProofAndEof()
    {
        using StreamingSessionRegistry registry = new(4, new WindowLimits(8, 16 * 1024 * 1024, 100_000), Rollup0ProvingProfile.Instance.Protocol);
        BackendAdmission admission = new(NullLogger<BackendAdmission>.Instance);
        RecordingLogger logger = new();
        StreamingTransport transport = new(registry, admission, _executor,
            new StreamingTransportLimits(2, 16 * 1024 * 1024, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1)),
            1, logger, finalize: _finalizer.Finalize);
        StreamingTransportTests.Reader input = new();
        StreamingTransportTests.Writer output = new();
        Dictionary<ulong, TaskCompletionSource> acknowledged = [];
        for (ulong number = (ulong)from - 1; number <= (ulong)to; number++)
            acknowledged.Add(number, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        output.OnWrite = frame =>
        {
            if (frame.Ready is not null) acknowledged[frame.Ready.ValidatedThrough].TrySetResult();
            if (frame.Validated is not null) acknowledged[frame.Validated.Number].TrySetResult();
            if (frame.Rejected is not null) throw new InvalidOperationException(frame.Rejected.Message);
            return Task.CompletedTask;
        };
        input.Add(() => new ClientFrame { RequestId = 1, Begin = _predecessor });
        foreach (BlockWitness block in _window.Blocks)
        {
            input.AddAsync(async () =>
            {
                await acknowledged[block.Number - 1].Task;
                return Bound(output, block.Number, new StreamBlock { Data = block });
            });
        }
        input.AddAsync(async () =>
        {
            await acknowledged[(ulong)to].Task;
            return Bound(output, 99, Finalization());
        });
        await transport.Run(input, output, "composer", CancellationToken.None);
        await admission.WaitUntilIdle();
        JsonElement evidence = JsonSerializer.Deserialize<JsonElement>(logger.Messages.Single(message => message.Contains("eez.proof_signer.window_signed"))).GetProperty("fields");
        Assert.That((evidence.GetProperty("event_name").GetString(), evidence.GetProperty("rpc_version").GetInt32(),
            evidence.GetProperty("wire").GetString(), evidence.GetProperty("validated_from_block").GetInt32(),
            evidence.GetProperty("validated_to_block").GetInt32(), evidence.GetProperty("recomputed_public_inputs_hash").GetString()),
            Is.EqualTo(("eez.proof_signer.window_signed", 2, "prove.v2", from, to, ExpectedHash())), "wire evidence must name the actual protocol, validated range and independent digest");
        Proof proof = output.Frames[^1].Proof;
        Assert.That(proof, Is.Not.Null, "the validated window must produce a terminal Proof");
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(Hex(proof.PublicInputsHash), Is.EqualTo(ExpectedHash()), "independent recorded public inputs");
        Assert.That(Hex(proof.Proof_), Is.EqualTo(ExpectedSignature()), "independent signature");
        Assert.That((output.Frames.Count, output.Frames[^1].RequestId), Is.EqualTo((8, 99UL)));
    }

    [TestCase("blobs", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMissingBlobSelection_Rejects")]
    [TestCase("blobs-context", StatusCode.InvalidArgument)]
    [TestCase("context", StatusCode.InvalidArgument)]
    [TestCase("block", StatusCode.FailedPrecondition)]
    [TestCase("sender", StatusCode.FailedPrecondition)]
    [TestCase("rollup", StatusCode.FailedPrecondition)]
    [TestCase("destination", StatusCode.FailedPrecondition)]
    [TestCase("truncated", StatusCode.InvalidArgument)]
    [TestCase("chain", StatusCode.InvalidArgument)]
    [TestCase("number", StatusCode.InvalidArgument)]
    [TestCase("short", StatusCode.InvalidArgument)]
    [TestCase("long", StatusCode.InvalidArgument)]
    [TestCase("zero-parent", StatusCode.InvalidArgument)]
    [TestCase("zero-time", StatusCode.InvalidArgument)]
    [TestCase("wrong-time", StatusCode.InvalidArgument)]
    [TestCase("parent", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalFalseParent_Rejects")]
    [TestCase("terminal", StatusCode.FailedPrecondition, TestName = "Finalize_FalseSettlementRoot_RejectsRealExecutionWithoutProof")]
    [TestCase("proofsystem", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongProofSystem_Rejects")]
    [TestCase("no-proof-system", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMissingProofSystem_Rejects")]
    [TestCase("proof-index", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongProofIndex_Rejects")]
    [TestCase("immediate", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongImmediateCount_Rejects")]
    [TestCase("static-count", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalStaticCount_Rejects")]
    [TestCase("expected-root", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalExpectedRoot_Rejects")]
    [TestCase("blob-context", StatusCode.InvalidArgument, TestName = "Finalize_ConditionalMalformedContext_PrecedesBlobSelection")]
    [TestCase("blob-selection", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongBlobIndex_Rejects")]
    [TestCase("blob-duplicate", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalDuplicateBlobIndex_Rejects")]
    [TestCase("blob-mixed", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMixedCalldataAndBlobs_Rejects")]
    [TestCase("blob-missing", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMissingBlobInput_Rejects")]
    [TestCase("blob-profile", StatusCode.Unimplemented, TestName = "Finalize_ConditionalStructuredBlobProfile_RemainsUnsupported")]
    [TestCase("cancelled", StatusCode.Aborted, TestName = "Finalize_ConditionalCancelledSession_Rejects")]
    public async Task Finalize_InvalidSettlement_FailsBeforeEvidenceAndAllowsValidRetry(string mutation, StatusCode code)
    {
        StreamingSession session = ExecutedSession();
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, Mutated(mutation));
        if (mutation == "cancelled") session.Cancel(session.Binding, 100);
        RpcException exception = (await Assert.ThrowsAsync<RpcException>(() => _finalizer.Finalize(operation, CancellationToken.None)))!;
        Assert.That(exception.StatusCode, Is.EqualTo(code), "conditional admission cannot bypass settlement validation or session-owned signing");
        if (mutation == "cancelled") return;
        Assert.That(session.Ready(session.Binding, 100).Ready.ValidatedThrough, Is.EqualTo((ulong)to), "invalid settlement cannot consume the validated prefix");
        operation.Dispose();
        using SessionOperation retry = session.AdmitFinalize(session.Binding, 101, Finalization());
        Assert.That(Hex((await _finalizer.Finalize(retry, CancellationToken.None)).PublicInputsHash), Is.EqualTo(ExpectedHash()),
            "the unchanged prefix still produces the independent valid digest");
    }

    [Test]
    public async Task Finalize_WithoutPostingContext_SignsOnlyWindowsWithoutSystemTransactions()
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        finalization.Settlement.PostingContext = null;
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        Assert.That(Hex((await _finalizer.Finalize(operation, CancellationToken.None)).PublicInputsHash), Is.EqualTo(ExpectedHash()));
    }

    [Test]
    public async Task Finalize_LivePostingContext_SignsTheTargetBoundDigest()
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        ulong timestamp = Rlp.Decode<Nethermind.Core.Block>(_window.Blocks[^1].Rlp.ToByteArray())!.Timestamp;
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(finalization.Settlement.AbiCalldata.Span) with { BlockNumber = ulong.MaxValue };
        finalization.Settlement.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch));
        finalization.Settlement.PostingContext = new L1PostingContext { ParentHash = ByteString.CopyFrom(TestItem.KeccakA.Bytes), TargetTimestamp = timestamp };
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        Proof proof = await _finalizer.Finalize(operation, CancellationToken.None);
        ValueHash256 expected = LiveDigest(batch, _context, new L1PostingTarget(timestamp, TestItem.KeccakA));
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(Hex(proof.PublicInputsHash), Is.EqualTo(expected.Bytes.ToHexString(true)), "the posting context reaches the verifier as the L1 target");
        Assert.That(Hex(proof.PublicInputsHash), Is.Not.EqualTo(ExpectedHash()), "the live target changes the digest");
        Assert.That(Hex(proof.Proof_), Is.EqualTo(new EezAttestationSigner(AttesterServer.AttesterKey).Sign(expected).ToHexString(true)));
    }

    internal static ValueHash256 LiveDigest(SettlementBatch batch, EezSettlementContext context, L1PostingTarget target) =>
        PublicInputs.Compute(PostBatchRules.EntryHashes(batch), [], [], batch.CallData,
            [new RollupProofAssignment(context.RollupId, [0], [context.VerificationKey], target.CustomData())], 1, Address.Zero)[0];

    [Test]
    public async Task Finalize_L2OnlyProfile_PreservesIndependentDigestWhenConsensusContractsAreAbsent()
    {
        ISpecProvider specs = StatelessFixtures.ReadSpecProvider(_fixture, "chain-config.json");
        EezChainRules rules = EezChainRules.Rollup0.WithoutConsensusLayerCalls();
        _executor = new StreamingBlockExecutor(specs, rules, LimboLogs.Instance);
        Rollup0ConditionalFinalizer finalizer = new(new AttestationPipeline(specs, _context, LimboLogs.Instance, rules), new EezAttestationSigner(AttesterServer.AttesterKey));
        StreamingSession session = ExecutedSession();
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, Finalization());
        Assert.That(Hex((await finalizer.Finalize(operation, CancellationToken.None)).PublicInputsHash), Is.EqualTo(ExpectedHash()));
    }

    [TestCase(0, TestName = "Finalize_ConditionalNoProofSlots_ReturnsIndependentProof")]
    [TestCase(1, TestName = "Finalize_ConditionalEmptyProofSlot_ReturnsIndependentProof")]
    [TestCase(2, TestName = "Finalize_ConditionalInheritedProof_ReturnsIndependentProof")]
    [TestCase(3, TestName = "Finalize_ConditionalInheritedProofCount_ReturnsIndependentProof")]
    public async Task Finalize_ConditionalProofEncoding_ReturnsIndependentOracle(int encoding)
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(finalization.Settlement.AbiCalldata.Span);
        finalization.Settlement.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch with { Proofs = encoding switch { 0 => [], 1 => [[]], 2 => [[1, 2, 3]], _ => [[1], [2]] } }));
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        Proof proof = await _finalizer.Finalize(operation, CancellationToken.None);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(Hex(proof.PublicInputsHash), Is.EqualTo(ExpectedHash()), "proof slots do not alter validated public inputs");
        Assert.That(Hex(proof.Proof_), Is.EqualTo(ExpectedSignature()), "the expected signature matches the independent vector");
    }

    [TestCase("Resume", TestName = "SignCurrent_ResumedSession_RejectsStaleWorker")]
    [TestCase("Rewind", TestName = "SignCurrent_RewoundSession_RejectsStaleWorker")]
    [TestCase("Cancel", TestName = "SignCurrent_CancelledSession_RejectsStaleWorker")]
    [TestCase("Dispose", TestName = "SignCurrent_DisposedOperation_RejectsStaleWorker")]
    public void SignCurrent_ControlChange_RejectsBeforeSigner(string control)
    {
        StreamingSession session = ExecutedSession();
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, Finalization());
        switch (control)
        {
            case "Resume": session.ResumeAttachment("composer"); break;
            case "Rewind": session.RewindAttachment(session.Binding, 100, _predecessor.AnchorHash); break;
            case "Cancel": session.Cancel(session.Binding, 100); break;
            case "Dispose": operation.Dispose(); break;
        }
        Assert.That(() => operation.SignCurrent(new EezAttestationSigner(AttesterServer.AttesterKey), default, CancellationToken.None),
            Throws.TypeOf<RpcException>().With.Property(nameof(RpcException.StatusCode)).EqualTo(StatusCode.Aborted), "signing and session ownership are checked in the same critical section");
    }

    [Test]
    public void SignCurrent_CancelledToken_StopsBeforeSigner()
    {
        StreamingSession session = ExecutedSession();
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, Finalization());
        Assert.That(() => operation.SignCurrent(new EezAttestationSigner(AttesterServer.AttesterKey), default, new CancellationToken(true)),
            Throws.InstanceOf<OperationCanceledException>(), "cancellation is checked while the signing operation owns the session");
    }

    private StreamingSession ExecutedSession()
    {
        StreamingSession session = new("composer", _predecessor, new WindowLimits(8, 16 * 1024 * 1024, 100_000), Rollup0ProvingProfile.Instance.Protocol);
        foreach (BlockWitness block in _window.Blocks)
        {
            using SessionOperation operation = session.AdmitBlock(session.Binding, block.Number, block);
            session.CommitBlock(operation, _executor.Execute(operation, CancellationToken.None));
        }
        return session;
    }

    private Finalize Mutated(string mutation)
    {
        Finalize finalization = Finalization();
        SettlementInput settlement = finalization.Settlement;
        if (mutation == "truncated")
        {
            settlement.AbiCalldata = ByteString.CopyFrom(settlement.AbiCalldata.ToByteArray()[..^1]);
            return finalization;
        }
        if (mutation is "context" or "blobs-context") settlement.PostingContext = new L1PostingContext();
        if (mutation is "blobs" or "blobs-context") settlement.Blobs.Add(ByteString.CopyFrom(new byte[32]));
        if (mutation is "chain" or "number" or "short" or "long" or "zero-parent" or "zero-time" or "wrong-time")
        {
            ulong timestamp = Rlp.Decode<Nethermind.Core.Block>(_window.Blocks[^1].Rlp.ToByteArray())!.Timestamp;
            L1PostingContext posting = settlement.PostingContext = new L1PostingContext { ParentHash = ByteString.CopyFrom(TestItem.KeccakA.Bytes), TargetTimestamp = timestamp };
            switch (mutation)
            {
                case "chain": posting.ChainId = 1; break;
                case "number": posting.ParentNumber = 1; break;
                case "short": posting.ParentHash = ByteString.CopyFrom(new byte[31]); break;
                case "long": posting.ParentHash = ByteString.CopyFrom(new byte[33]); break;
                case "zero-parent": posting.ParentHash = ByteString.CopyFrom(new byte[32]); break;
                case "zero-time": posting.TargetTimestamp = 0; break;
                case "wrong-time": posting.TargetTimestamp++; break;
            }
        }
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(settlement.AbiCalldata.Span);
        batch = mutation switch
        {
            "block" => batch with { BlockNumber = 1 },
            "sender" => batch with { BindMsgSenderInPublicInput = true },
            "rollup" => batch with { RollupIdsWithProofSystems = [new RollupProofSystems(2, [0])] },
            "proofsystem" => batch with { ProofSystems = [TestItem.AddressA] },
            "no-proof-system" => batch with { ProofSystems = [] },
            "proof-index" => batch with { RollupIdsWithProofSystems = [new RollupProofSystems(_context.RollupId, [1])] },
            "immediate" => batch with { ImmediateEntryCount = batch.ImmediateEntryCount + 1 },
            "static-count" => batch with { ImmediateStaticEntryCount = 1 },
            "expected-root" => batch with { ExpectedRoots = [new ExpectedRoot(_context.RollupId, TestItem.KeccakA.ValueHash256)] },
            _ => batch,
        };
        if (mutation == "destination") batch.Entries[0] = batch.Entries[0] with { DestinationRollupId = 2 };
        if (mutation == "blob-context")
        {
            settlement.Blobs.Add(ByteString.CopyFrom(new byte[131072]));
            settlement.PostingContext = new L1PostingContext { ChainId = 1, ParentNumber = 1, TargetTimestamp = 1, ParentHash = ByteString.CopyFrom(new byte[32]) };
        }
        else if (mutation.StartsWith("blob-", StringComparison.Ordinal))
        {
            batch = batch with
            {
                BlobIndices = mutation == "blob-duplicate" ? [0, 0] : mutation == "blob-selection" ? [1] : [0],
                CallData = mutation == "blob-mixed" ? batch.CallData : [],
            };
            int count = mutation == "blob-missing" ? 0 : mutation == "blob-duplicate" ? 2 : 1;
            for (int i = 0; i < count; i++) settlement.Blobs.Add(ByteString.CopyFrom(new byte[131072]));
        }
        if (mutation is "parent" or "terminal")
        {
            RollupUpdate update = batch.Entries[0].RollupUpdates[0];
            batch.Entries[0].RollupUpdates[0] = mutation == "parent" ? update with { CurrentRoot = TestItem.KeccakA.ValueHash256 } : update with { NewRoot = TestItem.KeccakA.ValueHash256 };
        }
        settlement.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch));
        return finalization;
    }

    private JsonElement Oracle() => StatelessFixtures.ReadJson(_fixture, "oracle.json");

    private string ExpectedHash() => Oracle().GetProperty("public_inputs_hash").GetString()!;

    private string ExpectedSignature()
    {
        JsonElement oracle = Oracle();
        return (oracle.TryGetProperty("mined_proof", out JsonElement mined) ? mined : oracle.GetProperty("expected_test_signature")).GetString()!;
    }

    private static string Hex(ByteString bytes) => bytes.ToByteArray().ToHexString(true);

    private Finalize Finalization() => new()
    {
        FromBlock = (ulong)from,
        ToBlock = (ulong)to,
        TerminalHash = _window.Blocks[^1].Hash,
        Settlement = new SettlementInput
        {
            AbiCalldata = _window.Calldata,
        },
    };

    private static ClientFrame Bound(StreamingTransportTests.Writer output, ulong request, object operation)
    {
        ServerFrame attachment = output.Frames[^1];
        ClientFrame frame = new() { SessionId = attachment.SessionId, Epoch = attachment.Epoch, RequestId = request };
        if (operation is StreamBlock block) frame.Block = block;
        else frame.Finalize = (Finalize)operation;
        return frame;
    }

    private sealed class RecordingLogger : ILogger<StreamingTransport>
    {
        internal List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
