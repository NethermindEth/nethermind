// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Eez.Follower;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test;

public class EezL2EngineTests
{
    private static readonly Block Head = Build.A.Block.WithNumber(7).TestObject;
    private static readonly Hash256 Safe = Keccak.Compute("safe");
    private static readonly Hash256 Finalized = Keccak.Compute("finalized");

    private IEngineRpcModule _engine = null!;
    private IBlockTree _blockTree = null!;
    private EezL2Engine _l2 = null!;

    [SetUp]
    public void SetUp()
    {
        _engine = Substitute.For<IEngineRpcModule>();
        _engine.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>())
            .Returns(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(new ForkchoiceUpdatedV1Result { PayloadStatus = new PayloadStatusV1 { Status = PayloadStatus.Valid } }));
        _blockTree = Substitute.For<IBlockTree>();
        _l2 = new EezL2Engine(_engine, _blockTree, LimboLogs.Instance);
    }

    [TearDown]
    public void TearDown() => _l2.Dispose();

    [TestCase(true, TestName = "EnsureSoleDriver_OnlyTheFollowersForkchoice_Passes")]
    [TestCase(false, TestName = "EnsureSoleDriver_BeforeTheFollowerSentAnything_Passes")]
    public async Task EnsureSoleDriver_NoForeignForkchoice_Passes(bool followerSent)
    {
        if (followerSent) await _l2.UpdateForkchoice(Head.Hash!, Safe, Finalized);
        Applied(Head, Safe, Finalized);
        Assert.DoesNotThrow(_l2.EnsureSoleDriver,
            "the forkchoice the follower sent is the one applied; the node's own forkchoice before the follower starts is not a foreign one");
    }

    [Test]
    public async Task EnsureSoleDriver_AnotherClientMovedTheHead_Throws()
    {
        await _l2.UpdateForkchoice(Head.Hash!, Safe, Finalized);
        Applied(Build.A.Block.WithNumber(8).TestObject, Safe, Finalized);
        Assert.Throws<EezFollowerException>(_l2.EnsureSoleDriver, "a consensus client on the engine endpoint moved the head");
    }

    [TestCaseSource(nameof(ForkchoiceOutcomes))]
    public void UpdateForkchoice_NodeDoesNotApplyIt_ThrowsByWhetherItClears(ResultWrapper<ForkchoiceUpdatedV1Result> result, Type expected)
    {
        _engine.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>()).Returns(result);
        Assert.That(() => _l2.UpdateForkchoice(Head.Hash!, Safe, Finalized), Throws.TypeOf(expected),
            "only an invalid forkchoice stops the follower; one the node has not processed yet is asked again");
    }

    [TestCaseSource(nameof(SyncOutcomes))]
    public async Task SyncTo_NodeAnswers_ReportsWhetherItHoldsTheHead(ResultWrapper<ForkchoiceUpdatedV1Result> result, bool synced)
    {
        _engine.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>()).Returns(result);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await _l2.SyncTo(Head.Hash!, Finalized), Is.EqualTo(synced));
        await _engine.Received().engine_forkchoiceUpdatedV3(Arg.Is<ForkchoiceStateV1>(state =>
            state.HeadBlockHash == Head.Hash && state.SafeBlockHash == Head.Hash && state.FinalizedBlockHash == Finalized), Arg.Any<PayloadAttributes?>());
    }

    [TestCaseSource(nameof(SyncFailures))]
    public void SyncTo_NodeRefusesIt_ThrowsByWhetherItClears(ResultWrapper<ForkchoiceUpdatedV1Result> result, Type expected)
    {
        _engine.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>()).Returns(result);
        Assert.That(() => _l2.SyncTo(Head.Hash!, Finalized), Throws.TypeOf(expected),
            "only an invalid forkchoice stops the follower; a failed or timed out call is asked again");
    }

    [Test]
    public async Task EnsureSoleDriver_NodeAppliesTheSyncForkchoiceBeforeItHoldsTheHead_Passes()
    {
        _engine.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>()).Returns(ForkchoiceUpdatedV1Result.Syncing);
        await _l2.SyncTo(Head.Hash!, Finalized);
        Applied(Build.A.Block.WithNumber(0).TestObject, Head.Hash!, Finalized);
        Assert.DoesNotThrow(_l2.EnsureSoleDriver, "a syncing node applies the finalized and safe hashes before it holds the head");
    }

    [Test]
    public async Task EnsureSoleDriver_AnotherClientMovedTheHeadAfterTheSyncCompleted_Throws()
    {
        await _l2.SyncTo(Head.Hash!, Finalized);
        Applied(Build.A.Block.WithNumber(8).TestObject, Head.Hash!, Finalized);
        Assert.Throws<EezFollowerException>(_l2.EnsureSoleDriver, "once the node holds the head, only the forkchoice the follower sent is its own");
    }

    [TestCase(true, false, TestName = "EnsureSoleDriver_AnotherClientMovedTheSafeHeadDuringSync_Throws")]
    [TestCase(false, true, TestName = "EnsureSoleDriver_AnotherClientMovedTheFinalizedHeadDuringSync_Throws")]
    public async Task EnsureSoleDriver_ForeignForkchoiceDuringSync_Throws(bool foreignSafe, bool foreignFinalized)
    {
        _engine.engine_forkchoiceUpdatedV3(Arg.Any<ForkchoiceStateV1>(), Arg.Any<PayloadAttributes?>()).Returns(ForkchoiceUpdatedV1Result.Syncing);
        await _l2.SyncTo(Head.Hash!, Finalized);
        Applied(Build.A.Block.WithNumber(0).TestObject, foreignSafe ? TestItem.KeccakD : Head.Hash!, foreignFinalized ? TestItem.KeccakD : Finalized);
        Assert.Throws<EezFollowerException>(_l2.EnsureSoleDriver, "a consensus client on the engine endpoint pointed the syncing node elsewhere");
    }

    [TestCaseSource(nameof(PayloadOutcomes))]
    public void Insert_NodeDoesNotValidateIt_ThrowsByWhetherItClears(ResultWrapper<PayloadStatusV1> result, Type expected)
    {
        _engine.engine_newPayloadV4(Arg.Any<ExecutionPayloadV3>(), Arg.Any<Hash256?[]>(), Arg.Any<Hash256?>(), Arg.Any<byte[][]?>()).Returns(result);
        Assert.That(() => _l2.Insert(Head), Throws.TypeOf(expected), "only an invalid block stops the follower; a busy node is asked again");
    }

    private static TestCaseData[] ForkchoiceOutcomes() =>
    [
        new(ForkchoiceUpdatedV1Result.Syncing, typeof(EezEngineUnavailableException)) { TestName = "Syncing" },
        new(ForkchoiceUpdatedV1Result.Invalid(Keccak.Zero), typeof(EezFollowerException)) { TestName = "Invalid" },
        new(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail("Timed out", ErrorCodes.Timeout), typeof(EezEngineUnavailableException)) { TestName = "LockTimedOut" },
        new TestCaseData(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail("not an ancestor", MergeErrorCodes.InvalidForkchoiceState), typeof(EezFollowerException))
            { TestName = "InvalidForkchoiceState" },
    ];

    private static TestCaseData[] SyncOutcomes() =>
    [
        new(ResultWrapper<ForkchoiceUpdatedV1Result>.Success(new ForkchoiceUpdatedV1Result { PayloadStatus = new PayloadStatusV1 { Status = PayloadStatus.Valid } }), true)
            { TestName = "SyncTo_NodeHoldsTheHead_ReturnsTrue" },
        new(ForkchoiceUpdatedV1Result.Syncing, false) { TestName = "SyncTo_NodeSyncing_ReturnsFalse" },
    ];

    private static TestCaseData[] SyncFailures() =>
    [
        new(ForkchoiceUpdatedV1Result.Invalid(Keccak.Zero), typeof(EezFollowerException)) { TestName = "SyncTo_InvalidForkchoice_Throws" },
        new(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail("Timed out", ErrorCodes.Timeout), typeof(EezEngineUnavailableException))
            { TestName = "SyncTo_LockTimedOut_ThrowsUnavailable" },
        new(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail("internal error", ErrorCodes.InternalError), typeof(EezEngineUnavailableException))
            { TestName = "SyncTo_RpcFailure_ThrowsUnavailable" },
        new(ResultWrapper<ForkchoiceUpdatedV1Result>.Fail("not an ancestor", MergeErrorCodes.InvalidForkchoiceState), typeof(EezFollowerException))
            { TestName = "SyncTo_InvalidForkchoiceState_Throws" },
    ];

    private static TestCaseData[] PayloadOutcomes() =>
    [
        new TestCaseData(ResultWrapper<PayloadStatusV1>.Success(PayloadStatusV1.Syncing), typeof(EezEngineUnavailableException)) { TestName = "Syncing" },
        new TestCaseData(ResultWrapper<PayloadStatusV1>.Success(PayloadStatusV1.Accepted), typeof(EezEngineUnavailableException)) { TestName = "Accepted" },
        new TestCaseData(ResultWrapper<PayloadStatusV1>.Success(PayloadStatusV1.Invalid(null, "bad state root")), typeof(EezFollowerException)) { TestName = "Invalid" },
        new TestCaseData(ResultWrapper<PayloadStatusV1>.Fail("Timed out", ErrorCodes.Timeout), typeof(EezEngineUnavailableException)) { TestName = "LockTimedOut" },
        new TestCaseData(ResultWrapper<PayloadStatusV1>.Fail("malformed", ErrorCodes.InvalidParams), typeof(EezFollowerException)) { TestName = "InvalidParams" },
    ];

    private void Applied(Block head, Hash256 safe, Hash256 finalized)
    {
        _blockTree.SafeHash.Returns(safe);
        _blockTree.FinalizedHash.Returns(finalized);
        _blockTree.OnForkChoiceUpdated += Raise.Event<EventHandler<IBlockTree.ForkChoiceUpdateEventArgs>>(_blockTree,
            new IBlockTree.ForkChoiceUpdateEventArgs(head, head.Number, head.Number));
    }
}
