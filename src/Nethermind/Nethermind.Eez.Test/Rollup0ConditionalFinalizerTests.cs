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

[TestFixture(StatelessFixtures.Window84, 79, 84, false)]
[TestFixture("captured-devnet-window-468", 463, 468, true)]
public class Rollup0ConditionalFinalizerTests(string fixture, int from, int to, bool live)
{
    private readonly string _fixture = fixture;
    private List<ProveChunk> _chunks = null!;
    private EezSettlementContext _context = null!;
    private Begin _predecessor = null!;
    private Rollup0ConditionalFinalizer _finalizer = null!;
    private StreamingBlockExecutor _executor = null!;

    [SetUp]
    public void SetUp()
    {
        _chunks = live ? AttesterTests.LiveWindow(_fixture, from, to) : AttesterTests.Window(_fixture, from, to);
        SettlementBatch recorded = EezCalldata.DecodePostAndVerifyBatch(_chunks[0].Header.PostBatch.AbiCalldata.Span);
        _chunks[0].Header.PostBatch.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(recorded with { Proofs = [[]] }));
        BlockHeader parent = Rlp.Decode<BlockHeader>(_chunks[1].Block.Witness.Headers.Single().ToByteArray())!;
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
        for (int i = 1; i < _chunks.Count; i++)
        {
            BlockWitness block = _chunks[i].Block;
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
        JsonElement oracle = StatelessFixtures.ReadJson(_fixture, live ? "live-context-vector.json" : "oracle.json");
        JsonElement evidence = JsonSerializer.Deserialize<JsonElement>(logger.Messages.Single(message => message.Contains("eez.proof_signer.window_signed"))).GetProperty("fields");
        Assert.That((evidence.GetProperty("wire").GetString(), evidence.GetProperty("validated_from_block").GetInt32(),
            evidence.GetProperty("validated_to_block").GetInt32(), evidence.GetProperty("recomputed_public_inputs_hash").GetString()),
            Is.EqualTo(("prove.v2", from, to, oracle.GetProperty("public_inputs_hash").GetString())), "wire evidence must name the actual protocol, validated range and independent digest");
        Proof proof = output.Frames[^1].Proof;
        Assert.That(proof, Is.Not.Null, "the validated window must produce a terminal Proof");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(proof.PublicInputsHash.ToByteArray().ToHexString(true), Is.EqualTo(oracle.GetProperty("public_inputs_hash").GetString()), "independent recorded public inputs");
            Assert.That(proof.Proof_.ToByteArray().ToHexString(true), Is.EqualTo((oracle.TryGetProperty("mined_proof", out JsonElement mined) ? mined : oracle.GetProperty("expected_test_signature")).GetString()), "independent signature");
            Assert.That((output.Frames.Count, output.Frames[^1].RequestId), Is.EqualTo((8, 99UL)));
        }
    }

    [TestCase("blobs", StatusCode.FailedPrecondition)]
    [TestCase("blobs-context", StatusCode.InvalidArgument)]
    [TestCase("context", StatusCode.InvalidArgument)]
    [TestCase("block", StatusCode.FailedPrecondition)]
    [TestCase("sender", StatusCode.FailedPrecondition)]
    [TestCase("proofsystem", StatusCode.FailedPrecondition)]
    [TestCase("rollup", StatusCode.FailedPrecondition)]
    [TestCase("destination", StatusCode.FailedPrecondition)]
    [TestCase("static", StatusCode.FailedPrecondition)]
    [TestCase("truncated", StatusCode.InvalidArgument)]
    public async Task Finalize_InvalidSettlement_FailsBeforeEvidenceAndAllowsValidRetry(string mutation, StatusCode code)
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        if (mutation is "blobs" or "blobs-context")
        {
            finalization.Settlement.Blobs.Add(ByteString.CopyFrom(new byte[32]));
            if (mutation == "blobs-context") finalization.Settlement.PostingContext = new L1PostingContext();
        }
        else if (mutation == "context") finalization.Settlement.PostingContext = new L1PostingContext();
        else if (mutation == "truncated") finalization.Settlement.AbiCalldata = ByteString.CopyFrom(finalization.Settlement.AbiCalldata.ToByteArray()[..^1]);
        else
        {
            SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(finalization.Settlement.AbiCalldata.Span);
            batch = mutation switch
            {
                "block" => batch with { BlockNumber = 1 },
                "sender" => batch with { BindMsgSenderInPublicInput = true },
                "proofsystem" => batch with { ProofSystems = [TestItem.AddressC] },
                "rollup" => batch with { RollupIdsWithProofSystems = [new RollupProofSystems(2, [0])] },
                "missingproof" => batch with { Proofs = [] },
                "extraproof" => batch with { Proofs = [[], []] },
                "static" => batch with { ImmediateStaticEntryCount = 1 },
                _ => batch,
            };
            if (mutation == "destination") batch.Entries[0] = batch.Entries[0] with { DestinationRollupId = 2 };
            finalization.Settlement.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch));
        }
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        RpcException exception = (await Assert.ThrowsAsync<RpcException>(() => _finalizer.Finalize(operation, CancellationToken.None)))!;
        Assert.That((exception.StatusCode, session.Ready(session.Binding, 100).Ready.ValidatedThrough),
            Is.EqualTo((code, (ulong)to)), "invalid settlement cannot consume the validated prefix");
        operation.Dispose();
        using SessionOperation retry = session.AdmitFinalize(session.Binding, 101, Finalization());
        JsonElement oracle = StatelessFixtures.ReadJson(_fixture, live ? "live-context-vector.json" : "oracle.json");
        Assert.That((await _finalizer.Finalize(retry, CancellationToken.None)).PublicInputsHash.ToByteArray().ToHexString(true),
            Is.EqualTo(oracle.GetProperty("public_inputs_hash").GetString()), "the unchanged prefix still produces the independent valid digest");
    }

    private static readonly string[] InvalidLiveContexts = ["chain", "number", "short", "long", "zero-parent", "zero-time", "wrong-time"];

    [Test]
    public async Task Finalize_InvalidLiveContext_PreservesSessionForValidRetry([ValueSource(nameof(InvalidLiveContexts))] string mutation)
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        Nethermind.Core.Block terminal = Rlp.Decode<Nethermind.Core.Block>(_chunks[^1].Block.Rlp.ToByteArray())!;
        finalization.Settlement.PostingContext = new L1PostingContext
        {
            ParentHash = ByteString.CopyFrom(TestItem.KeccakA.Bytes),
            TargetTimestamp = terminal.Timestamp,
        };
        L1PostingContext posting = finalization.Settlement.PostingContext;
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
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        RpcException exception = (await Assert.ThrowsAsync<RpcException>(() => _finalizer.Finalize(operation, CancellationToken.None)))!;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCode.InvalidArgument));
            Assert.That(session.Ready(session.Binding, 100).Ready.ValidatedThrough, Is.EqualTo((ulong)to));
        }
        operation.Dispose();
        using SessionOperation retry = session.AdmitFinalize(session.Binding, 101, Finalization());
        JsonElement oracle = StatelessFixtures.ReadJson(_fixture, live ? "live-context-vector.json" : "oracle.json");
        Assert.That((await _finalizer.Finalize(retry, CancellationToken.None)).PublicInputsHash.ToByteArray().ToHexString(true),
            Is.EqualTo(oracle.GetProperty("public_inputs_hash").GetString()));
    }

    [Test]
    public async Task Finalize_WithoutPostingContext_SignsOnlyWindowsWithoutSystemTransactions()
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        finalization.Settlement.PostingContext = null;
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        if (live)
        {
            RpcException exception = (await Assert.ThrowsAsync<RpcException>(() => _finalizer.Finalize(operation, CancellationToken.None)))!;
            Assert.That(exception.StatusCode, Is.EqualTo(StatusCode.FailedPrecondition), "a historical window with system transactions needs live L1 context");
        }
        else
        {
            Assert.That((await _finalizer.Finalize(operation, CancellationToken.None)).PublicInputsHash.ToByteArray().ToHexString(true),
                Is.EqualTo(StatelessFixtures.ReadJson(_fixture, "oracle.json").GetProperty("public_inputs_hash").GetString()));
        }
    }

    [Test]
    public async Task Finalize_L2OnlyProfile_PreservesIndependentDigestWhenConsensusContractsAreAbsent()
    {
        ISpecProvider specs = StatelessFixtures.ReadSpecProvider(_fixture, "chain-config.json");
        EezChainRules rules = EezChainRules.Rollup0.WithoutConsensusLayerCalls();
        _executor = new StreamingBlockExecutor(specs, rules, LimboLogs.Instance);
        Rollup0ConditionalFinalizer finalizer = new(new AttestationPipeline(specs, _context, LimboLogs.Instance, rules), new EezAttestationSigner(AttesterServer.AttesterKey));
        StreamingSession session = ExecutedSession();
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, Finalization());
        Assert.That((await finalizer.Finalize(operation, CancellationToken.None)).PublicInputsHash.ToByteArray().ToHexString(true),
            Is.EqualTo(StatelessFixtures.ReadJson(_fixture, live ? "live-context-vector.json" : "oracle.json").GetProperty("public_inputs_hash").GetString()));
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
        JsonElement oracle = StatelessFixtures.ReadJson(_fixture, live ? "live-context-vector.json" : "oracle.json");
        Proof proof = await _finalizer.Finalize(operation, CancellationToken.None);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(proof.PublicInputsHash.ToByteArray().ToHexString(true), Is.EqualTo(oracle.GetProperty("public_inputs_hash").GetString()), "proof slots do not alter validated public inputs");
            Assert.That(proof.Proof_.ToByteArray().ToHexString(true), Is.EqualTo((oracle.TryGetProperty("mined_proof", out JsonElement mined) ? mined : oracle.GetProperty("expected_test_signature")).GetString()), "the expected signature matches the independent vector");
        }
    }

    [TestCase("parent", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalFalseParent_Rejects")]
    [TestCase("terminal", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalFalseTerminal_Rejects")]
    [TestCase("proofsystem", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongProofSystem_Rejects")]
    [TestCase("no-proof-system", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMissingProofSystem_Rejects")]
    [TestCase("proof-index", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongProofIndex_Rejects")]
    [TestCase("immediate", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongImmediateCount_Rejects")]
    [TestCase("static-count", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalStaticCount_Rejects")]
    [TestCase("expected-root", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalExpectedRoot_Rejects")]
    [TestCase("blobs", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMissingBlobSelection_Rejects")]
    [TestCase("blob-context", StatusCode.InvalidArgument, TestName = "Finalize_ConditionalMalformedContext_PrecedesBlobSelection")]
    [TestCase("blob-selection", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalWrongBlobIndex_Rejects")]
    [TestCase("blob-duplicate", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalDuplicateBlobIndex_Rejects")]
    [TestCase("blob-mixed", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMixedCalldataAndBlobs_Rejects")]
    [TestCase("blob-missing", StatusCode.FailedPrecondition, TestName = "Finalize_ConditionalMissingBlobInput_Rejects")]
    [TestCase("blob-profile", StatusCode.Unimplemented, TestName = "Finalize_ConditionalStructuredBlobProfile_RemainsUnsupported")]
    [TestCase("cancelled", StatusCode.Aborted, TestName = "Finalize_ConditionalCancelledSession_Rejects")]
    public async Task Finalize_ConditionalInvalidClaim_ReturnsNoProof(string mutation, StatusCode code)
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(finalization.Settlement.AbiCalldata.Span);
        batch = mutation switch
        {
            "proofsystem" => batch with { ProofSystems = [TestItem.AddressA] },
            "no-proof-system" => batch with { ProofSystems = [] },
            "proof-index" => batch with { RollupIdsWithProofSystems = [new RollupProofSystems(_context.RollupId, [1])] },
            "immediate" => batch with { ImmediateEntryCount = batch.ImmediateEntryCount + 1 },
            "static-count" => batch with { ImmediateStaticEntryCount = 1 },
            "expected-root" => batch with { ExpectedRoots = [new ExpectedRoot(_context.RollupId, TestItem.KeccakA.ValueHash256)] },
            _ => batch,
        };
        if (mutation == "blob-context")
        {
            finalization.Settlement.Blobs.Add(ByteString.CopyFrom(new byte[131072]));
            finalization.Settlement.PostingContext = new L1PostingContext
            {
                ChainId = 1,
                ParentNumber = 1,
                TargetTimestamp = 1,
                ParentHash = ByteString.CopyFrom(new byte[32])
            };
        }
        else if (mutation.StartsWith("blob-", StringComparison.Ordinal))
        {
            batch = batch with
            {
                BlobIndices = mutation == "blob-duplicate" ? [0, 0] : mutation == "blob-selection" ? [1] : [0],
                CallData = mutation == "blob-mixed" ? batch.CallData : [],
            };
            int count = mutation == "blob-missing" ? 0 : mutation == "blob-duplicate" ? 2 : 1;
            for (int i = 0; i < count; i++) finalization.Settlement.Blobs.Add(ByteString.CopyFrom(new byte[131072]));
        }
        if (mutation is "parent" or "terminal")
        {
            ExecutionEntry anchor = batch.Entries[0];
            RollupUpdate update = anchor.RollupUpdates[0];
            anchor.RollupUpdates[0] = mutation == "parent" ? update with { CurrentRoot = TestItem.KeccakA.ValueHash256 } : update with { NewRoot = TestItem.KeccakA.ValueHash256 };
        }
        finalization.Settlement.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch));
        if (mutation == "blobs") finalization.Settlement.Blobs.Add(ByteString.CopyFrom(new byte[32]));
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        if (mutation == "cancelled") session.Cancel(session.Binding, 100);
        RpcException exception = (await Assert.ThrowsAsync<RpcException>(() => _finalizer.Finalize(operation, CancellationToken.None)))!;
        Assert.That(exception.StatusCode, Is.EqualTo(code), "conditional admission cannot bypass settlement validation or session-owned signing");
    }

    [Test]
    public async Task Finalize_FalseSettlementRoot_RejectsRealExecutionWithoutProof()
    {
        StreamingSession session = ExecutedSession();
        Finalize finalization = Finalization();
        SettlementBatch batch = EezCalldata.DecodePostAndVerifyBatch(finalization.Settlement.AbiCalldata.Span);
        ExecutionEntry anchor = batch.Entries[0];
        RollupUpdate update = anchor.RollupUpdates[0];
        anchor.RollupUpdates[0] = update with { NewRoot = TestItem.KeccakA.ValueHash256 };
        finalization.Settlement.AbiCalldata = ByteString.CopyFrom(EezCalldata.EncodePostAndVerifyBatch(batch));
        using SessionOperation operation = session.AdmitFinalize(session.Binding, 99, finalization);
        RpcException exception = (await Assert.ThrowsAsync<RpcException>(() => _finalizer.Finalize(operation, CancellationToken.None)))!;
        Assert.That((exception.StatusCode, session.Ready(session.Binding, 100).Ready.ValidatedThrough),
            Is.EqualTo((StatusCode.FailedPrecondition, (ulong)to)), "actual settlement verification rejects false roots before signing");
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
        foreach (ProveChunk chunk in _chunks.Skip(1))
        {
            using SessionOperation operation = session.AdmitBlock(session.Binding, chunk.Block.Number, chunk.Block);
            session.CommitBlock(operation, _executor.Execute(operation, CancellationToken.None));
        }
        return session;
    }

    private Finalize Finalization() => new()
    {
        FromBlock = (ulong)from,
        ToBlock = (ulong)to,
        TerminalHash = _chunks[^1].Block.Hash,
        Settlement = new SettlementInput
        {
            AbiCalldata = _chunks[0].Header.PostBatch.AbiCalldata,
            PostingContext = live ? new L1PostingContext
            {
                ParentHash = _chunks[0].Header.PostBatch.L1BlockHash,
                TargetTimestamp = StatelessFixtures.ReadJson(_fixture, "live-context-vector.json").GetProperty("target_timestamp").GetUInt64(),
            } : null,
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
