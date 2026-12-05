// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Attester;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Execution.Stateless;
using Nethermind.Logging;
using NUnit.Framework;
using SignedInt256 = Nethermind.Int256.Int256;

namespace Nethermind.Eez.Test.RollupX;

[NonParallelizable]
public class RollupXObservationReplayTests
{
    private NativeObservationSession _session = null!;
    private SessionOperation _operation = null!;
    private NativeSettlement _settled = null!;
    private RollupXObservationClaim _claim = null!;

    [OneTimeSetUp]
    public async Task SettleUpstreamLookup()
    {
        _session = await NativeObservationSession.Open("lookup-correct.v2.protobuf");
        _operation = _session.NextFinalize()!;
        using Witness witness = Witness();
        _settled = _session.Finalizer.Settle(_operation, witness, CancellationToken.None);
        Assert.That(_settled.Observations, Has.Length.EqualTo(1), "the upstream lookup needs one independent EVM read");
        _claim = _settled.Observations[0];
    }

    [OneTimeTearDown]
    public void FinishSession()
    {
        if (_operation is not null) _session.Finish(_operation);
        _session?.Dispose();
    }

    [TestCase(1, TestName = "Replay_OriginalLookupAtPublishedPin_MatchesFullRevertData")]
    [TestCase(2, TestName = "Replay_RepeatedLookupAtSamePin_RestoresSyntheticStateBetweenCalls")]
    [TestCase(0, TestName = "Replay_NoObservations_PreservesCanonicalExecution")]
    public void Replay_ValidClaims_PreservesCanonicalExecution(int count) =>
        Assert.That(() => Replay(Enumerable.Repeat(_claim, count).ToArray()), Throws.Nothing,
            "the real witnessed EVM must reproduce the original claim and preserve the validated block result");

    [TestCase("second-output", "Observation result differs from its FIFO claim", "every same-pin claim must execute and compare its own result", TestName = "Replay_ChangedSecondOutcomeAtSamePin_Rejects")]
    [TestCase("second-pin", "Observation root is not a validated transaction prefix", "each claim supplies its own independently validated pin", TestName = "Replay_UnvalidatedSecondPin_Rejects")]
    [TestCase("status", "Observation result differs from its FIFO claim", "claimed success requires independent execution", TestName = "Replay_ChangedStatus_Rejects")]
    [TestCase("output", "Observation result differs from its FIFO claim", "full revert bytes require independent execution", TestName = "Replay_ChangedOutput_Rejects")]
    [TestCase("pin", "Observation root is not a validated transaction prefix", "a claim supplies an independently validated pin", TestName = "Replay_UnvalidatedPin_Rejects")]
    [TestCase("mode", "Unknown FIFO observation mode", "only observation modes replay", TestName = "Replay_NonObservationMode_Rejects")]
    public void Replay_ChangedClaim_Rejects(string change, string message, string reason)
    {
        RollupXObservationClaim output = _claim with { Expected = _claim.Expected with { Output = [.. _claim.Expected.Output, 0] } };
        RollupXObservationClaim[] claims = change switch
        {
            "second-output" => [_claim, output],
            "second-pin" => [_claim, _claim with { Pin = Keccak.Zero }],
            "status" => [_claim with { Expected = _claim.Expected with { Success = !_claim.Expected.Success } }],
            "output" => [output],
            "pin" => [_claim with { Pin = Keccak.Zero }],
            _ => [_claim with { Mode = ObservationMode.Proxy }],
        };
        Assert.That(() => Replay(claims), Throws.TypeOf<EezSettlementException>().With.Message.Contains(message), reason);
    }

    [Test]
    public void Replay_ChangedValidatedPreStateRoot_Rejects()
    {
        BlockHeader parent = _settled.Terminal.Parent.Clone();
        parent.StateRoot = Keccak.Zero;
        Assert.That(() => Replay([], _settled.Terminal with { Parent = parent }),
            Throws.TypeOf<EezSettlementException>().With.Message.Contains("changed the validated block result"),
            "canonical replay must reproduce the independently validated parent state root");
    }

    [Test]
    public void Replay_ChangedPrefixRoot_Rejects()
    {
        EezStatelessBlockResult original = _settled.Terminal;
        EezTransactionCheckpoint[] checkpoints = original.Checkpoints.Select(static checkpoint => checkpoint with { StateRoot = Keccak.Zero }).ToArray();
        Assert.That(() => Replay([_claim], original with { Checkpoints = checkpoints }),
            Throws.TypeOf<EezSettlementException>().With.Message.Contains("differs from its validated transaction prefix"),
            "a pin is insufficient without the validated prefix state");
    }

    [Test]
    public void Replay_OtherValidatedBlock_Rejects()
    {
        BlockHeader header = _settled.Terminal.Block.Header.Clone();
        header.Hash = Keccak.Zero;
        Assert.That(() => Replay([_claim], _settled.Terminal with { Block = _settled.Terminal.Block.WithReplacedHeader(header) }),
            Throws.TypeOf<EezSettlementException>().With.Message.Contains("Observation block differs"),
            "the observation input must be the block the settlement validated");
    }

    [Test]
    public void Replay_Cancelled_StopsBeforeExecution()
    {
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();
        Assert.That(() => Replay([_claim], cancellationToken: cancellation.Token), Throws.TypeOf<OperationCanceledException>());
    }

    [TestCase("anchor-value", "Leading settlement entry is not the independently validated ordinary prefix", "the anchor carries no ether of its own", TestName = "VerifyNative_ChangedAnchorValue_Rejects")]
    [TestCase("anchor-outcome", "Leading settlement entry is not the independently validated ordinary prefix", "the anchor reproduces the successful ordinary prefix", TestName = "VerifyNative_ChangedAnchorOutcome_Rejects")]
    [TestCase("extra-entry", "L1 root updates do not cover the native stream", "every published entry needs a native call", TestName = "VerifyNative_ExtraEntry_Rejects")]
    [TestCase("missing-entry", "missing L1 root update", "every native call needs its published entry", TestName = "VerifyNative_MissingEntry_Rejects")]
    [TestCase("immediate-count", "Native semantics do not cover the exact settlement and execution suffix", "the immediate entries are exactly the executed suffix", TestName = "VerifyNative_ChangedImmediateCount_Rejects")]
    [TestCase("native-outcome", "Native call does not reproduce its complete settlement entry", "the published return data comes from the native call", TestName = "VerifyNative_ChangedNativeOutcome_Rejects")]
    [TestCase("native-target", "Native call does not reproduce its complete settlement entry", "the published target comes from the native call", TestName = "VerifyNative_ChangedNativeTarget_Rejects")]
    public void VerifyNative_ChangedSettlementOrNativeSemantics_Rejects(string change, string message, string reason)
    {
        PostBatch batch = _settled.Input.Batch with { Entries = [.. _settled.Input.Batch.Entries] };
        StreamMessage[] messages = [.. _settled.Input.Stream.Messages];
        switch (change)
        {
            case "anchor-value":
                batch.Entries[0] = batch.Entries[0] with
                {
                    RollupUpdates = [batch.Entries[0].RollupUpdates[0] with { EtherDelta = new SignedInt256(1) }]
                };
                break;
            case "anchor-outcome": batch.Entries[0] = batch.Entries[0] with { Success = false }; break;
            case "extra-entry": batch = batch with { Entries = [.. batch.Entries, batch.Entries[^1]] }; break;
            case "missing-entry": batch = batch with { Entries = batch.Entries[..^1] }; break;
            case "immediate-count": batch = batch with { ImmediateEntryCount = batch.ImmediateEntryCount + 1 }; break;
            case "native-outcome":
                int result = Array.FindIndex(messages, static message => message is StreamMessage.Return);
                messages[result] = (StreamMessage.Return)messages[result] with { ReturnData = new byte[] { 0x45 } };
                break;
            case "native-target":
                int call = Array.FindIndex(messages, static message => message is StreamMessage.Call or StreamMessage.StaticCall);
                messages[call] = messages[call] switch
                {
                    StreamMessage.Call mutable => mutable with { To = Address.Zero },
                    StreamMessage.StaticCall read => read with { To = Address.Zero },
                    _ => throw new InvalidOperationException(),
                };
                break;
            default: throw new InvalidOperationException();
        }
        NativeStream stream = _settled.Input.Stream with { Messages = messages };
        Assert.That(() => RollupXSettlementVerifier.VerifyNative(batch, stream, _operation.NativeBlocks[..^1], _settled.Terminal,
                _settled.ParentHash, _session.Context, _session.Genesis.Rules, _settled.Offline, CancellationToken.None),
            Throws.TypeOf<EezSettlementException>().With.Message.Contains(message), reason);
    }

    [Test]
    public void VerifyNative_UnchangedSettlement_ReturnsTheLookup()
    {
        RollupXObservationClaim[] claims = RollupXSettlementVerifier.VerifyNative(_settled.Input.Batch, _settled.Input.Stream, _operation.NativeBlocks[..^1],
            _settled.Terminal, _settled.ParentHash, _session.Context, _session.Genesis.Rules, _settled.Offline, CancellationToken.None);
        Assert.That(claims.Select(static claim => claim.Pin), Is.EqualTo(new[] { _claim.Pin }), "the mutation cases start from an accepted settlement");
    }

    private Witness Witness() => StreamingBlockExecutor.ToL2Witness(_operation.NativeTerminal!.Witness);

    private void Replay(IReadOnlyList<RollupXObservationClaim> claims, EezStatelessBlockResult? validated = null,
        CancellationToken cancellationToken = default)
    {
        using Witness witness = Witness();
        _settled.History.CreateObservationReplay(_session.Genesis, LimboLogs.Instance)
            .Verify(new(_operation.NativeTerminal!.Rlp.ToByteArray(), witness), validated ?? _settled.Terminal, claims, cancellationToken);
    }
}
