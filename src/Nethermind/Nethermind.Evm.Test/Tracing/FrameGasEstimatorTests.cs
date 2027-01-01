// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading;
using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Test.Builders;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Specs.Forks;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Evm.Test.Tracing;

[Parallelizable(ParallelScope.All)]
public class FrameGasEstimatorTests
{
    private const ulong GasCap = 100_000_000;

    [Test]
    public void EstimateFrameGas_KeepsEveryProbeWithinTheWorkBound() =>
        AssertFills(static _ => (200_000, 100_000), errorMargin: 150);

    /// <remarks>Half the frames need more than an even split of the execution room, so they fail their reservation, and
    /// an exact search runs out of probes before the last of them is reached.</remarks>
    [Test]
    public void EstimateFrameGas_FillsFramesThatFailedTheirReservationAfterTheProbeCap() =>
        AssertFills(static i => (i % 2 == 0 ? 400_000UL : 20_000UL, 0), errorMargin: 0);

    /// <remarks>The first frame needs more than an even split, and the later frames are skipped with its batch, or fail
    /// only because it did, so none of them measures a reservation there. Needing more than two shares, it leaves the
    /// later frames less room than their reservations.</remarks>
    [Test]
    public void EstimateFrameGas_FillsAFrameThatTookDownTheLaterFramesOnTheEvenSplit([Values] bool atomicBatch,
        [Values(6_000_000UL, 10_000_000UL)] ulong firstFrameNeed) =>
        AssertFills(i => (i == 0 ? firstFrameNeed : 20_000UL, 0), errorMargin: 150, frameCount: 4,
            atomicBatch ? FrameFlags.AtomicBatch : default, dependsOnEarlierFrames: !atomicBatch);

    /// <remarks>The gas cap cannot cover both rooms, so the even split halves it, below what the first frame needs in
    /// one of its dimensions.</remarks>
    [TestCase(700_000UL, 0UL)]
    [TestCase(50_000UL, 700_000UL)]
    [TestCase(900_000UL, 0UL)]
    [TestCase(0UL, 900_000UL)]
    public void EstimateFrameGas_MovesCapacityBetweenDimensionsUnderTheGasCap(ulong execution, ulong state) =>
        AssertFills(i => i == 0 ? (execution, state) : (20_000UL, 0UL), errorMargin: 150, frameCount: 2, gasCap: 1_000_000);

    [Test]
    public void EstimateFrameGas_NoGasCapUnderABlockGasLimitAbove2Pow32_KeepsEveryProbeWithinTheTotalGasCap() =>
        AssertFills(static _ => (200_000UL, 100_000UL), errorMargin: 150, frameCount: 1, gasCap: ulong.MaxValue,
            blockGasLimit: 2 * Eip8037Constants.TxMaxTotalGasLimit);

    [Test]
    public void EstimateFrameGas_FrameNeedingTheRoomBetweenTheCapMinusIntrinsicAndTheCapMinusFloor_Fills() =>
        AssertFills(static _ => (16_763_741UL, 0UL), errorMargin: 150, frameCount: 1);

    [Test]
    public void EstimateFrameGas_LongerRlpExecutionLimitFitsTheSameFloor([Values(128UL, 256UL)] ulong need, [Values] bool capInHeader)
    {
        Result<TxFrame[]> result = EstimateSingleExecutionFrame(need, capFittingExecution: need - 1, errorMargin: 150, capInHeader, out _);

        Assert.That(result.IsError, Is.False, result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data?[0].ExecutionGasLimit, Is.InRange(need, need + need * 150 / 10_000));
            Assert.That(result.Data?[0].StateGasLimit, Is.Zero);
        }
    }

    [Test]
    public void EstimateFrameGas_CapLimitsTheMarginWithoutProbingBelowTheNeed([Values] bool capInHeader)
    {
        Result<TxFrame[]> result = EstimateSingleExecutionFrame(need: 65_000, capFittingExecution: 65_535, errorMargin: 500, capInHeader,
            out FixedNeedProcessor processor);

        Assert.That(result.IsError, Is.False, result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Data?[0].ExecutionGasLimit, Is.InRange(65_000UL, 65_535UL));
            Assert.That(processor.LowestExecutionLimit, Is.GreaterThanOrEqualTo(65_000UL));
        }
    }

    [Test]
    public void EstimateFrameGas_StateRoomBoundByFloor_KeepsTheEarlierFrameAtItsFilledLimit()
    {
        FixedNeedProcessor processor = new(static i => i == 0 ? (127UL, 0UL) : (0UL, 65_535UL), usedBelowNeed: (0, 1_000));
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        static TxFrame Frame(ulong execution, ulong state) => new(FrameMode.Sender, default, TestItem.AddressB, execution, state, UInt256.Zero, default);
        Transaction atCap = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(130, 0), Frame(0, 65_535)] };
        Assert.That(FrameTxValidation.TryCalculateGasBudget(atCap, Eip8141Prototype.Instance, out _, out _, out ulong gasCap), Is.True);
        Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(0, 0), Frame(0, 0)] };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(60_000_000).TestObject;

        Result<TxFrame[]> result = estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance),
            [true, false], [false, true], gasCap, 500, null, CancellationToken.None, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsError, Is.False, result.Error);
            Assert.That(result.Data!.Select(static frame => (frame.ExecutionGasLimit, frame.StateGasLimit)), Is.EqualTo(new[] { (130UL, 0UL), (0UL, 65_535UL) }));
        }
    }

    [Test]
    public void EstimateFrameGas_StateNeedExceedsRoomAboveFloor_FailsAtTheLimit()
    {
        Result<TxFrame[]> result = EstimateSingleFrame(executionNeed: 0, stateNeed: 256, capFittingExecution: 0, capFittingState: 255,
            fillExecution: false, errorMargin: 150, out FixedNeedProcessor processor);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.EqualTo("frame 0 failed: OutOfGas"));
            Assert.That(processor.LowestStateLimit, Is.EqualTo(255UL));
        }
    }

    [Test]
    public void EstimateFrameGas_FixedFrameLimitsAboveTheTotalGasCapWithNoRpcCap_ReportsTheTotalGasCap()
    {
        FixedNeedProcessor processor = new(static _ => (0UL, 0UL));
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        TxFrame[] frames = [new(FrameMode.Sender, default, TestItem.AddressB, 1, Eip8037Constants.TxMaxTotalGasLimit, UInt256.Zero, default)];
        Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = frames };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(2 * Eip8037Constants.TxMaxTotalGasLimit).TestObject;
        bool[] fill = [false];

        Result<TxFrame[]> result = estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance), fill, fill, ulong.MaxValue, 0, null, CancellationToken.None, out _);

        Assert.That(result.Error, Does.StartWith("TxGasLimitCapExceeded").And.EndsWith($"exceeded cap of {Eip8037Constants.TxMaxTotalGasLimit}."));
    }

    [Test]
    public void EstimateFrameGas_MeasuredUseUnderstatesNeed_FitsLongerExecutionLimitUnderFloor()
    {
        Result<TxFrame[]> result = EstimateSingleFrame(executionNeed: 65_600, stateNeed: 0, capFittingExecution: 65_535, capFittingState: 0,
            fillExecution: true, errorMargin: 150, out _, dataLength: 2_000, executionUsedBelowNeed: 1_000);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsError, Is.False, result.Error);
            Assert.That(result.Data?[0].ExecutionGasLimit, Is.GreaterThanOrEqualTo(65_600UL));
        }
    }

    [Test]
    public void EstimateFrameGas_LoweringTheEarlierFrameMakesTheLaterFrameNeedMore_KeepsTheEarlierFrameAtItsFilledLimit()
    {
        FixedNeedProcessor processor = new(static (frames, i) => i == 0 ? (127UL, 0UL) : (frames[0].ExecutionGasLimit >= 128 ? 127UL : 131UL, 0UL));
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        static TxFrame Frame(ulong execution) => new(FrameMode.Sender, default, TestItem.AddressB, execution, 0, UInt256.Zero, default);
        Transaction atCap = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(130), Frame(127)] };
        Assert.That(FrameTxValidation.TryCalculateGasBudget(atCap, Eip8141Prototype.Instance, out _, out _, out ulong gasCap), Is.True);
        Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(0), Frame(0)] };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(60_000_000).TestObject;
        bool[] fill = [true, true];

        Result<TxFrame[]> result = estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance),
            fill, [false, false], gasCap, 500, null, CancellationToken.None, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.IsError, Is.False, result.Error);
            Assert.That(result.Data?.Select(static frame => frame.ExecutionGasLimit), Is.EqualTo(new[] { 130UL, 130UL }));
        }
    }

    private static Result<TxFrame[]> EstimateSingleFrame(ulong executionNeed, ulong stateNeed, ulong capFittingExecution, ulong capFittingState,
        bool fillExecution, int errorMargin, out FixedNeedProcessor processor, int dataLength = 0, ulong executionUsedBelowNeed = 0)
    {
        processor = new(_ => (executionNeed, stateNeed), usedBelowNeed: (executionUsedBelowNeed, 0));
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        TxFrame Frame(ulong execution, ulong state) => new(FrameMode.Sender, default, TestItem.AddressB, execution, state, UInt256.Zero, new byte[dataLength]);
        Transaction atCap = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(capFittingExecution, capFittingState)] };
        Assert.That(FrameTxValidation.TryCalculateGasBudget(atCap, Eip8141Prototype.Instance, out _, out _, out ulong gasCap), Is.True);
        Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(0, 0)] };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(60_000_000).TestObject;

        return estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance),
            [fillExecution], [capFittingState != 0], gasCap, errorMargin, null, CancellationToken.None, out _);
    }

    /// <param name="capInHeader">Whether the header gas limit, rather than the RPC gas cap, is the budget at <paramref name="capFittingExecution"/>.</param>
    private static Result<TxFrame[]> EstimateSingleExecutionFrame(ulong need, ulong capFittingExecution, int errorMargin, bool capInHeader,
        out FixedNeedProcessor processor)
    {
        processor = new(_ => (need, 0));
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        static TxFrame Frame(ulong execution) => new(FrameMode.Sender, default, TestItem.AddressB, execution, 0, UInt256.Zero, default);
        Transaction atCap = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(capFittingExecution)] };
        Assert.That(FrameTxValidation.TryCalculateGasBudget(atCap, Eip8141Prototype.Instance, out _, out _, out ulong budget), Is.True);
        Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = [Frame(0)] };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(capInHeader ? budget : 60_000_000).TestObject;

        return estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance),
            [true], [false], capInHeader ? 1_000_000 : budget, errorMargin, null, CancellationToken.None, out _);
    }

    /// <remarks>Each dimension fits its room and both fit the gas cap together, but not with the intrinsic gas on top.</remarks>
    [Test]
    public void EstimateFrameGas_FillPastTheGasCapWithIntrinsicGas_Fails()
    {
        const ulong gasCap = 1_000_000;
        FixedNeedProcessor processor = new(static _ => (500_000, 495_000));
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        Transaction tx = new()
        {
            Type = TxType.FrameTx,
            SenderAddress = TestItem.AddressA,
            Frames = [new TxFrame(FrameMode.Sender, default, TestItem.AddressB, 0, 0, UInt256.Zero, default)],
        };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(60_000_000).TestObject;
        bool[] fill = [true];

        Result<TxFrame[]> result = estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance), fill, fill, gasCap, 0, null, CancellationToken.None, out _);

        Assert.That(result.Error, Is.EqualTo(GasEstimator.CannotEstimateGasExceeded));
    }

    [TestCase(0)]
    [TestCase(Eip8141Constants.MaxFrames + 1)]
    public void EstimateFrameGas_FrameCountOutOfRange_Fails(int frameCount)
    {
        FixedNeedProcessor processor = new(static _ => (0, 0));
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        TxFrame[] frames = new TxFrame[frameCount];
        for (int i = 0; i < frames.Length; i++)
            frames[i] = new TxFrame(FrameMode.Sender, default, TestItem.AddressB, 0, 0, UInt256.Zero, default);
        Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = frames };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(60_000_000).TestObject;
        bool[] fill = new bool[frames.Length];

        Result<TxFrame[]> result = estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance), fill, fill, GasCap, 0, null, CancellationToken.None, out _);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Error, Is.EqualTo(FrameTxValidation.MissingFrames));
            Assert.That(processor.Probes, Is.Zero);
        }
    }

    /// <param name="flags">Flags for every frame but the last, so <see cref="FrameFlags.AtomicBatch"/> batches them all.</param>
    private static void AssertFills(Func<int, (ulong Execution, ulong State)> need, int errorMargin, int frameCount = Eip8141Constants.MaxFrames,
        FrameFlags flags = default, bool dependsOnEarlierFrames = false, ulong gasCap = GasCap, ulong blockGasLimit = 60_000_000)
    {
        FixedNeedProcessor processor = new(need, dependsOnEarlierFrames);
        GasEstimator estimator = new(processor, Substitute.For<IReadOnlyStateProvider>());
        TxFrame[] frames = new TxFrame[frameCount];
        for (int i = 0; i < frames.Length; i++)
            frames[i] = new TxFrame(FrameMode.Sender, i < frames.Length - 1 ? flags : default, TestItem.AddressB, 0, 0, UInt256.Zero, default);
        Transaction tx = new() { Type = TxType.FrameTx, SenderAddress = TestItem.AddressA, Frames = frames };
        BlockHeader header = Build.A.BlockHeader.WithNumber(1).WithGasLimit(blockGasLimit).TestObject;
        bool[] fill = new bool[frames.Length];
        Array.Fill(fill, true);

        Result<TxFrame[]> result = estimator.EstimateFrameGas(tx, new BlockExecutionContext(header, Eip8141Prototype.Instance), fill, fill, gasCap, errorMargin, null, CancellationToken.None, out _);

        Assert.That(result.IsError, Is.False, result.Error);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(processor.MaxExecutionLimits, Is.LessThanOrEqualTo(Eip7825Constants.DefaultTxGasLimitCap));
            Assert.That(processor.MaxTotalLimits, Is.LessThanOrEqualTo(Math.Min(gasCap, Eip8037Constants.TxMaxTotalGasLimit)));
            Assert.That(processor.Probes, Is.LessThanOrEqualTo(512));
            for (int i = 0; i < result.Data!.Length; i++)
            {
                Assert.That(result.Data[i].ExecutionGasLimit, Is.GreaterThanOrEqualTo(need(i).Execution));
                Assert.That(result.Data[i].StateGasLimit, Is.GreaterThanOrEqualTo(need(i).State));
            }
        }
    }

    /// <summary>Runs each frame as succeeding only when its limits cover a fixed need, recording the limits it was given.</summary>
    /// <remarks>A failure skips the rest of its atomic batch; with <paramref name="dependsOnEarlierFrames"/>, every
    /// frame after a failure fails too.</remarks>
    private sealed class FixedNeedProcessor(Func<TxFrame[], int, (ulong Execution, ulong State)> need, bool dependsOnEarlierFrames = false,
        (ulong Execution, ulong State) usedBelowNeed = default) : ITransactionProcessor
    {
        public FixedNeedProcessor(Func<int, (ulong Execution, ulong State)> need, bool dependsOnEarlierFrames = false,
            (ulong Execution, ulong State) usedBelowNeed = default)
            : this((_, i) => need(i), dependsOnEarlierFrames, usedBelowNeed) { }

        public ulong MaxExecutionLimits { get; private set; }
        public ulong MaxTotalLimits { get; private set; }
        public int Probes { get; private set; }
        public ulong LowestExecutionLimit { get; private set; } = ulong.MaxValue;
        public ulong LowestStateLimit { get; private set; } = ulong.MaxValue;

        public TransactionResult Process(Transaction transaction, ITxTracer txTracer, ExecutionOptions options)
        {
            Probes++;
            TxFrame[] frames = transaction.Frames!;
            ulong executionLimits = 0;
            foreach (TxFrame frame in frames)
            {
                executionLimits += frame.ExecutionGasLimit;
                LowestExecutionLimit = Math.Min(LowestExecutionLimit, frame.ExecutionGasLimit);
                LowestStateLimit = Math.Min(LowestStateLimit, frame.StateGasLimit);
            }
            MaxExecutionLimits = Math.Max(MaxExecutionLimits, executionLimits);
            MaxTotalLimits = Math.Max(MaxTotalLimits, FrameTxValidation.TotalGasLimit(frames));

            IFrameTxReceiptTracer tracer = (IFrameTxReceiptTracer)txTracer;
            TxFrameReceipt[] receipts = new TxFrameReceipt[frames.Length];
            bool failed = false;
            bool inBatch = false;
            for (int i = 0; i < frames.Length; i++)
            {
                (ulong execution, ulong state) = need(frames, i);
                inBatch |= frames[i].IsAtomicBatch;
                bool ok = frames[i].ExecutionGasLimit >= execution && frames[i].StateGasLimit >= state && !(dependsOnEarlierFrames && failed);
                failed |= !ok;
                tracer.ReportFrameEnd(i, ok ? null : EvmExceptionType.OutOfGas);
                receipts[i] = new TxFrameReceipt(ok ? TxFrameReceipt.StatusSuccess : TxFrameReceipt.StatusFailure,
                    ok ? execution - Math.Min(execution, usedBelowNeed.Execution) : frames[i].ExecutionGasLimit,
                    ok ? state - Math.Min(state, usedBelowNeed.State) : 0, []);
                if (inBatch && !ok)
                {
                    while (frames[i].IsAtomicBatch && i + 1 < frames.Length)
                        receipts[++i] = new TxFrameReceipt(TxFrameReceipt.StatusSkipped, 0, 0, []);
                }
                if (!frames[i].IsAtomicBatch) inBatch = false;
            }

            tracer.ReportFrameTxReceipt(transaction.SenderAddress!, receipts);
            return TransactionResult.Ok;
        }

        public void SetBlockExecutionContext(BlockHeader blockHeader) { }

        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) { }
    }
}
