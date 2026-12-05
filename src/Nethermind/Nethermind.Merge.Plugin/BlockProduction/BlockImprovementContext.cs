// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Consensus;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Threading;
using Nethermind.Int256;

namespace Nethermind.Merge.Plugin.BlockProduction;

public class BlockImprovementContext : IBlockImprovementContext
{
    private readonly SharedCancellationTokenSource _improvementCancellation;
    private CancellationTokenSource? _timeOutCancellation;
    private CancellationTokenSource? _linkedCancellation;
    private readonly PayloadImprovementTracer _feesTracer;
    private volatile BlockProductionSnapshot _best;
    private int _disposed;

    // Test seams for pausing a late build after its Disposed check and a disposer before it pins.
    internal Action? PassedDisposedCheck;
    internal Action? Pinning;

    public BlockImprovementContext(Block? currentBestBlock,
        IBlockProducer blockProducer,
        TimeSpan timeout,
        BlockHeader parentHeader,
        PayloadAttributes payloadAttributes,
        DateTimeOffset startDateTime,
        UInt256 currentBlockFees,
        SharedCancellationTokenSource cts)
    {
        _improvementCancellation = cts;
        _best = new(currentBestBlock, currentBlockFees);
        _feesTracer = new(_best, cts);
        StartDateTime = startDateTime;

        _linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        _timeOutCancellation = CancellationTokenSource.CreateLinkedTokenSource(_linkedCancellation.Token);
        _timeOutCancellation.CancelAfter(timeout);
        CancellationToken ct = _timeOutCancellation.Token;
        CancellationToken abandonToken = _linkedCancellation.Token;
        // Task.Run so doesn't block FCU response while first block is being produced
        ImprovementTask = Task.Run(() => blockProducer
            .BuildBlock(parentHeader, _feesTracer, payloadAttributes, IBlockProducer.Flags.None, ct, abandonToken)
            .ContinueWith(SetCurrentBestBlock));
    }

    public Task<Block?> ImprovementTask { get; }

    public BlockProductionSnapshot Best => _best;

    internal BlockMarginalWatermark? ArrivalWatermark { get; private set; }

    private Block? SetCurrentBestBlock(Task<Block?> task)
    {
        if (task.IsCompletedSuccessfully)
        {
            Block? block = task.Result;
            ArrivalWatermark = _feesTracer.DiscardedWatermark;
            if (block is not null)
            {
                UInt256 fees = _feesTracer.Fees;
                BlockProductionSnapshot best = _best;
                if (_feesTracer.Improves(block.GasUsed))
                {
                    // Only update block if block has actually improved.
                    if (TrySetBest(new(block, fees), best)) ArrivalWatermark = (block as BlockToProduce)?.ArrivalWatermark;
                }
            }
        }

        return _best.CurrentBestBlock;
    }

    // A build that ignored cancellation can finish after the payload was handed out; it must not replace it.
    private bool TrySetBest(BlockProductionSnapshot best, BlockProductionSnapshot expected)
    {
        if (Disposed) return false;
        PassedDisposedCheck?.Invoke();
        return Interlocked.CompareExchange(ref _best, best, expected) == expected;
    }

    // Swaps in an equal snapshot so a TrySetBest that passed the Disposed check before it was set fails its CAS.
    // Every disposer pins: one returning early could hand out a snapshot that a pending CAS then replaces.
    private void PinBest()
    {
        Pinning?.Invoke();
        BlockProductionSnapshot best;
        do best = _best;
        while (Interlocked.CompareExchange(ref _best, new(best.CurrentBestBlock, best.BlockFees), best) != best);
    }

    public bool Disposed => Volatile.Read(ref _disposed) != 0;
    public DateTimeOffset StartDateTime { get; }

    public void CancelOngoingImprovements() => _improvementCancellation.CancelAndDispose();

    public void Dispose()
    {
        Interlocked.Exchange(ref _disposed, 1);
        PinBest();
        CancellationTokenExtensions.CancelDisposeAndClear(ref _linkedCancellation);
        CancellationTokenExtensions.CancelDisposeAndClear(ref _timeOutCancellation);
    }
}
