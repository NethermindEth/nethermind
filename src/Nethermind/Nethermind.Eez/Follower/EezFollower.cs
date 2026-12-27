// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Data;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;

namespace Nethermind.Eez.Follower;

internal enum FollowerProgress
{
    Retry,
    Behind,
    CaughtUp,
}

/// <summary>
/// Follows the rollup from L1: scans L1 for the batches that settled it, derives every block they settle and moves
/// the safe head to what L1 stores, and the finalized head to what a finalized L1 block stores. An L1 reorganization
/// sends it back to the last settlement that survived. A settlement the local chain cannot reproduce stops the node,
/// since serving blocks L1 disagrees with would be worse than serving none. Progress is kept per L1 block, so a read
/// that fails resumes at the block it failed in. <see cref="EezDriver"/> runs it.
/// </summary>
public sealed class EezFollower(
    IEezL1Api l1,
    IL1BatchScanner scanner,
    IBatchReconciler reconciler,
    ResumePointFinder resumePoints,
    IUnsafeHeadSource unsafeHead,
    IDerivedHeaderRules headerRules,
    IEezFollowerRules rules,
    IBlockTree blockTree,
    IEezL2Engine engine,
    IEezConfig config,
    ISyncConfig syncConfig,
    EezChainRules chainRules,
    ILogManager logManager,
    IEezL1History? l1History = null,
    IFollowerStateRecovery? stateRecovery = null)
{
    /// <summary>
    /// How many settling L1 blocks are kept while L1 finalizes none of them, as on a chain without a finalized tag; an
    /// older one could only finalize an L2 block a newer one finalizes too.
    /// </summary>
    internal const int MaxPendingSettlements = 4096;

    /// <summary>How long one poll may wait on the sequencer, so a slow one never holds back what L1 settled.</summary>
    internal static readonly TimeSpan SequencerBudget = TimeSpan.FromSeconds(10);

    private readonly ILogger _logger = logManager.GetClassLogger<EezFollower>();
    private readonly Queue<SettledRecord> _settled = new();

    private FollowerHeads _heads = null!;
    private BlockHeader _start = null!;
    private ulong _registrationFrom;
    private SettledHead _cursor;
    private EezL1Block _lastScanned;
    private Hash256? _followedLatest;
    private ulong _nextL1;
    private bool _restoreFinalized;
    private (Hash256 Head, Hash256 Finalized)? _syncTarget;
    private bool _waitsForCommitments;

    internal FollowerHeads Heads => _heads;

    /// <summary>The latest L1 block the last poll saw, or <see langword="null"/> before the first.</summary>
    public EezL1Block? LatestL1 { get; private set; }

    /// <returns>
    /// Whether the follower booted; a transient failure is logged and left to the next attempt, as is a node still
    /// syncing to the commitment it boots from.
    /// </returns>
    public Task<bool> TryBoot(CancellationToken token) => Attempt(Boot, token);

    /// <returns>Whether the follower booted; <see langword="false"/> while the node syncs to the commitment it boots from.</returns>
    internal async Task<bool> Boot(CancellationToken token)
    {
        ulong chainId = await l1.GetChainId(token) ?? throw new L1SourceIncompleteException(0, "L1 does not report its chain ID.");
        if (chainId != config.L1ChainId)
        {
            throw new EezFollowerException($"L1 reports chain {chainId}, not the configured chain {config.L1ChainId}.");
        }

        await rules.ValidateL1Reference(token);
        if (NeedsSnapSync() && !await SyncToLastCommitment(token)) return false;

        _start = StartHeader();
        _registrationFrom = config.RegistryDeployBlock;
        _heads = new FollowerHeads(engine, blockTree, InitialFinalized());
        await Resume(await Latest(token), fromStart: Header(blockTree.SafeHash) is not { } safe || safe.Number <= _start.Number, token);
        return true;
    }

    /// <summary>A node set to snap sync syncs first unless it holds a processed safe head, which only the follower moves.</summary>
    private bool NeedsSnapSync() =>
        syncConfig.SnapSync && config is { SequencerEnabled: false, ComposerEnabled: false }
        && (Header(blockTree.SafeHash) is not { } safe || blockTree.GetInfo(safe.Number, safe.Hash!).Info is not { WasProcessed: true });

    /// <summary>
    /// Points the node at the last rollup commitment on L1, with the last commitment of a finalized L1 block as
    /// finalized, so it syncs the chain and state up to it from its peers; every block it takes is an ancestor of that
    /// commitment. Without a finalized commitment and an older or newer one there is no target, and the follower waits:
    /// a node set to snap sync can start a sync of its own from peers, which would move its head past the blocks the
    /// follower derives.
    /// </summary>
    /// <remarks>
    /// The target is found again on every attempt, as a consensus client sends each new head: the node syncs its state
    /// from peers that keep only recent state, so the pivot must move forward with the chain.
    /// </remarks>
    private async Task<bool> SyncToLastCommitment(CancellationToken token)
    {
        if (await resumePoints.FindSyncTarget(token) is not { } target)
        {
            if (!_waitsForCommitments && _logger.IsInfo) _logger.Info("EEZ follower waits for two rollup commitments on L1, one of them finalized, before the node syncs.");
            _waitsForCommitments = true;
            return false;
        }

        if (target != _syncTarget && _logger.IsInfo) _logger.Info($"EEZ follower syncs the node to L2 block {target.Head}, the last rollup commitment on L1.");
        _syncTarget = target;
        bool synced = await engine.SyncTo(target.Head, target.Finalized);
        engine.EnsureSoleDriver();
        return synced;
    }

    internal async Task<FollowerProgress> Poll(CancellationToken token)
    {
        engine.EnsureSoleDriver();
        _heads.UnsafeHeadHeld = true;
        bool completed = await Attempt(FollowL1, token);
        _heads.UnsafeHeadHeld = !completed || _followedLatest is null;
        await AdvanceUnsafeHead(token);
        return !completed ? FollowerProgress.Retry
            : _followedLatest is null ? FollowerProgress.Behind : FollowerProgress.CaughtUp;
    }

    private Task<bool> Attempt(Func<CancellationToken, Task> step, CancellationToken token) =>
        Attempt(async attemptToken =>
        {
            await step(attemptToken);
            return true;
        }, token);

    private async Task<bool> Attempt(Func<CancellationToken, Task<bool>> step, CancellationToken token)
    {
        try
        {
            return await step(token);
        }
        catch (Exception e) when (IsTransient(e, token))
        {
            if (_logger.IsWarn) _logger.Warn($"EEZ follower retries on the next poll: {e.Message}");
            return false;
        }
    }

    /// <summary>Whether <paramref name="e"/> clears on its own: an L1 or engine read that failed or came back incomplete.</summary>
    internal static bool IsTransient(Exception e, CancellationToken token) =>
        !token.IsCancellationRequested
        && e is L1SourceIncompleteException or EezEngineUnavailableException or HttpRequestException or DataException or OperationCanceledException;

    private async Task FollowL1(CancellationToken token)
    {
        EezL1Block latest = await Latest(token);
        LatestL1 = latest;
        if (latest.Hash == _followedLatest) return;

        _followedLatest = null;
        if (await l1.GetBlockByNumber(_lastScanned.Number, token) is not { } scanned || scanned.Hash != _lastScanned.Hash)
        {
            if (_logger.IsWarn) _logger.Warn($"L1 reorganized at or below block {_lastScanned.Number}; resuming from the last settlement that survived.");
            await Resume(latest, fromStart: false, token);
        }

        if (latest.Number >= _nextL1) await Scan(Math.Min(latest.Number, _nextL1 + config.L1LogScanBlocks - 1), token);

        await AdvanceFinalized(token);
        if (_nextL1 > latest.Number) _followedLatest = latest.Hash;
    }

    private async Task Scan(ulong to, CancellationToken token)
    {
        EezL1Block end = await Block(to, token);
        foreach (L1SettlingBlock block in await scanner.FindSettlingBlocks(_nextL1, to, token))
        {
            await Settle(block, token);
            _lastScanned = new EezL1Block { Number = block.Number, Hash = block.Hash };
            _nextL1 = block.Number + 1;
        }

        _lastScanned = end;
        _nextL1 = to + 1;
    }

    /// <summary>
    /// Reconciles every batch of <paramref name="block"/> and moves safe to where L1's commitment stands after it. The
    /// cursor moves only once the whole block is settled, so a retry starts the block over.
    /// </summary>
    private async Task Settle(L1SettlingBlock block, CancellationToken token)
    {
        EezL1Block header = await Block(block.Number, token);
        if (header.Hash != block.Hash)
        {
            l1History?.Invalidate();
            throw new L1SourceIncompleteException(block.Number, $"L1 reorganized block {block.Number} during the scan.");
        }

        L1Anchor anchor = header.ToAnchor() with { ParentHash = header.ParentHash };
        ScannedBatch[] batches = await scanner.Scan(block, header, token);
        SettledHead cursor = _cursor;
        try
        {
            foreach (ScannedBatch scanned in batches)
            {
                if (!scanned.Settlement.IsEmpty)
                {
                    cursor = await reconciler.Reconcile(scanned, anchor, cursor, _heads, token);
                }
            }
            rules.ValidateSettlement(block, cursor);
        }
        catch (EezFollowerException e)
        {
            if (await IsCanonical(block.Number, block.Hash, token)) throw;

            l1History?.Invalidate();
            throw new L1SourceIncompleteException(block.Number, $"L1 reorganized block {block.Number} while it was derived: {e.Message}");
        }

        if (rules.RecheckL1AfterDerivation && !await IsCanonical(block.Number, block.Hash, token))
        {
            l1History?.Invalidate();
            throw new L1SourceIncompleteException(block.Number, "L1 reorganized during native derivation.");
        }
        BlockHeader endpoint = cursor.Endpoint;
        if (endpoint.Number > _heads.Safe.Number)
        {
            await _heads.AdvanceSafe(endpoint);
            Remember(new SettledRecord(anchor, endpoint));
            if (_logger.IsInfo) _logger.Info($"L2 safe head {endpoint.ToString(BlockHeader.Format.Short)}, settled in L1 block {block.Number}.");
        }

        _cursor = cursor;
    }

    private void Remember(SettledRecord record)
    {
        if (_settled.Count == MaxPendingSettlements) _settled.Dequeue();

        _settled.Enqueue(record);
    }

    private async Task AdvanceFinalized(CancellationToken token)
    {
        if (await l1.GetFinalizedBlock(token) is not { } finalized) return;

        SettledRecord? last = null;
        int eligible = 0;
        foreach (SettledRecord record in _settled)
        {
            if (record.L1Number > finalized.Number) break;

            last = record;
            eligible++;
        }

        BlockHeader? endpoint = last?.L2End;
        if (endpoint is null && _restoreFinalized && _settled.TryPeek(out SettledRecord? resume))
        {
            endpoint = await ResumeFinalized(resume, finalized, token);
        }

        if (endpoint is null && _heads.Finalized.Number < _start.Number && await TryFindFinalizedRegistration(finalized, token))
        {
            endpoint = _start;
        }

        if (endpoint is not null && endpoint.Number > _heads.Finalized.Number && endpoint.Number <= _heads.Safe.Number)
        {
            await _heads.AdvanceFinalized(endpoint);
        }

        _restoreFinalized = false;
        for (int i = 0; i < eligible; i++) _settled.Dequeue();
    }

    /// <summary>
    /// Whether L1 finalized the registration of the fork block as the rollup's initial commitment, which finalizes the fork block and its
    /// ancestors. The search covers only finalized L1 blocks, so an L1 reorganization never undoes it. The scan cursor stays on the range
    /// with the registration, so a poll that fails to finalize the fork block finds it again.
    /// </summary>
    /// <exception cref="EezFollowerException">The registration names another block than the fork block.</exception>
    private async Task<bool> TryFindFinalizedRegistration(EezL1Block finalized, CancellationToken token)
    {
        while (_registrationFrom <= finalized.Number)
        {
            ulong to = Math.Min(finalized.Number, _registrationFrom + config.L1LogScanBlocks - 1);
            if (await resumePoints.FindRegistration(_registrationFrom, to, token) is { } initialRoot)
            {
                if (initialRoot != _start.Hash)
                    throw new EezFollowerException($"L1 registers {initialRoot} as the initial commitment, not the fork block {_start.ToString(BlockHeader.Format.Short)}.");

                return true;
            }

            _registrationFrom = to + 1;
        }

        return false;
    }

    /// <summary>
    /// The finalized block the follower starts with: the node's own once it reached the start block; on a fork chain before that, the
    /// last block the legacy chain finalized, an ancestor of the fork block, until L1 finalizes the fork registration.
    /// </summary>
    private BlockHeader InitialFinalized()
    {
        BlockHeader? finalized = Header(blockTree.FinalizedHash);
        if (finalized is not null && finalized.Number >= _start.Number) return finalized;
        if (chainRules.Fork is null) return _start;
        if (finalized is null)
            throw new EezFollowerException($"The node has no finalized legacy block to report below the fork block {_start.Number}.");
        if (!blockTree.IsMainChain(finalized))
            throw new EezFollowerException($"The fork block {_start.Number} is not a descendant of the finalized legacy block {finalized.ToString(BlockHeader.Format.Short)}.");

        return finalized;
    }

    /// <summary>The block the chain starts from: the fork block of a chain that continues another chain's database, or genesis.</summary>
    private BlockHeader StartHeader() => chainRules.Fork is { } fork
        ? blockTree.FindHeader(fork.Hash, BlockTreeLookupOptions.RequireCanonical, fork.Number)
            ?? throw new EezFollowerException($"The fork block {fork.Number} is not in the block tree.")
        : blockTree.Genesis ?? throw new EezFollowerException("The L2 chain has no genesis.");

    /// <summary>Continues from the last settlement L1 and the local chain agree on, or from the start block when there is none.</summary>
    /// <remarks>
    /// A snap synced node never processed the blocks below the state it synced. When an L1 reorganization leaves only
    /// such a settlement, the follower waits for L1 to settle a block the node processed.
    /// </remarks>
    private async Task Resume(EezL1Block latest, bool fromStart, CancellationToken token)
    {
        SettledRecord? record = fromStart ? null : await resumePoints.Find(latest.Number, token);
        if (record is not null && blockTree.GetInfo(record.L2End.Number, record.L2End.Hash!).Info is not { WasProcessed: true })
        {
            throw new EezEngineUnavailableException($"The last settlement on L1 names L2 block {record.L2End.Number}, which this node never processed; the follower waits for L1 to settle a processed block.");
        }
        BlockHeader endpoint = record?.L2End ?? _start;
        ulong next = record is null ? config.RegistryDeployBlock : record.L1Number + 1;
        EezL1Block lastScanned = await Block(next - 1, token);
        if (stateRecovery is not null) await stateRecovery.Restore(endpoint, token);

        BlockHeader finalized = _heads.Finalized;
        bool restoreFinalized = record is not null && record.L2End.Number > finalized.Number;
        if (restoreFinalized && record is not null)
        {
            try
            {
                if (await l1.GetFinalizedBlock(token) is { } l1Finalized)
                {
                    finalized = await ResumeFinalized(record, l1Finalized, token);
                    restoreFinalized = false;
                }
            }
            catch (Exception e) when (IsTransient(e, token))
            {
                if (_logger.IsWarn) _logger.Warn($"EEZ follower will retry finalized checkpoint recovery: {e.Message}");
            }
        }

        if (record is not null && !await IsCanonical(record.L1Number, record.L1Hash, token))
        {
            l1History?.Invalidate();
            throw new L1SourceIncompleteException(record.L1Number, "L1 reorganized during checkpoint recovery.");
        }

        l1History?.Invalidate();
        await _heads.Reset(endpoint, finalized);

        _settled.Clear();
        if (record is not null) _settled.Enqueue(record);

        _cursor = new SettledHead(endpoint, headerRules.Seed(endpoint));
        _nextL1 = next;
        _lastScanned = lastScanned;
        _followedLatest = null;
        _restoreFinalized = restoreFinalized;
        if (_logger.IsInfo) _logger.Info($"EEZ follower resumes from L2 block {endpoint.ToString(BlockHeader.Format.Short)} at L1 block {next}.");
    }

    private async Task<BlockHeader> ResumeFinalized(SettledRecord safe, EezL1Block l1Finalized, CancellationToken token)
    {
        BlockHeader current = _heads.Finalized;
        if (safe.L2End.Number <= current.Number) return current;

        SettledRecord? record = safe.L1Number <= l1Finalized.Number ? safe : await resumePoints.Find(l1Finalized.Number, token);
        if (record is null || record.L2End.Number <= current.Number) return current;

        bool settlementMatches = record.L1Number == l1Finalized.Number
            ? record.L1Hash == l1Finalized.Hash
            : record == safe || await IsCanonical(record.L1Number, record.L1Hash, token);
        if (!settlementMatches || !await IsCanonical(l1Finalized.Number, l1Finalized.Hash, token))
        {
            throw new L1SourceIncompleteException(l1Finalized.Number, "L1 reorganized during finalized checkpoint recovery.");
        }

        return record.L2End;
    }

    /// <summary>Takes the sequencer's blocks as the unsafe head; its failures never hold back what L1 settled.</summary>
    internal Task AdvanceUnsafeFromPeers(CancellationToken token)
    {
        engine.EnsureSoleDriver();
        return AdvanceUnsafeHead(token);
    }

    private async Task AdvanceUnsafeHead(CancellationToken token)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(SequencerBudget);
        try
        {
            await unsafeHead.Advance(_heads, deadline.Token);
        }
        catch (Exception e) when (IsTransient(e, token) || (e is RlpReaderException && !token.IsCancellationRequested))
        {
            if (_logger.IsWarn) _logger.Warn($"EEZ follower could not take the sequencer's head: {e.Message}");
        }
    }

    private async Task<bool> IsCanonical(ulong number, Hash256 hash, CancellationToken token) =>
        (await l1.GetBlockByNumber(number, token))?.Hash == hash;

    private async Task<EezL1Block> Block(ulong number, CancellationToken token) =>
        await l1.GetBlockByNumber(number, token) ?? throw new L1SourceIncompleteException(number, $"L1 cannot serve block {number}.");

    private async Task<EezL1Block> Latest(CancellationToken token) =>
        await l1.GetLatestBlock(token) ?? throw new L1SourceIncompleteException(0, "L1 does not report its latest block.");

    private BlockHeader? Header(Hash256? hash) => hash is null ? null : blockTree.FindHeader(hash);
}
