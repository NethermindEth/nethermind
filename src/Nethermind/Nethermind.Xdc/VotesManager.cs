// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization.Peers;
using Nethermind.Xdc.P2P;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Xdc.RLP;

namespace Nethermind.Xdc;

internal class VotesManager : IVotesManager, IDisposable
{
    private readonly IBlockTree _blockTree;
    private readonly IEpochSwitchManager _epochSwitchManager;
    private readonly ISnapshotManager _snapshotManager;
    private readonly IQuorumCertificateManager _quorumCertificateManager;
    private readonly IXdcConsensusContext _ctx;
    private readonly ISyncPeerPool _syncPeerPool;
    private readonly IForensicsProcessor _forensicsProcessor;
    private readonly ISpecProvider _specProvider;
    private readonly ISigner _signer;
    private readonly IDb _metadataDb;
    private readonly ILogger _logger;

    private readonly XdcPool<Vote> _votePool = new();
    private static readonly VoteDecoder _voteDecoder = new();
    private static readonly EthereumEcdsa _ethereumEcdsa = new(0);
    private readonly ConcurrentDictionary<ulong, byte> _qcBuildStartedByRound = new();

    // Every peer relays each vote once, so the same vote arrives about once per peer. The same bytes give the same
    // verification result, so only the first copy recovers the signer. Only accepted votes are kept: a vote rejected
    // for a missing snapshot can still be accepted later. Sized for the masternodes of the rounds kept around the
    // current one, with room for competing blocks.
    private const int VerifiedVoteCapacity = 4096;
    private readonly ClockCache<ValueHash256, Address> _verifiedVoteSigners = new(VerifiedVoteCapacity);

    // An honest masternode votes once per round, so one cached vote per signer and round covers every honest copy.
    // A masternode that votes for many blocks in a round gets its other votes verified on every copy, as before this
    // cache, and cannot push the votes of the other masternodes out of it.
    private readonly ClockCache<(Address Signer, ulong Round), ValueHash256> _cachedVoteBySignerRound = new(VerifiedVoteCapacity);
    private const int _maxBlockDistance = 7; // Maximum allowed distance from the chain head
    private const int _maxRoundDistance = 7; // Maximum allowed distance from the current round

    // Kept across restarts: a validator that forgets the round it voted in can vote again in that round after a
    // restart, before a QC for it moves the current round past it.
    private static readonly byte[] HighestVotedRoundKey = "XdcHighestVotedRound"u8.ToArray();

    // null means "never voted"; ulong.MaxValue is a valid round so null is the correct sentinel.
    private ulong? _highestVotedRound = null;

    public VotesManager(
        IXdcConsensusContext context,
        ISyncPeerPool syncPeerPool,
        IBlockTree tree,
        IEpochSwitchManager epochSwitchManager,
        ISnapshotManager snapshotManager,
        IQuorumCertificateManager quorumCertificateManager,
        ISpecProvider specProvider,
        ISigner signer,
        IForensicsProcessor forensicsProcessor,
        [KeyFilter(DbNames.Metadata)] IDb metadataDb,
        ILogManager logManager)
    {
        _blockTree = tree;
        _epochSwitchManager = epochSwitchManager;
        _snapshotManager = snapshotManager;
        _quorumCertificateManager = quorumCertificateManager;
        _ctx = context;
        _syncPeerPool = syncPeerPool;
        _forensicsProcessor = forensicsProcessor;
        _specProvider = specProvider;
        _signer = signer;
        _metadataDb = metadataDb;
        _logger = logManager.GetClassLogger<VotesManager>();
        _highestVotedRound = LoadHighestVotedRound();
        _blockTree.NewSuggestedBlock += OnNewBlock;
    }

    private void OnNewBlock(object? sender, BlockEventArgs e)
    {
        // BlockTree can raise this with null block from BlockTree.SuggestHeader.
        if (e.Block is null)
            return;

        _ = OnNewBlock((XdcBlockHeader)e.Block.Header);
    }

    public Task CastVote(BlockRoundInfo blockInfo)
    {
        EpochSwitchInfo epochSwitchInfo = _epochSwitchManager.GetEpochSwitchInfo(blockInfo.Hash) ??
            throw new ArgumentException($"Cannot find epoch info for block {blockInfo.Hash}", nameof(blockInfo));

        if (_blockTree.FindHeader(blockInfo.Hash) is not XdcBlockHeader header)
            throw new ArgumentException($"Cannot find block header for block {blockInfo.Hash}");

        IXdcReleaseSpec spec = _specProvider.GetXdcSpec(header, blockInfo.Round);
        ulong epochSwitchNumber = epochSwitchInfo.EpochSwitchBlockInfo.BlockNumber;

        ulong gapNumber;
        if (epochSwitchNumber == 0)
        {
            gapNumber = 0;
        }
        else
        {
            ulong offset = epochSwitchNumber % spec.EpochLength + spec.Gap;
            gapNumber = epochSwitchNumber.SaturatingSub(offset);
        }

        Vote vote = new(blockInfo, gapNumber, isMyVote: true);
        // Stored before signing, so a vote that leaves the node is never forgotten by a restart.
        SaveHighestVotedRound(blockInfo.Round);
        // Sets signature and signer for the vote
        if (!TrySign(vote))
        {
            if (_logger.IsWarn) _logger.Warn($"XDC signer {_signer.Address} could not sign vote for block {blockInfo.Hash} (round {blockInfo.Round}) — skipping broadcast.");
            return Task.CompletedTask;
        }

        _highestVotedRound = blockInfo.Round;

        return OnReceiveVote(vote);
    }

    private ulong? LoadHighestVotedRound()
    {
        byte[]? stored = _metadataDb.Get(HighestVotedRoundKey);
        if (stored is null)
            return null;

        if (stored.Length != sizeof(ulong))
        {
            if (_logger.IsError) _logger.Error($"Ignoring the stored highest voted round: expected {sizeof(ulong)} bytes, found {stored.Length}.");
            return null;
        }

        return BinaryPrimitives.ReadUInt64BigEndian(stored);
    }

    private void SaveHighestVotedRound(ulong round)
    {
        Span<byte> value = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(value, round);
        _metadataDb.PutSpan(HighestVotedRoundKey, value);
    }

    public Task HandleVote(Vote vote)
    {
        if (vote.ProposedBlockInfo.Round < _ctx.CurrentRound)
        {
            if (_logger.IsDebug) _logger.Debug($"Discarded stale vote for round {vote.ProposedBlockInfo.Round}, current round is {_ctx.CurrentRound}.");
            return Task.CompletedTask;
        }

        // Collect votes
        _votePool.Add(vote);
        IReadOnlyCollection<Vote> roundVotes = _votePool.GetItemsByKey(vote);
        IReadOnlyCollection<Vote> roundVotesFromOtherKeys = _votePool.GetItemsFromRoundExcludingKey(vote);
        // Forensics is expected to run asynchronously and must not block vote processing.
        // The two calls are complementary: one checks signer conflicts across pool keys in the same round,
        // the other validates against committed-QC ancestry.
        _ = _forensicsProcessor.DetectEquivocationInVotePool(vote, roundVotesFromOtherKeys);
        _ = _forensicsProcessor.ProcessVoteEquivocation(vote);

        if (_blockTree.FindHeader(vote.ProposedBlockInfo.Hash, vote.ProposedBlockInfo.BlockNumber) is not XdcBlockHeader proposedHeader)
        {
            //This is a vote for a block we have not seen yet, just return for now
            if (_logger.IsDebug) _logger.Debug($"Buffered vote for round {vote.ProposedBlockInfo.Round}, block {vote.ProposedBlockInfo.Hash} (#{vote.ProposedBlockInfo.BlockNumber}) — block not yet known locally. Pool size={roundVotes.Count}.");
            return Task.CompletedTask;
        }

        return TryBuildQc(proposedHeader, roundVotes);
    }

    /// <remarks>
    /// Catch-up path for votes that may arrive before their block. <see cref="HandleVote"/>
    /// buffers them but cannot build a QC without the header; this drains them on block arrival.
    /// </remarks>
    private async Task OnNewBlock(XdcBlockHeader header)
    {
        try
        {
            ulong round = header.ExtraConsensusData?.BlockRound ?? 0;
            if (round < _ctx.CurrentRound)
                return;
            foreach (IReadOnlyCollection<Vote> group in _votePool.GetGroupsByRound(round))
            {
                if (group.First().ProposedBlockInfo.Hash == header.Hash)
                {
                    await TryBuildQc(header, group);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            if (_logger.IsError) _logger.Error("XDC: failed to process votes for new head block", ex);
        }
    }

    private Task TryBuildQc(XdcBlockHeader proposedHeader, IReadOnlyCollection<Vote> roundVotes)
    {
        EpochSwitchInfo epochInfo = _epochSwitchManager.GetEpochSwitchInfo(proposedHeader);
        if (epochInfo is null)
            return Task.CompletedTask;

        int masternodeCount = epochInfo.Masternodes.Length;
        if (masternodeCount == 0)
            throw new InvalidOperationException($"Epoch has empty master node list for {proposedHeader.Hash}");

        double certThreshold = _specProvider.GetXdcSpec(proposedHeader, proposedHeader.ExtraConsensusData!.BlockRound).CertificateThreshold;
        double requiredVotes = masternodeCount * certThreshold;
        if (roundVotes.Count < requiredVotes)
        {
            if (_logger.IsDebug) _logger.Debug($"Round {proposedHeader.ExtraConsensusData.BlockRound}: {roundVotes.Count}/{requiredVotes} votes collected for block #{proposedHeader.ToString(BlockHeader.Format.Short)}.");
            return Task.CompletedTask;
        }

        Vote sampleVote = roundVotes.First();
        if (!sampleVote.ProposedBlockInfo.ValidateBlockInfo(proposedHeader))
            return Task.CompletedTask;

        Signature[] validSignatures = GetValidSignatures(roundVotes, epochInfo.Masternodes);
        if (validSignatures.Length < requiredVotes)
            return Task.CompletedTask;

        // Ensure QC is built only once per round:
        ulong round = proposedHeader.ExtraConsensusData!.BlockRound;
        if (!_qcBuildStartedByRound.TryAdd(round, 0))
            return Task.CompletedTask;

        OnVotePoolThresholdReached(validSignatures, sampleVote);
        return Task.CompletedTask;
    }

    private void CleanupVotes(ulong round)
    {
        const ulong retainedRoundCount = XdcConstants.PoolHygieneRound;
        _votePool.RemoveRoundsOutsideRetention(round, retainedRoundCount);

        if (round < retainedRoundCount)
            return;

        ulong lastRoundToRemove = round - retainedRoundCount;
        foreach (KeyValuePair<ulong, byte> kvp in _qcBuildStartedByRound)
            if (kvp.Key <= lastRoundToRemove) _qcBuildStartedByRound.TryRemove(kvp.Key, out _);
    }

    public bool VerifyVotingRules(BlockRoundInfo roundInfo, QuorumCertificate qc, out string? error) =>
        VerifyVotingRules(roundInfo.Hash, roundInfo.BlockNumber, roundInfo.Round, qc, out error);

    public bool VerifyVotingRules(XdcBlockHeader header, [NotNullWhen(false)] out string? error) =>
        VerifyVotingRules(header.Hash, header.Number, header.ExtraConsensusData.BlockRound, header.ExtraConsensusData.QuorumCert, out error);

    public bool VerifyVotingRules(Hash256 blockHash, ulong blockNumber, ulong roundNumber, QuorumCertificate qc, out string? error)
    {
        // _highestVotedRound is null until a vote is cast; once set, any round <= it is rejected.
        if (_highestVotedRound.HasValue && _ctx.CurrentRound <= _highestVotedRound.Value)
        {
            error = $"Already voted at round {_highestVotedRound.Value}, current round {_ctx.CurrentRound}";
            return false;
        }

        if (roundNumber != _ctx.CurrentRound)
        {
            error = $"Vote round {roundNumber} does not match current round {_ctx.CurrentRound}";
            return false;
        }

        if (_ctx.LockQC is null)
        {
            error = null;
            return true;
        }

        if (qc.ProposedBlockInfo.Round > _ctx.LockQC.ProposedBlockInfo.Round)
        {
            error = null;
            return true;
        }

        BlockRoundInfo locked = _ctx.LockQC.ProposedBlockInfo;
        if (!IsExtendingFromAncestor(blockHash, blockNumber, locked))
        {
            error =
                $"Block {blockHash} (number {blockNumber}, round {roundNumber}) does not extend from locked QC block " +
                $"{locked.Hash}(number {locked.BlockNumber}, round {locked.Round})";
            return false;
        }

        error = null;
        return true;
    }

    public Task OnReceiveVote(Vote vote)
    {
        ulong voteBlockNumber = vote.ProposedBlockInfo.BlockNumber;
        ulong currentBlockNumber = _blockTree.Head?.Number ?? throw new InvalidOperationException("Failed to get current block number");

        if (Distance(voteBlockNumber, currentBlockNumber) > _maxBlockDistance ||
            Distance(vote.ProposedBlockInfo.Round, _ctx.CurrentRound) > _maxRoundDistance)
        {
            // Discarded propagated vote, too far away
            if (_logger.IsDebug) _logger.Debug($"Discarded vote for round {vote.ProposedBlockInfo.Round} (current={_ctx.CurrentRound}), block #{voteBlockNumber} (head=#{currentBlockNumber}) — too far away.");
            return Task.CompletedTask;
        }

        if (!IsPlausibleGapNumber(vote.GapNumber, currentBlockNumber))
        {
            if (_logger.IsDebug) _logger.Debug($"Discarded vote for round {vote.ProposedBlockInfo.Round}: gap number {vote.GapNumber} cannot back a vote near head #{currentBlockNumber}.");
            return Task.CompletedTask;
        }

        if (!IsVerified(vote))
            return Task.CompletedTask;

        BroadcastVote(vote);
        return HandleVote(vote);
    }

    private static ulong Distance(ulong a, ulong b) => a > b ? a - b : b - a;

    /// <remarks>
    /// The gap number selects the snapshot a vote is verified against, before its signature is checked, so it is
    /// bounded first. A vote for a block near the head is backed by a gap block at most two epochs and a gap below
    /// it, which three epochs cover; 0 is the gap of an epoch that starts within the first gap of the chain.
    /// Mirrors XinFinOrg/XDPoSChain#2921.
    /// </remarks>
    private bool IsPlausibleGapNumber(ulong gapNumber, ulong headNumber)
    {
        IXdcReleaseSpec spec = _specProvider.GetXdcSpec(headNumber, _ctx.CurrentRound);
        return Distance(gapNumber, headNumber) <= 3 * spec.EpochLength
            && (gapNumber == 0 || ISnapshotManager.IsTimeForSnapshot(gapNumber, spec));
    }

    private bool IsVerified(Vote vote)
    {
        // The hash encodes the signature, so a vote without one is rejected before it is hashed.
        if (vote.Signature is null)
        {
            if (_logger.IsDebug) _logger.Debug($"Rejected vote for round {vote.ProposedBlockInfo.Round}: missing or malleable signature.");
            return false;
        }

        ValueHash256 hash = vote.Hash.ValueHash256;
        if (_verifiedVoteSigners.TryGet(hash, out Address? signer))
        {
            vote.Signer ??= signer;
            return true;
        }

        if (!VerifyVote(vote))
            return false;

        (Address Signer, ulong Round) signerRound = (vote.Signer!, vote.ProposedBlockInfo.Round);
        if (_cachedVoteBySignerRound.TryGet(signerRound, out ValueHash256 cachedHash) && cachedHash != hash)
            return true;

        _cachedVoteBySignerRound.Set(signerRound, hash);
        _verifiedVoteSigners.Set(hash, vote.Signer!);
        return true;
    }

    private bool VerifyVote(Vote vote)
    {
        Snapshot snapshot = _snapshotManager.GetSnapshotByGapNumber(vote.GapNumber);
        if (snapshot is null)
        {
            if (_logger.IsDebug) _logger.Debug($"Rejected vote for round {vote.ProposedBlockInfo.Round}: no snapshot for gap {vote.GapNumber}.");
            return false;
        }
        if (vote.Signature is null || !vote.Signature.IsCanonical())
        {
            if (_logger.IsDebug) _logger.Debug($"Rejected vote for round {vote.ProposedBlockInfo.Round}: missing or non-canonical signature.");
            return false;
        }

        vote.Signer ??= _ethereumEcdsa.RecoverVoteSigner(vote);
        bool isKnownSigner = snapshot.NextEpochCandidates.Any(x => x == vote.Signer);
        if (!isKnownSigner && _logger.IsDebug) _logger.Debug($"Rejected vote for round {vote.ProposedBlockInfo.Round}: signer {vote.Signer} not in candidate set.");
        return isKnownSigner;
    }

    private void BroadcastVote(Vote vote)
    {
        foreach (PeerInfo peer in _syncPeerPool.AllPeers)
        {
            if (peer.SyncPeer is IXdcConsensusPeer xdcProtocol)
                xdcProtocol.SendVote(vote);
        }
    }

    private void OnVotePoolThresholdReached(Signature[] validSignatures, Vote currVote)
    {
        QuorumCertificate qc = new(currVote.ProposedBlockInfo, validSignatures, currVote.GapNumber);
        _quorumCertificateManager.CommitCertificate(qc);
        CleanupVotes(currVote.ProposedBlockInfo.Round);
    }

    private bool IsExtendingFromAncestor(Hash256 blockHash, ulong blockNumber, BlockRoundInfo ancestorBlockInfo)
    {
        if (blockNumber < ancestorBlockInfo.BlockNumber)
            return false;

        ulong blockNumDiff = blockNumber - ancestorBlockInfo.BlockNumber;
        Hash256 nextBlockHash = blockHash;

        for (ulong i = 0; i < blockNumDiff; i++)
        {
            if (_blockTree.FindHeader(nextBlockHash) is not XdcBlockHeader parentHeader)
                return false;

            nextBlockHash = parentHeader.ParentHash;
        }

        return nextBlockHash == ancestorBlockInfo.Hash;
    }

    private static Signature[] GetValidSignatures(IEnumerable<Vote> votes, Address[] masternodes)
    {
        HashSet<Address> masternodeSet = [.. masternodes];
        List<Signature> signatures = [];
        foreach (Vote vote in votes)
        {
            if (vote.Signature is null || !vote.Signature.IsCanonical())
                continue;

            vote.Signer ??= _ethereumEcdsa.RecoverVoteSigner(vote);

            if (masternodeSet.Contains(vote.Signer))
            {
                signatures.Add(vote.Signature);
            }
        }
        return signatures.ToArray();
    }

    /// <summary>
    /// Verifies each signature against <paramref name="allowedSigners"/>, deduplicates by
    /// recovered address, and returns the number of distinct valid signers.
    /// </summary>
    /// <remarks>
    /// A signer that appears more than once counts once and does not invalidate the certificate,
    /// as in XDPoSChain's <c>RecoverUniqueSigners</c>. A high-S signature still invalidates it.
    /// </remarks>
    /// <returns>
    /// Distinct signers count if all signatures are valid, or <c>null</c>
    /// if there's any validation <paramref name="error"/>.
    /// </returns>
    public static int? CountValidSignatures(
        IReadOnlyCollection<Address> allowedSigners,
        IReadOnlyCollection<Signature> signatures,
        ValueHash256 messageHash,
        out string? error)
    {
        //TODO: try to minimize number of allocations, at least for common cases
        Dictionary<Address, int> signedBy = [with(allowedSigners.Count)];
        foreach (Address signer in allowedSigners)
            signedBy.TryAdd(signer, 0);

        int count = 0;
        string? localError = null; // concurrent "overwrite" is ok, no need to synchronize
        Parallel.ForEach(signatures, (s, state) =>
        {
            if (!s.IsCanonical())
            {
                localError = "Certificate contains a non-canonical signature";
                state.Stop();
                return;
            }

            // Recovery fails for off-curve r (e.g. r = 0) that still passes the low-s check.
            Address? signer = _ethereumEcdsa.RecoverAddress(s, messageHash);
            ref int signCount = ref signer is null ? ref Unsafe.NullRef<int>() : ref CollectionsMarshal.GetValueRefOrNullRef(signedBy, signer);

            if (Unsafe.IsNullRef(ref signCount))
            {
                localError = "Certificate contains an invalid signature";
                state.Stop();
                return;
            }

            if (Interlocked.Increment(ref signCount) == 1)
                Interlocked.Increment(ref count);
        });

        error = localError;
        return error is null ? count : null;
    }

    private bool TrySign(Vote vote)
    {
        ValueHash256 hash = _voteDecoder.ComputeValueHash(vote, RlpBehaviors.ForSealing);
        if (!_signer.TrySign(in hash, out Signature signature))
            return false;
        vote.Signature = signature;
        vote.Signer = _signer.Address;
        return true;
    }

    public long GetVotesCount(Vote vote) => _votePool.GetCount(vote);

    public void Dispose() => _blockTree.NewSuggestedBlock -= OnNewBlock;

    public IDictionary<(ulong Round, Hash256 Hash), Dictionary<Address, Vote>> GetReceivedVotes() => _votePool.GetItems();
}
