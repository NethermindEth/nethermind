// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Posting;
using Nethermind.Eez.Sequencer;
using Nethermind.Logging;

namespace Nethermind.Eez.CrossChain;

/// <summary>A Sync block with cross-chain groups, from its composition until its batch settles or it is replaced.</summary>
/// <param name="Parent">The L2 block the Sync block builds on, which its empty replacement builds on too.</param>
/// <param name="L1Parent">The L1 block the 0x45 transactions were built for: the batch must be posted after it.</param>
internal sealed record CrossChainAttempt(ComposedSync Content, BlockHeader Sync, BlockHeader Parent, Hash256 L1Parent)
{
    public ulong Height => Sync.Number;
}

/// <summary>The cross-chain side of the RollupX sequencer.</summary>
internal interface IRollupXCrossChain
{
    /// <summary>The sequencer runs: cross-chain submissions are accepted from now on.</summary>
    void Start();

    /// <summary>The cross-chain content of the Sync block about to be built on the head, for a batch posted after <paramref name="l1Parent"/>.</summary>
    /// <returns>The content, or <see langword="null"/> when there is none or an attempt is still open.</returns>
    Task<ComposedSync?> Compose(FollowerHeads heads, EezL1Block l1Parent, BundleTarget target, CancellationToken token);

    /// <summary>The Sync block carrying <paramref name="content"/> was committed as the head.</summary>
    void Begin(ComposedSync content, BlockHeader sync, BlockHeader parent, Hash256 l1Parent);

    /// <summary>The Sync block carrying <paramref name="content"/> was not committed: its sources go back uncharged.</summary>
    void Abandon(ComposedSync content);

    /// <returns>The open attempt whose Sync block lies above <paramref name="cursor"/> and at or below <paramref name="through"/>.</returns>
    CrossChainAttempt? Open(ulong cursor, ulong through);

    /// <summary>The batch settling the blocks above <paramref name="cursor"/> through <paramref name="through"/> was not posted.</summary>
    void NotPosted(ulong cursor, ulong through);

    /// <summary>Settles what the cursor confirmed and hands over a failed attempt whose Sync block is still above it, to be replaced.</summary>
    CrossChainAttempt? TakeFailed(FollowerHeads heads);

    /// <summary>The failed attempt's Sync block was replaced by an empty one: its sources go back to the pool.</summary>
    void Replaced(CrossChainAttempt attempt);
}

/// <summary>Opens a simulation of both chains for one Sync slot.</summary>
internal interface ICrossChainSimulations
{
    /// <param name="parent">The L2 block the Sync block builds on.</param>
    Task<CrossChainSimulation> Open(BlockHeader parent, EezL1Block l1Parent, BundleTarget target, CancellationToken token);
}

/// <summary>A slot's simulator and the state scopes it holds open.</summary>
internal sealed class CrossChainSimulation(CrossChainSimulator simulator, params IDisposable[] scopes) : IDisposable
{
    public CrossChainSimulator Simulator => simulator;

    public void Dispose()
    {
        foreach (IDisposable scope in scopes) scope.Dispose();
    }
}

/// <summary>
/// Composes each Sync slot's cross-chain groups and follows the attempt through its settlement. A failed attempt is
/// handed back to the sequencer, which replaces its Sync block with an empty one before its sources return to the pool:
/// a later batch from the same cursor must not carry 0x45 transactions bound to the old L1 parent.
/// </summary>
/// <remarks>At most one attempt is open: the ledger posts nothing above the cursor while a batch is unsettled.</remarks>
internal sealed class CrossChainSequencing(
    CrossChainIngress ingress,
    CrossChainComposer composer,
    ICrossChainSimulations simulations,
    IBlockTree blockTree,
    EezSettlementContext context,
    EezChainRules rules,
    ulong maxWindowBlocks,
    ILogManager logManager) : IRollupXCrossChain, IPostedBatchObserver
{
    private readonly ILogger _logger = logManager.GetClassLogger<CrossChainSequencing>();
    private readonly Lock _lock = new();
    private CrossChainAttempt? _open;
    private bool _failed;

    internal CrossChainAttempt? Current
    {
        get { lock (_lock) return _open; }
    }

    public void Start() => ingress.MarkReady();

    public async Task<ComposedSync?> Compose(FollowerHeads heads, EezL1Block l1Parent, BundleTarget target, CancellationToken token)
    {
        lock (_lock)
        {
            if (_open is not null) return null;
        }
        if (ingress.Pool.Count == 0 || heads.Head.Number + 1 - heads.Safe.Number > maxWindowBlocks) return null;

        try
        {
            using CrossChainSimulation simulation = await simulations.Open(heads.Head, l1Parent, target, token);
            NativeLiveSource source = new(context.ChainId, l1Parent.Hash.ValueHash256);
            return await CrossChainSimulator.OffRpcThreads(() => composer.Compose(simulation.Simulator, source, context, rules, token), token);
        }
        catch (L1SimulationException e)
        {
            if (_logger.IsWarn) _logger.Warn($"The cross-chain groups of the Sync block after {heads.Head.Number} were not composed: {e.Message}");
            return null;
        }
    }

    public void Begin(ComposedSync content, BlockHeader sync, BlockHeader parent, Hash256 l1Parent)
    {
        lock (_lock)
        {
            _open = new CrossChainAttempt(content, sync, parent, l1Parent);
            _failed = false;
        }
        if (_logger.IsInfo) _logger.Info($"Sync block {sync.Number} carries {content.Sources.Length} cross-chain groups for L1 block {l1Parent}.");
    }

    public void Abandon(ComposedSync content) => ingress.Pool.Requeue(content.Sources);

    public CrossChainAttempt? Open(ulong cursor, ulong through)
    {
        lock (_lock) return _open is { } open && !_failed && open.Height > cursor && open.Height <= through ? open : null;
    }

    public void NotPosted(ulong cursor, ulong through)
    {
        lock (_lock)
        {
            if (_open is { } open && open.Height > cursor && open.Height <= through) _failed = true;
        }
    }

    public void Settled(ulong syncHeight, ulong l1Block)
    {
    }

    public void Failed(ulong syncHeight)
    {
        lock (_lock)
        {
            if (_open?.Height == syncHeight) _failed = true;
        }
    }

    public CrossChainAttempt? TakeFailed(FollowerHeads heads)
    {
        lock (_lock)
        {
            if (_open is not { } open) return null;
            if (heads.Safe.Number >= open.Height)
            {
                _open = null;
                if (blockTree.IsMainChain(open.Sync))
                {
                    ingress.Pool.Release(open.Content.Sources);
                    if (_logger.IsInfo) _logger.Info($"The cross-chain groups of Sync block {open.Height} settled.");
                }
                else
                {
                    ingress.Pool.Requeue(open.Content.Sources);
                    if (_logger.IsWarn) _logger.Warn($"Sync block {open.Height} with cross-chain groups left the chain; its sources wait again.");
                }
                return null;
            }

            return _failed ? open : null;
        }
    }

    public void Replaced(CrossChainAttempt attempt)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_open, attempt)) _open = null;
        }
        ingress.Pool.Requeue(attempt.Content.Sources);
        if (_logger.IsInfo) _logger.Info($"Sync block {attempt.Height} was replaced by an empty one; its {attempt.Content.Sources.Length} cross-chain transactions wait again.");
    }
}
