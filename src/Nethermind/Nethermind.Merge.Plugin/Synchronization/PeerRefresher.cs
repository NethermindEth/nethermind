// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Consensus.Validators;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Timers;
using Nethermind.Logging;
using Nethermind.Synchronization;
using Nethermind.Synchronization.Peers;
using ITimer = Nethermind.Core.Timers.ITimer;

[assembly: InternalsVisibleTo("Nethermind.Merge.Plugin.Test")]
[assembly: InternalsVisibleTo("Nethermind.Synchronization.Test")]
[assembly: InternalsVisibleTo("Nethermind.Merge.Plugin.Benchmark")]
[assembly: InternalsVisibleTo("Nethermind.Optimism")]
[assembly: InternalsVisibleTo("Nethermind.Stateless.Executor")]
namespace Nethermind.Merge.Plugin.Synchronization;

public class PeerRefresher : IPeerRefresher, IAsyncDisposable
{
    private readonly IPeerDifficultyRefreshPool _syncPeerPool;
    private static readonly TimeSpan _minRefreshDelay = TimeSpan.FromSeconds(10);
    private DateTime _lastRefresh = DateTime.MinValue;
    private Blockhashes _lastBlockhashes = new(Keccak.Zero, Keccak.Zero, Keccak.Zero);
    private readonly ITimer _refreshTimer;
    private readonly ILogger _logger;
    private bool _disposed;

    public PeerRefresher(IPeerDifficultyRefreshPool syncPeerPool, ITimerFactory timerFactory, ILogManager logManager)
    {
        _refreshTimer = timerFactory.CreateTimer(_minRefreshDelay);
        _refreshTimer.Elapsed += TimerOnElapsed;
        _refreshTimer.AutoReset = false;
        _syncPeerPool = syncPeerPool;
        _logger = logManager.GetClassLogger<PeerRefresher>();
    }

    public void RefreshPeers(Hash256 headBlockhash, Hash256 headParentBlockhash, Hash256 finalizedBlockhash)
    {
        if (_disposed) return;
        _lastBlockhashes = new Blockhashes(headBlockhash, headParentBlockhash, finalizedBlockhash);
        TimeSpan timePassed = DateTime.UtcNow - _lastRefresh;
        if (timePassed > _minRefreshDelay)
        {
            Refresh(headBlockhash, headParentBlockhash, finalizedBlockhash);
        }
        else if (!_refreshTimer.Enabled)
        {
            _refreshTimer.Interval = _minRefreshDelay - timePassed;
            _refreshTimer.Start();
        }
    }

    private void TimerOnElapsed(object? sender, EventArgs e)
    {
        Blockhashes last = _lastBlockhashes;
        Refresh(last.HeadBlockhash, last.HeadParentBlockhash, last.FinalizedBlockhash);
    }

    private void Refresh(Hash256 headBlockhash, Hash256 headParentBlockhash, Hash256 finalizedBlockhash)
    {
        _lastRefresh = DateTime.UtcNow;
        foreach (PeerInfo peer in _syncPeerPool.AllPeers)
        {
            _ = StartPeerRefreshTask(peer.SyncPeer, headBlockhash, headParentBlockhash, finalizedBlockhash);
        }
    }

    private async Task StartPeerRefreshTask(
        ISyncPeer syncPeer,
        Hash256 headBlockhash,
        Hash256 headParentBlockhash,
        Hash256 finalizedBlockhash
    )
    {
        using CancellationTokenSource delaySource = new(Timeouts.Eth);
        try
        {
            await RefreshPeerForFcu(syncPeer, headBlockhash, headParentBlockhash, finalizedBlockhash, delaySource.Token);
        }
        catch (OperationCanceledException)
        {
            if (_logger.IsDebug) _logger.Debug($"Peer refresh timed out.");
        }
        catch (Exception exception)
        {
            if (_logger.IsError) _logger.Error($"Exception in peer refresh. This is unexpected. {syncPeer}", exception);
        }
    }

    internal async Task RefreshPeerForFcu(
        ISyncPeer syncPeer,
        Hash256 headBlockhash,
        Hash256 headParentBlockhash,
        Hash256 finalizedBlockhash,
        CancellationToken token)
    {
        // headBlockhash is obtained together with headParentBlockhash
        Task<IOwnedReadOnlyList<BlockHeader>?> getHeadParentHeaderTask = syncPeer.GetBlockHeaders(headParentBlockhash, 2, 0, token);

        BlockHeader? headBlockHeader, headParentBlockHeader, finalizedBlockHeader;

        try
        {
            using IOwnedReadOnlyList<BlockHeader>? headAndParentHeaders = await getHeadParentHeaderTask;
            if (!TryGetHeadAndParent(headBlockhash, headParentBlockhash, headAndParentHeaders!, out headBlockHeader, out headParentBlockHeader))
            {
                _syncPeerPool.ReportRefreshFailed(syncPeer, "ForkChoiceUpdate: unexpected head/parent response");
                return;
            }

            // Requested only after the head/parent response is validated, so an early return cannot
            // leave a finalized-header request running with no reliable cancellation signal.
            finalizedBlockHeader = finalizedBlockhash == Keccak.Zero
                ? null
                : await syncPeer.GetHeadBlockHeader(finalizedBlockhash, token);
        }
        catch (AggregateException exception) when (exception.InnerException is OperationCanceledException)
        {
            _syncPeerPool.ReportRefreshFailed(syncPeer, "ForkChoiceUpdate: timeout", exception.InnerException);
            return;
        }
        catch (OperationCanceledException exception)
        {
            _syncPeerPool.ReportRefreshFailed(syncPeer, "ForkChoiceUpdate: timeout", exception);
            return;
        }
        catch (Exception exception)
        {
            _syncPeerPool.ReportRefreshFailed(syncPeer, "ForkChoiceUpdate: faulted", exception);
            return;
        }

        if (_logger.IsTrace) _logger.Trace($"PeerRefreshForFCU received block info from {syncPeer.Node:c} headHeader: {headBlockHeader} headParentHeader: {headParentBlockHeader} finalizedBlockHeader: {finalizedBlockHeader}");

        if (finalizedBlockhash != Keccak.Zero && finalizedBlockHeader is null)
        {
            _syncPeerPool.ReportRefreshFailed(syncPeer, "ForkChoiceUpdate: no finalized block header");
            return;
        }

        if (finalizedBlockHeader is not null && finalizedBlockHeader.Hash != finalizedBlockhash)
        {
            _syncPeerPool.ReportRefreshFailed(syncPeer, "ForkChoiceUpdate: finalized block header hash mismatch");
            return;
        }

        if (!CheckHeader(syncPeer, finalizedBlockHeader, finalizedBlockhash))
        {
            return;
        }

        if (!CheckHeader(syncPeer, headParentBlockHeader, headParentBlockhash))
        {
            return;
        }

        if (!CheckHeader(syncPeer, headBlockHeader, headBlockhash))
        {
            return;
        }

        _syncPeerPool.SignalPeersChanged();
    }

    private bool CheckHeader(ISyncPeer syncPeer, BlockHeader? header, Hash256 requestedHash)
    {
        if (header is not null)
        {
            if (!HeaderValidator.ValidateHash(header))
            {
                _syncPeerPool.ReportRefreshFailed(syncPeer, "ForkChoiceUpdate: invalid header hash");
                return false;
            }

            _syncPeerPool.UpdateSyncPeerHeadIfHeaderIsBetter(syncPeer, header, requestedHash);
        }

        return true;
    }

    private static bool TryGetHeadAndParent(Hash256 headBlockhash, Hash256 headParentBlockhash, IReadOnlyList<BlockHeader> headers, out BlockHeader? headBlockHeader, out BlockHeader? headParentBlockHeader)
    {
        headBlockHeader = null;
        headParentBlockHeader = null;

        // No head/parent returned: the peer may simply not have them yet. Benign — the finalized
        // header is requested and validated separately.
        if (headers.Count == 0)
        {
            return true;
        }

        // Otherwise a correct peer returns [parent] or [parent, head] starting at exactly the
        // requested parent. Any other shape or a different first header is a bad response.
        if (headers.Count > 2 || headers[0].Hash != headParentBlockhash)
        {
            return false;
        }

        headParentBlockHeader = headers[0];

        // The head may legitimately differ from what we expected; only accept it when it matches.
        if (headers.Count == 2 && headBlockhash == headers[1].Hash)
        {
            headBlockHeader = headers[1];
        }

        return true;
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _refreshTimer.Dispose();
        }
        return default;
    }

    private sealed record Blockhashes(Hash256 HeadBlockhash, Hash256 HeadParentBlockhash, Hash256 FinalizedBlockhash);
}

public interface IPeerRefresher
{
    void RefreshPeers(Hash256 headBlockhash, Hash256 headParentBlockhash, Hash256 finalizedBlockhash);
}
