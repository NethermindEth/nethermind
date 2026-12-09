// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.State;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.Arkiv.Sync;

/// <summary>
/// State sync for an Arkiv chain, in place of snap. The state a block commits to is GolemDB's, so that is what is
/// fetched: a peer's store copy (<c>arkiv/1</c>), taken at a block on this node's header chain past its sync pivot, and
/// installed only if its head commit is that block's — tagged with its hash, with the root its header carries. The local
/// account trie is then built from the accounts the store holds, and Nethermind goes on as after any state sync: it
/// executes the blocks from the next one on. The installed block is reported as full state however far the node's
/// headers moved on while the copy was fetched, as long as the open store is that install's and the account trie
/// written for it is held (<see cref="ArkivFullStateFinder"/>): a cold search of Nethermind's own finder checks 128
/// headers down from the head and from the best known header, each including its start, and a warm one can reach back
/// to the height it last found.
/// </summary>
/// <remarks>
/// <para>
/// A copy is fetched and installed only in state sync mode, and only while its block is on the chain this node follows
/// (<see cref="ArkivChain.IsCanonical"/>): the block is checked before the download, by the install as it starts and as
/// it publishes, and again before the node finishes syncing from it; the mode before the download, as each chunk
/// arrives, around the local trie and as the install publishes. An install published before the node stopped
/// (<see cref="ArkivChain.PublishedInstall"/>) is finished without a new download once its header is known, in any sync
/// mode, if its block is still on that chain and the open store is that install's (<see cref="ArkivChain.InstalledPeerStore"/>),
/// as all of that reads once the open store has been checked (which can reopen it); a record gone or changed during that
/// check is decided again; otherwise a copy of a block on that chain replaces it. A reopen that fails there leaves the
/// store not told: the install then waits for its header if that is missing or of another height, and is otherwise to
/// be replaced. The store can be reopened later, by a later decision, by the round, by the install as it starts, or by
/// another use of the store. A round replaces the install and the store as its decision found them, and checks both
/// again, which can reopen the store, before it asks each peer for a manifest: an install that no longer reads as
/// decided, or a store now told otherwise, is decided again, and with no install left the node's own state is looked
/// for, as after a later decision in which an install the node waited for or was to replace no longer reads. A reopen
/// after the last of those checks can let one manifest be asked for. Before the download, as each chunk arrives and as
/// the copy installs, the copy is refused when a store the round could not tell is now told to be the install's or the
/// install's record changed, and when a round decided with no install on record finds one reading again; a reopen that
/// leaves the store not told and the record as it was can still let the copy be installed. A copy of a block below the
/// store's recorded head is not taken while that head is on that chain
/// (the store holds later state, executed by the node or installed and finished), unless the head is the block of a
/// published install and the open store is another store, whose own head is of another block: the head then names that
/// install, not the store open at the location, which a copy replaces. A store that cannot be told (closed, or at the
/// install's block with no record of being the installed one) keeps the protection of that head while it is followed;
/// a store closed since a failed swap is reopened and checked again first. A copy replaces the store only
/// as the round that asked for it found it: it is abandoned once the recorded head moves (the node processed a block
/// meanwhile), once the install's block comes back to that chain, if the open store was that install's, or once a store
/// the round could not tell has been checked to be the install's. The head is checked as each offer is judged;
/// all of it before the download, as each chunk arrives, around the local trie and, with the mode, last under the
/// chain's execution lock, after the stores are swapped and just before the publication's batch, where a refusal rolls
/// the swap back. When a copy is abandoned, an offer is behind such a head, or the store moved while a peer was asked
/// for a manifest (whether or not one came), the round decides again whether state sync is needed: an install followed
/// again is finished, and a node with no install waiting that reports state of its own ends state sync. A change after
/// the publication's batch is not seen: a published store is finished in any mode, and one whose block left the chain
/// by then stays published until a copy of a block on that chain replaces it.
/// </para>
/// <para>
/// Only the copy's head commit is checked: its tag and the root the block's header carries. That does not authenticate
/// the records the copy holds, and executing later blocks cannot either: a record no later block reads is never checked,
/// and the accounts that seed the local trie (<see cref="BuildAccountTrie"/>) are taken as the copy holds them before any
/// block runs. The peer's identity and the manifest's limits are checked first, but native code opens and parses the
/// downloaded files before the genesis, tag, root and record checks. The copy is therefore trusted
/// as a whole, and taken only from peers whose authenticated keys the operator lists (<see cref="IArkivConfig.AllowUnverifiedStateSync"/>,
/// <c>Init.TrustedNodesPath</c>; see "Joining by state sync" in <c>tools/Arkiv/README.md</c>). arkiv-reth installs its
/// published snapshots without any check.
/// </para>
/// </remarks>
/// <param name="stateBoundary">
/// The oldest block with state on record, read before state found at a hidden install's block is recorded
/// (<see cref="HasStateOfItsOwn"/>). Without it nothing is recorded there.
/// </param>
/// <param name="worldStateManager">
/// The node's state, through which the trie of a hidden install's block is looked up as the node serves it, from the
/// trie store's cache too, and persisted from that cache before the block is recorded (<see cref="HasStateOfItsOwn"/>),
/// again after state sync while it is served but not yet written (<see cref="RecordStateOnceStored"/>). Without it only
/// a trie already in <paramref name="nodeStorage"/> counts.
/// </param>
public sealed class ArkivStateSyncRunner(
    ArkivChain chain,
    IArkivConfig config,
    ISyncModeSelector syncModeSelector,
    ISyncProgressResolver syncProgressResolver,
    ISyncPeerPool syncPeerPool,
    ITrustedNodesManager trustedNodesManager,
    IBlockTree blockTree,
    INodeStorage nodeStorage,
    ITreeSyncStore treeSyncStore,
    IFileSystem fileSystem,
    ILogManager logManager,
    IStateBoundary? stateBoundary = null,
    IWorldStateManager? worldStateManager = null) : IStateSyncRunner
{
    private const int ChunkSize = ArkivSyncProtocol.MaxChunk;
    // With MaxChunk, at most 2 MiB queued at the serving peer: under its 3 MB outbound buffer.
    private const int ChunksInFlight = 2;
    private static readonly TimeSpan Retry = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MaxFailureDelay = TimeSpan.FromMinutes(1);

    // A copy that failed from a peer is not fetched from it again for up to this long: other trusted peers are tried
    // meanwhile, and a failure of this node's own (disk space) clears with time. Only the last FailedCopiesKept failures
    // are kept, so an older one can be retried sooner.
    private static readonly TimeSpan FailedCopyRetryDelay = TimeSpan.FromMinutes(5);
    private const int FailedCopiesKept = 64;

    // An empty chunk means the peer no longer serves the copy, or dropped a request that expired in its queue (its
    // background work waits while it processes a block): a chunk is asked for this many times before the copy is given up.
    private const int EmptyChunkAttempts = 3;

    private readonly ILogger _logger = logManager.GetClassLogger<ArkivStateSyncRunner>();
    private readonly ILogManager _logManager = logManager;
    private readonly FailedCopies _failedCopies = new(FailedCopyRetryDelay, FailedCopiesKept);

    private readonly long _maxStateSyncBytes = StateSyncLimit(config);

    /// <summary>
    /// The clock the later attempts to record a served block wait on (<see cref="RecordStateOnceStored"/>).
    /// </summary>
    internal TimeProvider StateRecordClock { get; init; } = TimeProvider.System;

    // The block of a published install that waits for its header (ResumeInstall), for the progress log.
    private ulong? _installAwaitingHeader;
    // The published install whose block left the chain, once that has been logged (ResumeInstall).
    private Hash256? _installReplaced;
    private DateTime _lastProgressLog = DateTime.MinValue;
    // Whether the first fetch was announced: once per runner instance, so neither a start-over after a failure nor
    // another call of Run on this instance announces it again.
    private bool _started;

    /// <remarks>
    /// Nothing else fetches state for this node, so a failure the copy at hand does not account for (the block tree, the
    /// arkiv database, the sync store, the file system) does not end the run: it is logged, and the run starts over after
    /// a pause that doubles with each failure up to <see cref="MaxFailureDelay"/>. Only shutdown ends it unfinished.
    /// </remarks>
    public async Task Run(CancellationToken token)
    {
        if (!config.AllowUnverifiedStateSync) return;
        TimeSpan delay = Retry;
        while (true)
        {
            try
            {
                await Sync(token);
                await RecordStateOnceStored(token);
                return;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return; // Shutdown.
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Arkiv state sync failed, and starts over in {delay.TotalSeconds:N0} s", e);
                try
                {
                    await Task.Delay(delay, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return; // Shutdown.
                }
                delay = delay * 2 < MaxFailureDelay ? delay * 2 : MaxFailureDelay;
            }
        }
    }

    private async Task Sync(CancellationToken token)
    {
        // A store installed before the node stopped is settled before the full-state shortcut and before the node waits
        // for state sync mode: the state the node reports can be an earlier block's (it is searched back from the
        // head), and the mode chosen from it need not be state sync again, while the store is the install's.
        InstallResume resume;
        while ((resume = ResumeInstall()) == InstallResume.Waiting)
        {
            LogProgress();
            await Task.Delay(Retry, token);
        }
        if (resume == InstallResume.Finished) return;
        // A store installed at a block that left the chain is not the state the node reports: a copy replaces it.
        if (resume == InstallResume.None && HasStateOfItsOwn(token)) return;

        while (true)
        {
            // Copies are fetched and installed only in state sync mode. Outside it the installed store's block can
            // come back to the chain this node follows, and the install is then finished as at a start.
            if (!InStateSyncMode)
            {
                if (InstallEndsSync(token, out _)) return;
                await WaitForStateSyncMode(token);
                continue;
            }
            if (!_started)
            {
                _started = true;
                if (_logger.IsWarn) _logger.Warn("Arkiv state sync is enabled: only peers whose authenticated public keys are listed in --Init.TrustedNodesPath may provide unverified native state files.");
                if (_logger.IsInfo) _logger.Info("Arkiv state sync: fetching a peer's GolemDB store (arkiv/1).");
            }
            if (await TrySync(token)) return;
            LogProgress();
            await Task.Delay(Retry, token);
        }
    }

    /// <summary>What the runner waits for, at most every 30 seconds.</summary>
    private void LogProgress()
    {
        if (DateTime.UtcNow - _lastProgressLog <= TimeSpan.FromSeconds(30) || !_logger.IsInfo) return;
        int peers = ArkivPeers().Count;
        _logger.Info(_installAwaitingHeader is { } installed
            ? $"Arkiv state sync: the store installed at block {installed} before the node stopped waits for that block's header"
            : peers == 0
            ? "Arkiv state sync: no trusted peer serves Arkiv state (arkiv/1): add its authenticated enode to --Init.TrustedNodesPath and connect it with --Network.StaticPeers, or sync from genesis with --config rabdi_archive"
            : $"Arkiv state sync: waiting for a peer serving a store copy past block {blockTree.SyncPivot.BlockNumber} ({peers} arkiv/1 peers)");
        _lastProgressLog = DateTime.UtcNow;
    }

    private bool InStateSyncMode => (syncModeSelector.Current & SyncMode.StateNodes) != 0;

    /// <summary>Waits until the node is in state sync mode, for at most <see cref="Retry"/>: the caller looks again.</summary>
    private async Task WaitForStateSyncMode(CancellationToken token)
    {
        using CancellationTokenSource wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(Retry);
        try
        {
            await syncModeSelector.WaitUntilMode(static m => (m & SyncMode.StateNodes) != 0, wait.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Not in state sync mode yet.
        }
    }

    /// <summary>
    /// Throws <see cref="CopyNotWantedException"/> when the copy of block <paramref name="copyNumber"/> is not to be
    /// fetched or installed any more: the node left state sync mode, in which it processes blocks on the store a copy
    /// would replace; the store's recorded head is on the chain this node follows past the copy's block
    /// (<see cref="HeadPast"/>), as when the node follows again the branch of a store it executed or installed and
    /// finished itself; the recorded head moved since the round decided to fetch a copy (<see cref="CopyBasis"/>), as
    /// when the node processed a block meanwhile; or the store installed before the node stopped, open as that store
    /// when the round decided, is of a block on the chain this node follows again, and is finished instead if it still
    /// reads as that install (<see cref="ResumeInstall"/>); or a store the round could not tell has been checked since to
    /// be that install's, or reopened so that the install no longer reads as the round decided (rewound, or hidden by an
    /// acceptance of its block with another root), by the install itself as it starts or by another use of the store,
    /// and the install is then decided again; or the round decided with no install on record, and an install published
    /// before the node stopped reads again (<see cref="ArkivChain.PublishedInstall"/>), and is decided instead. A
    /// reopen that leaves a store the round could not tell still not told, and the install's record as it was, does
    /// not stop the copy. Asked before the download, as each chunk arrives, around the local trie
    /// and, under the chain's execution lock, as the install publishes (<see cref="ArkivChain.InstallStore"/>): a
    /// refusal there rolls the swapped stores back. The round then decides again whether state sync is needed
    /// (<see cref="SyncNoLongerNeeded"/>).
    /// </summary>
    private void ThrowIfCopyNotWanted(ulong copyNumber)
    {
        if (!InStateSyncMode) throw new CopyNotWantedException("the node is no longer in state sync mode");
        // Read once for both checks: each read allocates, and this runs for every chunk.
        (ulong Number, Hash256 Hash) head = chain.Head;
        if (HeadPast(copyNumber, head) is { } past)
        {
            throw new CopyNotWantedException($"the store is at block {past.Number} ({past.Hash}), past the copy's block on the chain this node follows");
        }
        if (_replacing is not { } basis) return;
        if (head != basis.Head)
        {
            throw new CopyNotWantedException($"the store it would replace moved on since it was asked for, from block {basis.Head.Number} ({basis.Head.Hash})");
        }
        // The install as it was decided, not read afresh: once the head moves its record reads as none, and during the
        // swap the open store is the copy.
        if (basis is { Install: { } installed, Incumbent: OpenStore.Install } && chain.IsCanonical(installed.Number, installed.Hash))
        {
            throw new CopyNotWantedException($"block {installed.Number} ({installed.Hash}), whose store was installed before the node stopped, is on the chain this node follows again");
        }
        // A store the round could not tell has since been checked to be the install's, or reopened so that the install no
        // longer reads as decided: by the install as it starts or by another use of the store. The round's decision is
        // not acted on. During the swap the open store is the copy, which is not the install's. The replacement itself
        // writes the install record and block-root mapping in its publication batch. A concurrent acceptance can change
        // whether the old record is visible.
        if (basis is { Install: { } unknown, Incumbent: OpenStore.Unknown })
        {
            if (IsOpenStore(unknown))
            {
                throw new CopyNotWantedException($"the open store has been checked, since the copy was asked for, to be the one installed at block {unknown.Number} ({unknown.Hash}) before the node stopped");
            }
            if (chain.PublishedInstall != unknown)
            {
                throw new CopyNotWantedException($"the store installed at block {unknown.Number} ({unknown.Hash}) before the node stopped no longer reads as when the copy was asked for");
            }
        }
        // A round decided with no install on record replaces none: an install published before the node stopped that
        // reads again since (an acceptance of its block with the install's own root lets a hidden record read again) is
        // decided again, and finished if the open store is its own. The replacement itself writes the install record and
        // block-root mapping in its publication batch, so the copy's own record is not seen here. A concurrent acceptance
        // can change whether the old record is visible, during the swap too.
        if (basis.Install is null && chain.PublishedInstall is { } reappeared)
        {
            throw new CopyNotWantedException($"the store installed at block {reappeared.Number} ({reappeared.Hash}) before the node stopped reads again since the copy was asked for");
        }
    }

    private sealed class CopyNotWantedException(string reason) : Exception(reason);

    /// <summary>
    /// <paramref name="head"/>, the store's recorded head as just read, when it is on the chain this node follows past
    /// block <paramref name="number"/>: the store then holds later state on that chain than a copy of that block, whether
    /// the node executed the blocks itself or installed a copy and finished it, and no such copy is taken. A head at the
    /// copy's block does not count: a copy of that block replaces a store installed there that is not open. Nor does the
    /// block of a published install when the round found the open store to be another store, its own head of another
    /// block (<see cref="OpenStore.Other"/>): the head was recorded for that install, not for the store open at the
    /// location, which a copy of any block on that chain replaces (<see cref="InstallResume.Replace"/>), even once the
    /// install's block is followed again. A store the round could not tell (<see cref="OpenStore.Unknown"/>: closed, or
    /// at the install's block with no record of being the installed store) keeps the head's protection while the
    /// install's block is followed: it can be the install's own store. Any head protects only while it is followed: once
    /// the install's block has left the chain this node follows, a copy of any followed block replaces the store.
    /// </summary>
    private (ulong Number, Hash256 Hash)? HeadPast(ulong number, (ulong Number, Hash256 Hash) head)
    {
        if (head.Number <= number) return null;
        if (_replacing is { Install: { } install, Incumbent: OpenStore.Other } && head == (install.Number, install.Hash)) return null;
        return chain.IsCanonical(head.Number, head.Hash) ? head : null;
    }

    /// <summary>
    /// Decides again whether state sync is needed once the round's decision is retired: a copy it asked for is not
    /// taken, or a manifest is not judged against it (the store moved while the manifest was awaited, or holds later
    /// state than the copy offered). An install followed again is finished, and a node with no install waiting that has
    /// state of its own now (it processed blocks, or the branch of a store it has came back) needs no copy. An install
    /// that waits for its header, or that a copy is to replace, keeps the node syncing.
    /// </summary>
    /// <returns>True when state sync has ended.</returns>
    private bool SyncNoLongerNeeded(CancellationToken token)
    {
        switch (ResumeInstall())
        {
            case InstallResume.Finished:
                return true;
            case InstallResume.None:
                return HasStateOfItsOwn(token);
            default:
                return false;
        }
    }

    /// <summary>
    /// A decision of <see cref="ResumeInstall"/> after the first one <see cref="Sync"/> takes, in
    /// <paramref name="resume"/>.
    /// </summary>
    /// <returns>
    /// True when state sync has ended: the install was finished, or an install the node waited for or was to replace
    /// no longer reads (<see cref="InstallResume.None"/>: a later reopen of its store rewound it, or let an acceptance
    /// of its block with another root hide it) and the node has state of its own (<see cref="HasStateOfItsOwn"/>), as
    /// at the first decision. A node with no install on record before keeps syncing.
    /// </returns>
    private bool InstallEndsSync(CancellationToken token, out InstallResume resume)
    {
        bool pending = _installPending;
        resume = ResumeInstall();
        return resume == InstallResume.Finished || resume == InstallResume.None && pending && HasStateOfItsOwn(token);
    }

    // Whether the last decision of ResumeInstall kept the node syncing for a published install: it waits for its
    // header, or a copy is to replace it (InstallEndsSync).
    private bool _installPending;

    // The install record and what the open store was found to be against it (Identify) that the last decision of
    // ResumeInstall was taken on (SettleInstall): a round's copy replaces those as decided (TrySync).
    private ((ulong Number, Hash256 Hash, Hash256 TrieRoot)? Install, OpenStore Incumbent) _decidedOn;

    /// <summary>
    /// Whether the install and the open store still read as the round's <paramref name="basis"/> was decided: the open
    /// store is identified again (<see cref="Identify"/>), which can reopen a store still closed, and the record read
    /// after that.
    /// </summary>
    private bool AsDecided(CopyBasis basis) => basis.Install is not { } install
        ? chain.PublishedInstall is null
        : Identify(install) == basis.Incumbent && chain.PublishedInstall == install;

    /// <summary>
    /// Whether the node reports state of its own (<see cref="ISyncProgressResolver.FindBestFullState"/>), which ends
    /// state sync when no install waits or is to be replaced; the open store's installed block found there can be
    /// recorded as the oldest with state (<see cref="RecordInstalledState"/>).
    /// </summary>
    /// <remarks>
    /// The block found is only a height: near the head Nethermind's finder looks blocks up as block processing does,
    /// which can read a trie root only staged for the block. When no oldest block with state is on record yet, the
    /// block found is the open store's installed block (<see cref="ArkivChain.InstalledPeerStore"/>) on the chain this
    /// node follows, and the node has not finished syncing from that install, that block is recorded as the oldest with
    /// state, as finishing the install would (<see cref="Finish"/>), but only once the local account trie whose root was
    /// written for the block last is in the node's database (<see cref="HoldsTrie"/>), the installed store is still the
    /// open one at that block on that chain, and still no oldest block is on record. A trie the node serves that the
    /// persisted cache did not hold (one in the trie store's commit buffer) is looked for again after state sync has
    /// ended, and the block recorded then (<see cref="RecordStateOnceStored"/>). The install record is kept: it is
    /// hidden then (<see cref="ArkivChain.PublishedInstall"/> reads none once a later acceptance of the block wrote a
    /// different trie root for it), and is not finished, but the node serves the block's state and would otherwise
    /// report none available. An oldest block already on record is kept, and nothing is flushed for it.
    /// </remarks>
    private bool HasStateOfItsOwn(CancellationToken token)
    {
        ulong found = syncProgressResolver.FindBestFullState();
        if (found == 0) return false;
        _stateToRecord = RecordInstalledState(found, token) ? found : null;
        if (_logger.IsInfo) _logger.Info("Arkiv state sync unnecessary - already have state.");
        return true;
    }

    // The block HasStateOfItsOwn found served but not yet in the node storage, recorded once it is (RecordStateOnceStored).
    private ulong? _stateToRecord;

    /// <summary>
    /// Records block <paramref name="found"/>, the open store's installed block, as the oldest with state when
    /// <see cref="HasStateOfItsOwn"/> says so.
    /// </summary>
    /// <returns>
    /// Whether the block is still to be recorded once its trie is in the node storage: the node serves it, but the
    /// trie store's cache was persisted without it (<see cref="HoldsTrie"/>), and the installed store, the followed
    /// block and the empty oldest block still hold after that.
    /// </returns>
    private bool RecordInstalledState(ulong found, CancellationToken token)
    {
        // The record is read first, before the identity, header, canonicality and trie checks, and again just before
        // the block is recorded, which narrows the window but does not close it: a writer that records an oldest block
        // after the second read is overwritten by this block if its own is lower (the boundary refuses only to move an
        // oldest block back). Full pruning, which records the block whose state it persisted, is refused on an Arkiv node.
        // The block is checked to be followed before the trie is looked up, again just before the cache is persisted
        // (HoldsTrie), and with the store and the record after that: a block seen to have left the chain is not
        // persisted for, nor looked for again, and when the check after the persistence sees it off the chain the sync
        // store is not finalized. A fork after that check can still race the finalization, whose own storage flush and
        // write of the oldest block the runner does not see into. Shutdown is checked again before the sync store is
        // finalized: a trie a persistence wrote is left for a later start, and nothing more is written.
        if (stateBoundary is not { OldestStateBlock: null }
            || chain.InstalledPeerStore is not { } installed || installed.Number != found || !chain.KeepsInstallRecord(installed.Hash)
            || blockTree.FindHeader(installed.Hash, BlockTreeLookupOptions.None) is not { } header || header.Number != installed.Number
            || !chain.IsCanonical(installed.Number, installed.Hash))
        {
            return false;
        }
        bool held = HoldsTrie(header, installed.TrieRoot, token, out bool servedOnly);
        if (chain.InstalledPeerStore != installed
            || !chain.IsCanonical(installed.Number, installed.Hash)
            || stateBoundary.OldestStateBlock is not null)
        {
            return false;
        }
        if (held)
        {
            token.ThrowIfCancellationRequested();
            treeSyncStore.FinalizeSync(header);
            if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: state from block {header.ToString(BlockHeader.Format.Short)}, whose store was installed from a peer, recorded as available (local trie root {installed.TrieRoot})");
        }
        return servedOnly;
    }

    private const int StateRecordAttempts = 6;
    private static readonly TimeSpan MaxStateRecordDelay = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Records the block <see cref="HasStateOfItsOwn"/> found served but whose trie the persisted cache did not hold
    /// (<see cref="_stateToRecord"/>), once a later persistence of the cache writes it: the persistence does not empty an
    /// active commit buffer of the trie store, whose tries reach the cache, and so a persistence, only as a block
    /// processing scope ends, as memory pruning finishes, or as a later scope starts.
    /// </summary>
    /// <remarks>
    /// Up to <see cref="StateRecordAttempts"/> attempts follow, each after a pause that doubles up to
    /// <see cref="MaxStateRecordDelay"/> (2, 4, 8, 16, 30 and 30 s), on <see cref="StateRecordClock"/>. Each makes the
    /// checks of the first in order (<see cref="RecordInstalledState"/>): no oldest block on record, the installed store
    /// still the open one at the block, its record kept, its header, the block followed; then the trie served; then the
    /// block followed again and shutdown just before the cache is persisted, and the trie in the node storage after it;
    /// then the store, the block and the empty oldest block again, and shutdown before the block is recorded. It ends once
    /// the block is recorded, once any check fails, after the last attempt (the node then serves the block's state
    /// without recording it, until a later start finds it again), or at shutdown. State sync has ended meanwhile: nothing
    /// else waits for this. A fork after the check before a persistence can still let that persistence run, and one
    /// after the check that follows it can still race the finalization. Shutdown cancels the pauses; a persistence
    /// already entered can wait for the trie store's pruning lock and persist queued sealed commit sets before it sees
    /// the cancellation (<see cref="HoldsTrie"/>), and the sync store is not finalized after it.
    /// </remarks>
    private async Task RecordStateOnceStored(CancellationToken token)
    {
        TimeSpan delay = Retry;
        for (int attempt = 1; _stateToRecord is { } found; attempt++)
        {
            if (attempt > StateRecordAttempts)
            {
                if (_logger.IsWarn) _logger.Warn($"Arkiv state sync: block {found}, whose state the node serves, is not recorded as the oldest with state: its local trie did not reach the node's database");
                return;
            }
            try
            {
                await Task.Delay(delay, StateRecordClock, token);
                _stateToRecord = RecordInstalledState(found, token) ? found : null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return; // Shutdown.
            }
            catch (Exception e)
            {
                if (_logger.IsWarn) _logger.Warn($"Arkiv state sync: block {found} is not recorded as the oldest with state: {e.Message}");
                return;
            }
            delay = delay * 2 < MaxStateRecordDelay ? delay * 2 : MaxStateRecordDelay;
        }
    }

    /// <summary>
    /// Whether the local account trie of root <paramref name="trieRoot"/>, the root written for <paramref name="header"/>'s
    /// block, is held where it outlasts a restart: its root node is in <see cref="INodeStorage"/>, looked up by that root
    /// itself, not through a block's hash; <paramref name="servedOnly"/> when the node serves it but persisting the
    /// cache did not write it there. With the node's state at hand, the trie is first looked up as the node serves
    /// it (the block's header with that root and no hash, which the state reader passes on without mapping the block, as
    /// <see cref="ArkivFullStateFinder"/> does), from the trie store's cache too; for a served trie whose root node is not
    /// in the node storage the trie store's cache is persisted (<see cref="IWorldStateManager.FlushCache"/>), and the node
    /// storage is looked up again.
    /// </summary>
    /// <remarks>
    /// The flush writes the trie store's sealed commit sets and its cached nodes and holds the store's pruning lock while
    /// it does: a block processing scope that starts meanwhile waits for it, unless memory pruning already had the trie
    /// store commit into its separate commit buffer, which keeps serving outside the flush. A trie committed into that
    /// buffer is not written by the flush, and its root is then still missing from the node storage. Just before the
    /// flush the block is checked to be on the chain this node follows (a block that left it during the lookup is not
    /// persisted for, and is held as not served) and shutdown (<paramref name="token"/>) is checked. The flush is given
    /// the token: once entered, it can wait for the pruning lock and persist queued sealed commit sets before it sees
    /// the cancellation.
    /// </remarks>
    private bool HoldsTrie(BlockHeader header, Hash256 trieRoot, CancellationToken token, out bool servedOnly)
    {
        servedOnly = false;
        if (trieRoot == Keccak.EmptyTreeHash) return true;
        if (worldStateManager is not null)
        {
            BlockHeader lookup = header.Clone();
            lookup.StateRoot = trieRoot;
            lookup.Hash = null;
            if (!worldStateManager.GlobalStateReader.HasStateForBlock(lookup)) return false;
        }
        if (nodeStorage.KeyExists(null, TreePath.Empty, trieRoot.ValueHash256)) return true;
        if (worldStateManager is null || !chain.IsCanonical(header.Number, header.Hash!)) return false;
        token.ThrowIfCancellationRequested();
        if (_logger.IsInfo) _logger.Info($"Arkiv state sync: persisting the trie store's cache, so that the local trie of block {header.ToString(BlockHeader.Format.Short)} (root {trieRoot}), which the node serves, is in its database before that block is recorded as the oldest with state");
        worldStateManager.FlushCache(token);
        servedOnly = !nodeStorage.KeyExists(null, TreePath.Empty, trieRoot.ValueHash256);
        return !servedOnly;
    }

    /// <summary>
    /// What a copy asked for in a round of <see cref="TrySync"/> would replace, as the round decided to fetch one: the
    /// recorded head, the published install (<see cref="ArkivChain.PublishedInstall"/>), and what the open store was
    /// found to be against that install (<see cref="Identify"/>): only the install's own store can be finished instead of
    /// replaced, and only another store gives up the protection of the install's head (<see cref="HeadPast"/>). The
    /// install is kept as decided: its record reads as none once the head moves.
    /// </summary>
    private sealed record CopyBasis(
        (ulong Number, Hash256 Hash) Head,
        (ulong Number, Hash256 Hash, Hash256 TrieRoot)? Install,
        OpenStore Incumbent);

    /// <summary>What the open native store was found to be against a published install (<see cref="Identify"/>).</summary>
    private enum OpenStore
    {
        /// <summary>Not told: no store is open, or the open store's own head is of the install's block but the store is not on record as the installed one (a build that kept no such record, or a check that could not read the block's root mapping).</summary>
        Unknown,
        /// <summary>The install's own store (<see cref="IsOpenStore"/>).</summary>
        Install,
        /// <summary>Another store: its own head is of another block than the install's.</summary>
        Other,
    }

    // The current round's CopyBasis (ThrowIfCopyNotWanted).
    private CopyBasis? _replacing;

    /// <summary>Whether the open native store is the one installed at <paramref name="installed"/>'s block (<see cref="ArkivChain.InstalledPeerStore"/>).</summary>
    private bool IsOpenStore((ulong Number, Hash256 Hash, Hash256 TrieRoot) installed) =>
        chain.InstalledPeerStore is { } open && open.Number == installed.Number && open.Hash == installed.Hash;

    /// <summary>
    /// What the open native store is against the published install <paramref name="installed"/>. A store closed since a
    /// failed swap is reopened first, as by any use of it (<see cref="ArkivChain.OpenStoreIsAnotherThan"/>), which checks
    /// it again; only a store whose own head is of another block counts as another store.
    /// </summary>
    private OpenStore Identify((ulong Number, Hash256 Hash, Hash256 TrieRoot) installed)
    {
        if (IsOpenStore(installed)) return OpenStore.Install;
        bool? another = chain.OpenStoreIsAnotherThan(installed.Hash);
        if (IsOpenStore(installed)) return OpenStore.Install;
        return another == true ? OpenStore.Other : OpenStore.Unknown;
    }

    public Task RunStateSyncRounds(CancellationToken token) => Task.CompletedTask;

    /// <summary>The trusted peers speaking <c>arkiv/1</c>, with their authenticated keys.</summary>
    private List<(PublicKey Key, IArkivSyncPeer Peer)> ArkivPeers()
    {
        List<(PublicKey, IArkivSyncPeer)> peers = [];
        foreach (PeerInfo peer in syncPeerPool.InitializedPeers)
        {
            if (!IsTrustedPeer(trustedNodesManager, peer.SyncPeer)) continue;
            if (peer.SyncPeer.TryGetSatelliteProtocol(ArkivSyncProtocol.Code, out IArkivSyncPeer arkiv)) peers.Add((peer.SyncPeer.Node.Id, arkiv));
        }
        return peers;
    }

    internal static bool IsTrustedPeer(ITrustedNodesManager trustedNodesManager, ISyncPeer peer) =>
        trustedNodesManager.IsTrusted(new Enode(peer.Node.Id, peer.Node.Address.Address, peer.Node.Port, peer.Node.DiscoveryPort));

    private enum InstallResume
    {
        /// <summary>No published install to finish: the normal path.</summary>
        None,
        /// <summary>A published install waits for its header: nothing is fetched meanwhile.</summary>
        Waiting,
        /// <summary>The node has finished syncing from a published install.</summary>
        Finished,
        /// <summary>A published install's block left the chain this node follows: a copy of a block on it replaces the store.</summary>
        Replace,
    }

    /// <summary>
    /// Settles a store installed before the node stopped (<see cref="ArkivChain.PublishedInstall"/>): finishes syncing
    /// from it, waits for its block's header, or has a copy replace it (<see cref="SettleInstall"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The decision is taken once the open store has been checked, which reopens a store closed since a failed swap
    /// (<see cref="Identify"/>), and on the record, header and followed chain as they read after that check. After the
    /// open store is identified as the install's own (<see cref="IsOpenStore"/>), the install is finished if its record
    /// still reads as it did, its block's header is known at the recorded height and the block is on the chain this node
    /// follows; a record gone or changed during the check is decided again; otherwise a copy of a block on that chain
    /// replaces the store. <see cref="Run"/> waits for the header before anything else and asks again while it waits
    /// for state sync mode, and every round of <see cref="TrySync"/> asks again, as does a round whose copy is no longer
    /// wanted. A store that stayed closed through the first decision can be reopened by a later one: an install the
    /// node waited for or was to replace that no longer reads then has the node's own state looked for, as at the first
    /// decision (<see cref="InstallEndsSync"/>). A round keeps the record and the store's identity its decision was taken
    /// on, and checks both again before each manifest (<see cref="AsDecided"/>) and, for a store it could not tell or
    /// with no install on record, before the download, as each chunk arrives and as the copy installs
    /// (<see cref="ThrowIfCopyNotWanted"/>): a change seen there is decided again, with the node's own state looked for
    /// once no install reads.
    /// </para>
    /// <para>
    /// A replacement of an install that was the open store when the round decided is abandoned once the install's block
    /// is followed again (<see cref="ThrowIfCopyNotWanted"/>, checked before the download, after each chunk, before and
    /// after the local trie is built, and as the replacement publishes, whose swap is then rolled back), and the install
    /// finished. Once the replacement is published it is the store, and is finished in its place. An install recorded by
    /// a build that kept no record of the installed store is never taken as the open store
    /// (<see cref="ArkivChain.InstalledPeerStore"/> is none for it), even where Nethermind's own finder reports state at
    /// its block: in state sync mode a copy replaces it. While its block is followed and the open store's own head is of
    /// that block, only a copy of that block or a later one (<see cref="HeadPast"/>); a store whose own head is of another
    /// block is another store, and once the install's block has left that chain the recorded head protects nothing: a
    /// copy of any followed block replaces either.
    /// </para>
    /// <para>
    /// A different trie root written for the install's block after the install (a later acceptance of the block) hides
    /// the record: none is read, and the install is not finished, though its state can end state sync as the node's own
    /// (<see cref="HasStateOfItsOwn"/>). A write of the same root leaves the record as it was, so an acceptance of the
    /// install's own root while the install is finished lets the record be dropped; writing the install's root for the
    /// block again can make a hidden record read again.
    /// </para>
    /// </remarks>
    private InstallResume ResumeInstall()
    {
        InstallResume? decided;
        while ((decided = SettleInstall()) is null)
        {
            if (_logger.IsDebug) _logger.Debug("Arkiv state sync: the install changed as its store was checked: deciding again");
        }
        _installPending = decided.Value is InstallResume.Waiting or InstallResume.Replace;
        return decided.Value;
    }

    /// <summary>
    /// One decision of <see cref="ResumeInstall"/>, taken on what reads once the open store has been checked; null when
    /// the install's record or the root written for its block changed during that check. Nothing is finished or
    /// replaced then, and the decision is made again.
    /// </summary>
    /// <remarks>
    /// The open store is checked first (<see cref="Identify"/>): a store closed since a failed swap is reopened there, as
    /// by any use of the store, and the reopen can rewind it, hide the install (an acceptance of its block with another
    /// root) or let the chain move. The record is then read again, and the header and the followed chain only after
    /// that: a record gone or changed during the check is decided again (as none, when it no longer reads), and only a
    /// record that still reads as the install is finished (the install's own store, its block followed and its header at
    /// that height) or replaced (its block no longer followed, or another store or one not told open). A reopen that
    /// fails leaves the store closed and not told: the install waits if its header is missing or of another height, and
    /// is otherwise to be replaced. The record and the identity the decision is taken on are kept for the round
    /// (<see cref="TrySync"/>), which checks them again: a use of the store on another thread can reopen it after the
    /// record was read here, as the header is looked up.
    /// </remarks>
    private InstallResume? SettleInstall()
    {
        _installAwaitingHeader = null;
        if (chain.PublishedInstall is not { } installed)
        {
            _decidedOn = (null, OpenStore.Unknown);
            return InstallResume.None;
        }
        OpenStore open = Identify(installed);
        if (chain.PublishedInstall != installed) return null;
        _decidedOn = (installed, open);
        BlockHeader? header = blockTree.FindHeader(installed.Hash, BlockTreeLookupOptions.None);
        if (header is null || header.Number != installed.Number)
        {
            _installAwaitingHeader = installed.Number;
            if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: the store installed at block {installed.Number} ({installed.Hash}) waits for that block's header");
            return InstallResume.Waiting;
        }
        if (!chain.IsCanonical(installed.Number, installed.Hash))
        {
            if (_installReplaced != installed.Hash && _logger.IsInfo) _logger.Info($"Arkiv state sync: block {installed.Number} ({installed.Hash}), whose store was installed before the node stopped, is no longer on the chain this node follows: fetching a copy of a block that is");
            _installReplaced = installed.Hash;
            return InstallResume.Replace;
        }
        // Another store at the location, or one not told to be the install's, is not finished as the install.
        if (open is not OpenStore.Install)
        {
            if (_installReplaced != installed.Hash && _logger.IsWarn) _logger.Warn(open == OpenStore.Other
                ? $"Arkiv state sync: the open store is not the one installed at block {installed.Number} ({installed.Hash}) before the node stopped: fetching a copy of a block on the chain this node follows"
                : $"Arkiv state sync: the open store is not known to be the one installed at block {installed.Number} ({installed.Hash}) before the node stopped (it is closed, or there is no record of it): fetching a copy of a block on the chain this node follows, not below that block");
            _installReplaced = installed.Hash;
            return InstallResume.Replace;
        }
        Finish(header, installed);
        if (_logger.IsInfo) _logger.Info($"Arkiv state sync finished at block {header.ToString(BlockHeader.Format.Short)}, whose store was installed before the node stopped (local trie root {installed.TrieRoot})");
        return InstallResume.Finished;
    }

    /// <summary>
    /// Ends state sync at <paramref name="header"/>, whose store is installed: the sync store is finalized, then the
    /// install record dropped. After a stop between the two, the next start finalizes again.
    /// </summary>
    private void Finish(BlockHeader header)
    {
        treeSyncStore.FinalizeSync(header);
        chain.FinishInstall(header.Hash!);
    }

    /// <summary>
    /// <see cref="Finish(BlockHeader)"/> for <paramref name="install"/>, published before the node stopped: its record is
    /// dropped only while it still reads as that install (<see cref="ArkivChain.PublishedInstall"/>, checked as the record
    /// is dropped), so a record that an acceptance of the block with another root hid after it was checked is kept; an
    /// acceptance of the install's own root leaves it reading as the install, and it is dropped. The sync store is
    /// finalized first: a change between the check and the finalization (another root accepted, or the block no longer
    /// followed) is not seen there.
    /// </summary>
    private void Finish(BlockHeader header, (ulong Number, Hash256 Hash, Hash256 TrieRoot) install)
    {
        treeSyncStore.FinalizeSync(header);
        if (!chain.FinishInstall(install) && _logger.IsWarn)
        {
            _logger.Warn($"Arkiv state sync: the record of the store installed at block {install.Number} ({install.Hash}) changed as the node finished syncing from it, and is kept");
        }
    }

    private async Task<bool> TrySync(CancellationToken token)
    {
        if (InstallEndsSync(token, out InstallResume resume)) return true;
        if (resume == InstallResume.Waiting) return false;
        // A copy this round asks for replaces the install and the open store as the decision found them, not as they
        // read afterwards: another use of the store can reopen it once the decision has read the record (as the block's
        // header is looked up), and hide or rewind the install. Once that moves, the copy is not taken (AsDecided,
        // ThrowIfCopyNotWanted).
        CopyBasis decided = new(chain.Head, _decidedOn.Install, _decidedOn.Incumbent);
        _replacing = decided;

        // Nethermind's forward sync starts after its sync pivot, so the state has to be at a block past it.
        ulong minNumber = blockTree.SyncPivot.BlockNumber + 1;
        foreach ((PublicKey key, IArkivSyncPeer peer) in ArkivPeers())
        {
            // Checked again before each manifest is asked for, which can reopen a store still closed, as the decision's
            // check can: an install that no longer reads as decided, or a store now told otherwise, is decided again,
            // and with no install left the node's own state is looked for, before a peer is asked for anything.
            if (!AsDecided(decided))
            {
                if (_logger.IsDebug) _logger.Debug("Arkiv state sync: the install or its store changed since the round decided: deciding again");
                return SyncNoLongerNeeded(token);
            }
            StoreManifestMessage? manifest;
            try
            {
                manifest = await peer.GetStoreManifest(minNumber, token);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                // A request that timed out, or whose peer went away, brings no manifest, but the wait still counts.
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: no manifest from {peer}: {e.Message}");
                manifest = null;
            }
            // The store moved while the manifest was awaited (the node processed a block): the round's decision is
            // retired before any offer is judged against it, and taken again; so too when the request brought no
            // manifest, the last peer's included, as the next round would otherwise decide from the moved head alone.
            if (chain.Head != decided.Head)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: the store moved on from block {decided.Head.Number} ({decided.Head.Hash}) while a manifest was awaited");
                return SyncNoLongerNeeded(token);
            }
            if (manifest is null || manifest.Number < minNumber) continue;
            if (_failedCopies.IsWaiting(key, manifest, DateTime.UtcNow))
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: not fetching the copy at block {manifest.Number} ({manifest.Hash}) from {peer} again yet: it failed less than {FailedCopyRetryDelay} ago");
                continue;
            }

            // The copy must be of a block on the chain this node follows: its header is what the store is checked against.
            BlockHeader? header = blockTree.FindHeader(manifest.Hash, BlockTreeLookupOptions.None);
            if (header is null || header.Number != manifest.Number)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: a peer serves block {manifest.Number} ({manifest.Hash}), whose header this node does not have yet");
                continue;
            }
            if (!chain.IsCanonical(manifest.Number, manifest.Hash))
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: a peer serves block {manifest.Number} ({manifest.Hash}), which is not on the chain this node follows");
                continue;
            }
            // Nor does a copy take the store back along that chain: a store whose recorded head is on it past the copy's
            // block holds later state. Its branch can have come back since the round decided, so whether state sync is
            // still needed is decided again before another offer is looked at.
            if (HeadPast(manifest.Number, chain.Head) is { } past)
            {
                if (_logger.IsDebug) _logger.Debug($"Arkiv state sync: a peer serves block {manifest.Number} ({manifest.Hash}), behind block {past.Number} ({past.Hash}) the store is at on the chain this node follows");
                if (SyncNoLongerNeeded(token)) return true;
                continue;
            }

            string incoming = chain.IncomingStoreDirectory;
            try
            {
                ThrowIfCopyNotWanted(manifest.Number);
                if (Directory.Exists(incoming)) Directory.Delete(incoming, recursive: true);
                if (!await Download(peer, manifest, incoming, token))
                {
                    // An unchanged copy waits out the retry delay as a failed one does; a newer one is fetched at once.
                    _failedCopies.Record(key, manifest, DateTime.UtcNow);
                    if (_logger.IsInfo) _logger.Info($"Arkiv state sync: {peer} stopped serving the store copy at block {manifest.Number} ({manifest.Hash}) part-way, and it is not fetched from that peer again for up to {FailedCopyRetryDelay} unless it changes");
                    continue;
                }
                ulong copyNumber = manifest.Number;
                ThrowIfCopyNotWanted(copyNumber);
                Stopwatch install = Stopwatch.StartNew();
                // Checked again around the local trie, the longest step before the install swaps the stores, and as the
                // install publishes, after the swap and the archive scan: a refusal at any of these leaves the store as
                // it was, the last by rolling the swap back.
                IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> accounts = chain.InstallStore(
                    header,
                    held =>
                    {
                        ThrowIfCopyNotWanted(copyNumber);
                        Hash256 trieRoot = BuildAccountTrie(held);
                        ThrowIfCopyNotWanted(copyNumber);
                        return trieRoot;
                    },
                    () => ThrowIfCopyNotWanted(copyNumber));
                // The copy's block is checked as the install starts and as it publishes, and here, before the node
                // finishes syncing; the chain can move in between. A store published at a block that left the chain
                // since stays published, and a copy of a block on the chain the node now follows replaces it
                // (InstallResume.Replace). A store published before the node left state sync mode, or before the block
                // of the install it replaced came back to the chain, is the store now: it is finished here, in any mode,
                // as one published before a stop would be at the next start.
                if (!chain.IsCanonical(manifest.Number, manifest.Hash))
                {
                    if (_logger.IsWarn) _logger.Warn($"Arkiv state sync: block {manifest.Number} ({manifest.Hash}) left the chain this node follows as its store was installed: fetching a copy of a block on that chain");
                    continue;
                }
                Finish(header);
                if (_logger.IsInfo) _logger.Info($"Arkiv state sync finished at block {header.ToString(BlockHeader.Format.Short)}: GolemDB root {header.StateRoot} verified, {accounts.Count} accounts in the local trie (root {chain.TrieRootOf(header.Hash)}), installed in {install.Elapsed.TotalSeconds:N1} s");
                return true;
            }
            catch (CopyNotWantedException e)
            {
                if (_logger.IsInfo) _logger.Info($"Arkiv state sync: the store copy at block {manifest.Number} ({manifest.Hash}) is not fetched or installed: {e.Message}");
                return SyncNoLongerNeeded(token);
            }
            catch (Exception e) when (e is not OperationCanceledException || !token.IsCancellationRequested)
            {
                if (!chain.IsCanonical(manifest.Number, manifest.Hash))
                {
                    // Not the copy's fault: its block left the chain this node follows, and may come back to it.
                    if (_logger.IsInfo) _logger.Info($"Arkiv state sync: the store copy at block {manifest.Number} ({manifest.Hash}) was not installed, as the block is no longer on the chain this node follows: {e.Message}");
                }
                else
                {
                    _failedCopies.Record(key, manifest, DateTime.UtcNow);
                    if (_logger.IsWarn) _logger.Warn($"Arkiv state sync: the store copy at block {manifest.Number} ({manifest.Hash}) was not usable, and is not fetched from {peer} again for up to {FailedCopyRetryDelay} unless it changes: {e.Message}");
                }
            }
            finally
            {
                // Never thrown from here, where it would replace the outcome; a download left behind is removed by the
                // next one, or at the next start.
                RemoveDownload(incoming, _logger);
            }
        }
        return false;
    }

    /// <summary>
    /// Removes a store copy download that a stopped node left beside the store (<see cref="ArkivChain.IncomingStoreDirectory"/>),
    /// as the node composes its chain, whether or not it syncs state from peers: a download removes the directory only
    /// when the next one starts, which a node with state, or with state sync off, never does. No download of this
    /// process has started then (the runner is given the chain once it is composed), and an install does not need the
    /// directory after a stop: it recovers from a staging directory of its own. A failure is logged.
    /// </summary>
    internal static void RemoveLeftoverDownload(ArkivChain chain, ILogger logger)
    {
        string incoming = chain.IncomingStoreDirectory;
        if (Directory.Exists(incoming) && RemoveDownload(incoming, logger) && logger.IsInfo)
        {
            logger.Info($"Arkiv state sync: removed the store copy download a stopped node left at {incoming}");
        }
    }

    /// <summary>Removes the download directory <paramref name="incoming"/>, if there is one; a failure is logged.</summary>
    private static bool RemoveDownload(string incoming, ILogger logger)
    {
        try
        {
            if (Directory.Exists(incoming)) Directory.Delete(incoming, recursive: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (logger.IsWarn) logger.Warn($"Arkiv state sync: the store copy download at {incoming} could not be removed: {e.Message}");
            return false;
        }
    }

    /// <remarks>
    /// A file's requests end with it: on any way out, the ones still in flight and their pending re-asks are cancelled and
    /// awaited, so none reaches the peer once the runner has moved on. That includes a copy no longer wanted, which is
    /// checked as each chunk arrives (<see cref="ThrowIfCopyNotWanted"/>).
    /// </remarks>
    /// <returns>
    /// False when a chunk came back empty <see cref="EmptyChunkAttempts"/> times: the peer no longer serves the copy (a
    /// newer one replaced it), or each request expired in its queue.
    /// </returns>
    private async Task<bool> Download(IArkivSyncPeer peer, StoreManifestMessage manifest, string directory, CancellationToken token)
    {
        long total = ValidateManifest(manifest, _maxStateSyncBytes);
        long available = GetAvailableFreeSpace(fileSystem, directory);
        if (total > available) throw new InvalidDataException($"the store copy needs {total} bytes, but only {available} are available");
        if (_logger.IsInfo) _logger.Info($"Arkiv state sync: fetching the store copy at block {manifest.Number} ({manifest.Hash}), {manifest.Files.Count} files, {total / (1024 * 1024)} MiB");
        Stopwatch elapsed = Stopwatch.StartNew();
        long fetched = 0;
        TimeSpan lastLog = TimeSpan.Zero;

        for (int file = 0; file < manifest.Files.Count; file++)
        {
            (string path, long size) = manifest.Files[file];
            string target = Path.GetFullPath(Path.Combine(directory, path));
            // A peer names the files; none may land outside the directory.
            if (!target.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.Ordinal) || size < 0)
            {
                throw new InvalidDataException($"the manifest names an invalid file: {path} ({size} bytes)");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using FileStream stream = new(target, FileMode.Create, FileAccess.Write, FileShare.None);
            stream.SetLength(size);

            using CancellationTokenSource requests = CancellationTokenSource.CreateLinkedTokenSource(token);
            List<Task<(long Offset, int Attempt, byte[] Data)>> inFlight = [];
            try
            {
                long nextOffset = 0;
                while (nextOffset < size || inFlight.Count > 0)
                {
                    while (nextOffset < size && inFlight.Count < ChunksInFlight)
                    {
                        long offset = nextOffset;
                        nextOffset += Math.Min(ChunkSize, size - offset);
                        inFlight.Add(FetchChunk(peer, manifest.Hash, file, offset, (int)Math.Min(ChunkSize, size - offset), 1, requests.Token));
                    }
                    Task<(long Offset, int Attempt, byte[] Data)> done = await Task.WhenAny(inFlight);
                    inFlight.Remove(done);
                    (long at, int attempt, byte[] data) = await done;
                    ThrowIfCopyNotWanted(manifest.Number);
                    int expected = (int)Math.Min(ChunkSize, size - at);
                    if (data.Length != expected)
                    {
                        if (data.Length != 0) throw new InvalidDataException($"chunk at {at} of {path} has {data.Length} bytes, {expected} expected");
                        if (attempt == EmptyChunkAttempts) return false;
                        inFlight.Add(FetchChunk(peer, manifest.Hash, file, at, expected, attempt + 1, requests.Token));
                        continue;
                    }
                    stream.Seek(at, SeekOrigin.Begin);
                    await stream.WriteAsync(data, token);
                    fetched += data.Length;
                    if (elapsed.Elapsed - lastLog > TimeSpan.FromSeconds(10) && _logger.IsInfo)
                    {
                        lastLog = elapsed.Elapsed;
                        _logger.Info($"Arkiv state sync: {fetched / (1024 * 1024)} / {total / (1024 * 1024)} MiB ({fetched / Math.Max(1, elapsed.Elapsed.TotalSeconds) / (1024 * 1024):N0} MiB/s)");
                    }
                }
            }
            finally
            {
                // What the abandoned requests answer, or throw, no longer matters.
                await requests.CancelAsync();
                await Task.WhenAll((IEnumerable<Task>)inFlight).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }
        }
        if (_logger.IsInfo) _logger.Info($"Arkiv state sync: fetched {total / (1024 * 1024)} MiB in {elapsed.Elapsed.TotalSeconds:N1} s");
        return true;
    }

    /// <summary>One chunk; a re-ask (<paramref name="attempt"/> past the first) waits <see cref="Retry"/> first.</summary>
    private static async Task<(long Offset, int Attempt, byte[] Data)> FetchChunk(
        IArkivSyncPeer peer, Hash256 hash, int file, long offset, int length, int attempt, CancellationToken token)
    {
        if (attempt > 1) await Task.Delay(Retry, token);
        return (offset, attempt, await peer.GetStoreChunk(hash, file, offset, length, token));
    }

    /// <summary>
    /// The copies that failed to download or install, by the peer that served them and the manifest that named them: such
    /// a copy is not fetched from that peer again until <c>retryDelay</c> has passed, unless the peer names another copy.
    /// At most <c>capacity</c> are kept; the oldest goes first.
    /// </summary>
    internal sealed class FailedCopies(TimeSpan retryDelay, int capacity)
    {
        private readonly List<(PublicKey Peer, StoreManifestMessage Manifest, DateTime FailedAt)> _failed = [];

        public bool IsWaiting(PublicKey peer, StoreManifestMessage manifest, DateTime now)
        {
            bool waiting = false;
            for (int i = _failed.Count - 1; i >= 0; i--)
            {
                (PublicKey failedPeer, StoreManifestMessage failedManifest, DateTime failedAt) = _failed[i];
                if (now - failedAt >= retryDelay) _failed.RemoveAt(i);
                else if (failedPeer.Equals(peer) && SameCopy(failedManifest, manifest)) waiting = true;
            }
            return waiting;
        }

        public void Record(PublicKey peer, StoreManifestMessage manifest, DateTime now)
        {
            for (int i = _failed.Count - 1; i >= 0; i--)
            {
                if (_failed[i].Peer.Equals(peer) && SameCopy(_failed[i].Manifest, manifest)) _failed.RemoveAt(i);
            }
            if (_failed.Count >= capacity) _failed.RemoveAt(0);
            _failed.Add((peer, manifest, now));
        }

        private static bool SameCopy(StoreManifestMessage a, StoreManifestMessage b) =>
            a.Number == b.Number && a.Hash == b.Hash && a.Files.SequenceEqual(b.Files);
    }

    /// <summary>The most bytes a store copy may hold (<see cref="IArkivConfig.MaxStateSyncBytes"/>).</summary>
    /// <remarks>
    /// Checked as the node is composed (<see cref="ArkivModule.RefuseUnsupportedConfiguration"/>) and as the runner is made,
    /// before any peer is asked: a limit no manifest can meet is the operator's setting, not a fault of every peer the
    /// copy would otherwise be refused from.
    /// </remarks>
    /// <exception cref="InvalidConfigurationException">State sync from peers is allowed and the limit is not positive.</exception>
    internal static long StateSyncLimit(IArkivConfig config) =>
        config.AllowUnverifiedStateSync && config.MaxStateSyncBytes <= 0
            ? throw new InvalidConfigurationException(
                $"Arkiv.MaxStateSyncBytes={config.MaxStateSyncBytes} admits no store copy: with Arkiv.AllowUnverifiedStateSync=true it must be a positive number of bytes (by default 68719476736, 64 GiB).",
                ExitCodes.ForbiddenOptionValue)
            : config.MaxStateSyncBytes;

    internal static long ValidateManifest(StoreManifestMessage manifest, long maximumBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        long total = 0;
        HashSet<string> paths = [with(StringComparer.Ordinal)];
        foreach ((string path, long size) in manifest.Files)
        {
            if (size < 0 || size > maximumBytes - total || !paths.Add(path))
                throw new InvalidDataException("the state-sync manifest exceeds the size limit or repeats a file");
            total += size;
        }
        return total;
    }

    internal static long GetAvailableFreeSpace(IFileSystem fileSystem, string directory) =>
        fileSystem.GetDriveInfos(directory).FirstOrDefault()?.AvailableFreeSpace
        ?? throw new InvalidDataException($"the state-sync directory has no supported drive: {directory}");

    /// <summary>
    /// The local account trie at the synced block: the genesis trie (whose predeploys keep their code and storage) with
    /// every account's balance and nonce as GolemDB holds them, written straight to the node store.
    /// </summary>
    private Hash256 BuildAccountTrie(IReadOnlyList<(Address Address, UInt256 Balance, ulong Nonce)> accounts)
    {
        Hash256 genesisTrie = chain.TrieRootOf(chain.GenesisHash) ?? throw new InvalidOperationException("Arkiv: the genesis account trie's root is not recorded");
        StateTree tree = new(new RawScopedTrieStore(nodeStorage), _logManager) { RootHash = genesisTrie };
        foreach ((Address address, UInt256 balance, ulong nonce) in accounts)
        {
            Account current = tree.Get(address) ?? Account.TotallyEmpty;
            tree.Set(address, current.WithChangedBalance(balance).WithChangedNonce(nonce));
        }
        tree.Commit();
        nodeStorage.Flush(onlyWal: false);
        return tree.RootHash;
    }
}
