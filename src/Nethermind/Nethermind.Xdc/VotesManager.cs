// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac.Features.AttributeFilters;
using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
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
using System.IO;
using System.Linq;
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
    private readonly IDb _votesDb;
    private readonly ILogger _logger;

    private readonly XdcPool<Vote> _votePool = new();
    private readonly RelayFilter _relayFilter = new();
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
    private static readonly byte[] HighestVotedRoundKey = "HighestVotedRound"u8.ToArray();

    // null means "never voted"; ulong.MaxValue is a valid round so null is the correct sentinel.
    private ulong? _highestVotedRound = null;
    private readonly Lock _highestVotedRoundLock = new();

    private const string VotedRoundUnknownMessage =
        $"The highest voted round in the {XdcRocksDbConfigFactory.XdcVotesDbName} database cannot be read. The node keeps syncing but does not vote. " +
        $"To recover, stop the node, wait until the network has moved past the rounds it may have voted in, delete the {XdcRocksDbConfigFactory.XdcVotesDbName} database folder and start it again.";

    // Set when the stored round cannot be read. Unlike "never voted", this must not allow a vote.
    private readonly bool _isVotedRoundUnknown;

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
        [KeyFilter(XdcRocksDbConfigFactory.XdcVotesDbName)] IDb votesDb,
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
        _votesDb = votesDb;
        _logger = logManager.GetClassLogger<VotesManager>();
        try
        {
            _highestVotedRound = LoadHighestVotedRound();
        }
        catch (Exception e)
        {
            _isVotedRoundUnknown = true;
            if (_logger.IsError) _logger.Error(VotedRoundUnknownMessage, e);
        }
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
        if (_isVotedRoundUnknown)
        {
            Metrics.VotesSkippedVotedRoundUnavailable++;
            if (_logger.IsError) _logger.Error($"Not voting in round {blockInfo.Round}. {VotedRoundUnknownMessage}");
            return Task.CompletedTask;
        }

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
        // Stored before signing, so a restart does not forget a vote that left the node. If signing then fails, the
        // node gives up its vote in this round.
        try
        {
            if (!TrySaveHighestVotedRound(blockInfo.Round))
            {
                if (_logger.IsDebug) _logger.Debug($"Not voting in round {blockInfo.Round}: already voted in this or a higher round.");
                return Task.CompletedTask;
            }
        }
        catch
        {
            Metrics.VotesSkippedVotedRoundUnavailable++;
            throw;
        }

        // Sets signature and signer for the vote
        if (!TrySign(vote))
        {
            if (_logger.IsWarn) _logger.Warn($"XDC signer {_signer.Address} could not sign vote for block {blockInfo.Hash} (round {blockInfo.Round}) — skipping broadcast.");
            return Task.CompletedTask;
        }

        return OnReceiveVote(vote);
    }

    /// <exception cref="InvalidDataException">The stored value is not a round, or a database repair may have changed it.</exception>
    private ulong? LoadHighestVotedRound()
    {
        if (_votesDb.WasRepairedOnOpen)
            throw new InvalidDataException("The database was repaired, which can drop the record or restore an older one.");

        byte[]? stored = _votesDb.Get(HighestVotedRoundKey);
        if (stored is null)
            return null;

        return stored.Length == sizeof(ulong)
            ? BinaryPrimitives.ReadUInt64BigEndian(stored)
            : throw new InvalidDataException($"Expected {sizeof(ulong)} bytes, found {stored.Length}.");
    }

    /// <remarks>
    /// Votes for different rounds can be cast concurrently, so the check and the write are one step. Otherwise a
    /// delayed lower round could overwrite a higher one.
    /// </remarks>
    /// <returns><c>false</c> if this or a higher round is already stored.</returns>
    private bool TrySaveHighestVotedRound(ulong round)
    {
        Span<byte> value = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(value, round);
        lock (_highestVotedRoundLock)
        {
            if (round <= _highestVotedRound)
                return false;

            _votesDb.PutSpan(HighestVotedRoundKey, value);
            _highestVotedRound = round;
            return true;
        }
    }

    public Task HandleVote(Vote vote) => HandleVote(vote, relay: false);

    private Task HandleVote(Vote vote, bool relay)
    {
        if (vote.ProposedBlockInfo.Round < _ctx.CurrentRound)
        {
            if (relay) RelayVote(vote);
            if (_logger.IsDebug) _logger.Debug($"Discarded stale vote for round {vote.ProposedBlockInfo.Round}, current round is {_ctx.CurrentRound}.");
            return Task.CompletedTask;
        }

        // Collect votes
        if (!_votePool.TryAdd(vote)) return Task.CompletedTask;
        if (relay) RelayVote(vote);
        _ = _forensicsProcessor.ProcessVoteEquivocation(vote);

        if (_blockTree.FindHeader(vote.ProposedBlockInfo.Hash, vote.ProposedBlockInfo.BlockNumber) is not XdcBlockHeader proposedHeader)
        {
            //This is a vote for a block we have not seen yet, just return for now
            if (_logger.IsDebug) _logger.Debug($"Buffered vote for round {vote.ProposedBlockInfo.Round}, block {vote.ProposedBlockInfo.Hash} (#{vote.ProposedBlockInfo.BlockNumber}) — block not yet known locally. Pool size={_votePool.GetCount(vote)}.");
            return Task.CompletedTask;
        }

        return TryBuildQc(proposedHeader, _votePool.GetItemsByKey(vote));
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
            using ArrayPoolList<IReadOnlyCollection<Vote>> groups = _votePool.GetGroupsByRound(round);
            foreach (IReadOnlyCollection<Vote> group in groups)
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
        EpochSwitchInfo? epochInfo = _epochSwitchManager.GetEpochSwitchInfo(proposedHeader);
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

    public bool VerifyVotingRules(BlockRoundInfo roundInfo, QuorumCertificate qc, [NotNullWhen(false)] out string? error) =>
        VerifyVotingRules(roundInfo.Hash, roundInfo.BlockNumber, roundInfo.Round, qc, out error);

    public bool VerifyVotingRules(XdcBlockHeader header, [NotNullWhen(false)] out string? error) =>
        VerifyVotingRules(header.Hash!, header.Number, header.ExtraConsensusData!.BlockRound, header.ExtraConsensusData.QuorumCert!, out error);

    public bool VerifyVotingRules(Hash256 blockHash, ulong blockNumber, ulong roundNumber, QuorumCertificate qc, [NotNullWhen(false)] out string? error)
    {
        ulong? highestVotedRound;
        lock (_highestVotedRoundLock)
        {
            highestVotedRound = _highestVotedRound;
        }

        // highestVotedRound is null until a vote is cast; once set, any round <= it is rejected.
        if (highestVotedRound.HasValue && _ctx.CurrentRound <= highestVotedRound.Value)
        {
            error = $"Already voted at round {highestVotedRound.Value}, current round {_ctx.CurrentRound}";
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

        return HandleVote(vote, relay: true);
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
        Snapshot? snapshot = _snapshotManager.GetSnapshotByGapNumber(vote.GapNumber);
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

    private void RelayVote(Vote vote)
    {
        if (vote.IsMyVote || _relayFilter.TryAdmit(_ctx.CurrentRound, vote.ProposedBlockInfo.Round, vote.Signer!, scope: 0, vote.Hash.ValueHash256))
            BroadcastVote(vote);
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

            nextBlockHash = parentHeader.ParentHash!;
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

            if (masternodeSet.Contains(vote.Signer!))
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
        out string? error) =>
        RecoverSigners(allowedSigners, signatures, messageHash, out error) is { } signers
            ? new HashSet<Address>(signers).Count
            : null;

    /// <summary>
    /// Recovers the signer of each signature and requires every signer to be in <paramref name="allowedSigners"/>.
    /// </summary>
    /// <returns>
    /// The recovered signers in signature order, or <c>null</c> if there's any validation <paramref name="error"/>.
    /// </returns>
    public static Address[]? RecoverSigners(
        IReadOnlyCollection<Address> allowedSigners,
        IReadOnlyCollection<Signature> signatures,
        ValueHash256 messageHash,
        out string? error)
    {
        if (signatures.Count > allowedSigners.Count)
        {
            error = TooManySignaturesError;
            return null;
        }

        HashSet<Address> allowed = [.. allowedSigners];
        Address[] signers = new Address[signatures.Count];
        string? localError = null; // concurrent "overwrite" is ok, no need to synchronize
        Parallel.ForEach(signatures, (s, state, index) =>
        {
            if (!s.IsCanonical())
            {
                localError = "Certificate contains a non-canonical signature";
                state.Stop();
                return;
            }

            // Recovery fails for off-curve r (e.g. r = 0) that still passes the low-s check.
            Address? signer = _ethereumEcdsa.RecoverAddress(s, messageHash);
            if (signer is null || !allowed.Contains(signer))
            {
                localError = InvalidSignatureError;
                state.Stop();
                return;
            }

            signers[index] = signer;
        });

        error = localError;
        return error is null ? signers : null;
    }

    /// <summary>
    /// Checks that every recovered signer is in <paramref name="allowedSigners"/> and counts the distinct ones.
    /// </summary>
    /// <returns>
    /// Distinct signers count, or <c>null</c> if there's any validation <paramref name="error"/>.
    /// </returns>
    public static int? CountSigners(IReadOnlyCollection<Address> allowedSigners, Address[] signers, out string? error)
    {
        if (signers.Length > allowedSigners.Count)
        {
            error = TooManySignaturesError;
            return null;
        }

        HashSet<Address> allowed = [.. allowedSigners];
        HashSet<Address> distinct = [with(signers.Length)];
        foreach (Address signer in signers)
        {
            if (!allowed.Contains(signer))
            {
                error = InvalidSignatureError;
                return null;
            }

            distinct.Add(signer);
        }

        error = null;
        return distinct.Count;
    }

    private const string TooManySignaturesError = "Certificate contains more signatures than eligible signers";
    private const string InvalidSignatureError = "Certificate contains an invalid signature";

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
