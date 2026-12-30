// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Consensus;
using Nethermind.Core.Collections;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Synchronization.Peers;
using Nethermind.Xdc.Errors;
using Nethermind.Xdc.P2P;
using Nethermind.Xdc.RLP;
using Nethermind.Core.Specs;
using Nethermind.Xdc.Spec;
using Nethermind.Xdc.Types;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading.Tasks;

namespace Nethermind.Xdc;

public class TimeoutCertificateManager : ITimeoutCertificateManager
{
    private static readonly EthereumEcdsa _ethereumEcdsa = new(0);
    private static readonly TimeoutDecoder _timeoutDecoder = new();
    private readonly IXdcConsensusContext _consensusContext;
    private readonly ITimeoutTimer _timeoutTimer;
    private readonly ISyncPeerPool _syncPeerPool;
    private readonly ISnapshotManager _snapshotManager;
    private readonly IEpochSwitchManager _epochSwitchManager;
    private readonly ISpecProvider _specProvider;
    private readonly IBlockTree _blockTree;
    private readonly ISigner _signer;
    private readonly ILogger _logger;
    private readonly XdcPool<Timeout> _timeouts = new();
    private readonly RelayFilter _relayFilter = new();
    private readonly ConcurrentDictionary<ulong, byte> _tcBuildStartedByRound = new();

    public TimeoutCertificateManager(
        IXdcConsensusContext context,
        ITimeoutTimer timeoutTimer,
        ISyncPeerPool syncPeerPool,
        ISnapshotManager snapshotManager,
        IEpochSwitchManager epochSwitchManager,
        ISpecProvider specProvider,
        IBlockTree blockTree,
        ISigner signer,
        ILogManager logManager)
    {
        _consensusContext = context;
        this._timeoutTimer = timeoutTimer;
        this._syncPeerPool = syncPeerPool;
        this._snapshotManager = snapshotManager;
        this._epochSwitchManager = epochSwitchManager;
        this._specProvider = specProvider;
        this._blockTree = blockTree;
        this._signer = signer;
        _logger = logManager.GetClassLogger<TimeoutCertificateManager>();
        _timeoutTimer.TimeoutElapsed += (s, e) => OnCountdownTimer();
        // Every round advance cleans the pool, as a QC can keep advancing the round without a timeout certificate
        _consensusContext.NewRoundSetEvent += (s, e) => CleanupTimeouts(e.NewRound - 1);
    }

    public Task HandleTimeoutVote(Timeout timeout)
    {
        // As in XDPoSChain, relaying does not depend on pooling: a timeout for a nearby round is relayed but not pooled.
        // A node whose head crosses an epoch boundary signs the round again for the new gap, so each gap counts apart.
        if (timeout.IsMyVote || _relayFilter.TryAdmit(_consensusContext.CurrentRound, timeout.Round, timeout.Signer!, scope: timeout.GapNumber, timeout.Hash.ValueHash256))
            BroadcastTimeout(timeout);

        if (timeout.Round != _consensusContext.CurrentRound)
        {
            // Not interested in processing timeout for round different from the current one
            return Task.CompletedTask;
        }

        if (!_timeouts.TryAdd(timeout)) return Task.CompletedTask;
        IReadOnlyCollection<Timeout> collectedTimeouts = _timeouts.GetItemsByKey(timeout);

        XdcBlockHeader xdcHeader = (_blockTree.Head?.Header as XdcBlockHeader)!;
        EpochSwitchInfo? epochSwitchInfo = _epochSwitchManager.GetEpochSwitchInfo(xdcHeader);
        if (epochSwitchInfo is null)
        {
            // Failed to get epoch switch info, cannot process timeout
            return Task.CompletedTask;
        }

        IXdcReleaseSpec spec = _specProvider.GetXdcSpec(xdcHeader, timeout.Round);
        double requiredTimeouts = epochSwitchInfo.Masternodes.Length * spec.CertificateThreshold;
        if (collectedTimeouts.Count < requiredTimeouts)
        {
            if (_logger.IsDebug) _logger.Debug($"Round {timeout.Round}: {collectedTimeouts.Count}/{requiredTimeouts} timeout votes collected.");
            return Task.CompletedTask;
        }

        OnTimeoutPoolThresholdReached(collectedTimeouts, timeout, spec);
        return Task.CompletedTask;
    }

    private void BroadcastTimeout(Timeout timeout)
    {
        foreach (PeerInfo peer in _syncPeerPool.AllPeers)
        {
            if (peer.SyncPeer is IXdcConsensusPeer xdcProtocol)
                xdcProtocol.SendTimeout(timeout);
        }
    }

    private void OnTimeoutPoolThresholdReached(IEnumerable<Timeout> timeouts, Timeout timeout, IXdcReleaseSpec spec)
    {
        if (_tcBuildStartedByRound.ContainsKey(timeout.Round))
            return;

        EpochSwitchInfo? tcEpochInfo = _epochSwitchManager.GetEpochSwitchInfo(timeout.Round);
        if (tcEpochInfo is null)
        {
            if (_logger.IsDebug) _logger.Debug($"Round {timeout.Round}: failed to get epoch switch info for timeout certificate.");
            return;
        }

        using ArrayPoolList<Signature> signatures = GetMasternodeSignatures(timeouts, tcEpochInfo.Masternodes);
        double requiredSignatures = tcEpochInfo.Masternodes.Length * spec.CertificateThreshold;
        if (signatures.Count < requiredSignatures)
        {
            if (_logger.IsDebug) _logger.Debug($"Round {timeout.Round}: {signatures.Count}/{requiredSignatures} timeout votes from masternodes, not building timeout certificate.");
            return;
        }

        if (!_tcBuildStartedByRound.TryAdd(timeout.Round, 0))
            return;

        TimeoutCertificate timeoutCertificate = new(timeout.Round, signatures.AsSpan().ToArray(), timeout.GapNumber);

        ProcessTimeoutCertificate(timeoutCertificate);
        BroadcastSyncInfo();
    }

    /// <remarks>
    /// Pooled timeouts are unique per recovered signer, but were only checked against the gap snapshot's candidates;
    /// the certificate must carry masternodes of the epoch the timeout round belongs to.
    /// </remarks>
    private static ArrayPoolList<Signature> GetMasternodeSignatures(IEnumerable<Timeout> timeouts, Address[] masternodes)
    {
        HashSet<Address> masternodeSet = [.. masternodes];
        ArrayPoolList<Signature> signatures = [with(masternodes.Length)];
        foreach (Timeout timeout in timeouts)
        {
            if (timeout.Signature is not null && timeout.Signature.IsCanonical() && timeout.Signer is not null && masternodeSet.Remove(timeout.Signer))
                signatures.Add(timeout.Signature);
        }
        return signatures;
    }

    public void ProcessTimeoutCertificate(TimeoutCertificate timeoutCertificate)
    {
        if (_consensusContext.HighestTC is null || timeoutCertificate.Round > _consensusContext.HighestTC.Round)
        {
            _consensusContext.HighestTC = timeoutCertificate;
        }

        if (timeoutCertificate.Round >= _consensusContext.CurrentRound)
        {
            _logger.Info($"Timeout certificate for round {timeoutCertificate.Round} received. Advancing round to {timeoutCertificate.Round + 1}.");
            _consensusContext.SetNewRound(timeoutCertificate.Round + 1);
        }
    }

    private void CleanupTimeouts(ulong round)
    {
        const ulong retainedRoundCount = XdcConstants.PoolHygieneRound;
        _timeouts.RemoveRoundsOutsideRetention(round, retainedRoundCount);

        if (round < retainedRoundCount)
            return;

        ulong lastRoundToRemove = round - retainedRoundCount;
        foreach (KeyValuePair<ulong, byte> kvp in _tcBuildStartedByRound)
            if (kvp.Key <= lastRoundToRemove) _tcBuildStartedByRound.TryRemove(kvp.Key, out _);
    }

    public bool VerifyTimeoutCertificate(TimeoutCertificate timeoutCertificate, [NotNullWhen(false)] out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(timeoutCertificate);
        if (timeoutCertificate.Signatures is null) throw new ArgumentNullException(nameof(timeoutCertificate.Signatures));
        if (timeoutCertificate.Signatures.Length == 0)
        {
            errorMessage = "Timeout certificate must have a signature.";
            return false;
        }

        if (_blockTree.Head?.Header is not XdcBlockHeader xdcHeader)
        {
            errorMessage = "No head block to verify the timeout certificate against";
            return false;
        }

        IXdcReleaseSpec spec = _specProvider.GetXdcSpec(xdcHeader, timeoutCertificate.Round);
        if (timeoutCertificate.GapNumber > xdcHeader.Number
            || !ISnapshotManager.IsPlausibleGapNumber(timeoutCertificate.GapNumber, xdcHeader.Number, spec))
        {
            errorMessage = $"Gap number {timeoutCertificate.GapNumber} cannot back a timeout certificate near head #{xdcHeader.Number}";
            return false;
        }

        Snapshot? snapshot = _snapshotManager.GetSnapshotByGapNumber(timeoutCertificate.GapNumber);
        if (snapshot is null)
        {
            errorMessage = $"Failed to get snapshot using gap number {timeoutCertificate.GapNumber}";
            return false;
        }

        if (snapshot.NextEpochCandidates.Length == 0)
        {
            errorMessage = "Empty master node list from snapshot";
            return false;
        }

        // Signers are checked against the gap snapshot candidates first, so the epoch lookup below
        // only runs for a certificate signed by known candidates.
        ValueHash256 timeoutMsgHash = ComputeTimeoutMsgHash(timeoutCertificate.Round, timeoutCertificate.GapNumber);
        if (VotesManager.RecoverSigners(snapshot.NextEpochCandidates, timeoutCertificate.Signatures, timeoutMsgHash, out errorMessage!) is not { } signers)
        {
            return false;
        }

        EpochSwitchInfo? epochInfo = _epochSwitchManager.GetTimeoutCertificateEpochInfo(timeoutCertificate);
        if (epochInfo is null)
        {
            errorMessage = $"Failed to get epoch switch info for timeout certificate with round {timeoutCertificate.Round}";
            return false;
        }

        if (VotesManager.CountSigners(epochInfo.Masternodes, signers, out errorMessage!) is not { } signCount)
        {
            return false;
        }

        double required = epochInfo.Masternodes.Length * spec.CertificateThreshold;
        if (signCount < required)
        {
            errorMessage = $"Number of unique signers {signCount} does not meet threshold of {required}";
            return false;
        }

        errorMessage = null;
        return true;
    }

    public void OnCountdownTimer()
    {
        try
        {
            if (!AllowedToSend())
                return;

            ulong currentRound = _consensusContext.CurrentRound;
            if (_logger.IsDebug) _logger.Debug($"Internal timeout for round {currentRound}.");

            SendTimeout(currentRound);
            _consensusContext.TimeoutCounter++;

            XdcBlockHeader? xdcHeader = _blockTree.Head?.Header as XdcBlockHeader;
            IXdcReleaseSpec spec = _specProvider.GetXdcSpec(xdcHeader!, currentRound);

            if (_consensusContext.TimeoutCounter % spec.TimeoutSyncThreshold == 0)
                BroadcastSyncInfo();
        }
        finally
        {
            ResetTimer();
        }
    }

    private void BroadcastSyncInfo()
    {
        SyncInfo syncInfo = GetSyncInfo();
        foreach (PeerInfo peerInfo in _syncPeerPool.AllPeers)
        {
            if (peerInfo.SyncPeer is IXdcConsensusPeer xdcProtocolHandler)
                xdcProtocolHandler.SendSyncInfo(syncInfo);
        }
    }

    private void ResetTimer()
    {
        IXdcReleaseSpec spec = _specProvider.GetXdcSpec((_blockTree.Head?.Header as XdcBlockHeader)!, _consensusContext.CurrentRound);
        _timeoutTimer.Reset(TimeSpan.FromSeconds(spec.TimeoutPeriod));
    }

    public Task OnReceiveTimeout(Timeout timeout)
    {
        Block currentBlock = _blockTree.Head ?? throw new InvalidOperationException("Failed to get current block");
        XdcBlockHeader? currentHeader = currentBlock.Header as XdcBlockHeader;
        ulong currentBlockNumber = currentBlock.Number;
        ulong epochLength = _specProvider.GetXdcSpec(currentHeader!, timeout.Round).EpochLength;

        ulong gapDiff = timeout.GapNumber > currentBlockNumber
            ? timeout.GapNumber - currentBlockNumber
            : currentBlockNumber - timeout.GapNumber;

        if (gapDiff > 3 * epochLength)
        {
            // Discarded propagated timeout, too far away
            return Task.CompletedTask;
        }

        if (FilterTimeout(timeout))
        {
            //TODO: Broadcast Timeout
            return HandleTimeoutVote(timeout);
        }
        return Task.CompletedTask;
    }

    internal bool FilterTimeout(Timeout timeout)
    {
        if (timeout.Round < _consensusContext.CurrentRound)
        {
            if (_logger.IsDebug) _logger.Debug($"Discarded stale timeout for round {timeout.Round}, current round is {_consensusContext.CurrentRound}.");
            return false;
        }
        Snapshot? snapshot = _snapshotManager.GetSnapshotByGapNumber(timeout.GapNumber);
        if (snapshot is null || snapshot.NextEpochCandidates.Length == 0)
        {
            if (_logger.IsDebug) _logger.Debug($"Rejected timeout for round {timeout.Round}: no snapshot/candidates for gap {timeout.GapNumber}.");
            return false;
        }

        if (timeout.Signature is null || !timeout.Signature.IsCanonical())
        {
            if (_logger.IsDebug) _logger.Debug($"Rejected timeout for round {timeout.Round}: missing or non-canonical signature.");
            return false;
        }

        ValueHash256 timeoutMsgHash = ComputeTimeoutMsgHash(timeout.Round, timeout.GapNumber);
        Address? signer = _ethereumEcdsa.RecoverAddress(timeout.Signature, in timeoutMsgHash);
        timeout.Signer = signer;

        bool isKnownSigner = snapshot.NextEpochCandidates.Contains(signer!);
        if (!isKnownSigner && _logger.IsDebug) _logger.Debug($"Rejected timeout for round {timeout.Round}: signer {signer} not in candidate set.");
        return isKnownSigner;
    }

    internal SyncInfo GetSyncInfo() => new(_consensusContext.HighestQC, _consensusContext.HighestTC, isMine: true);

    private void SendTimeout(ulong currentRound)
    {
        XdcBlockHeader currentHeader = (XdcBlockHeader?)_blockTree.Head?.Header
            ?? throw new InvalidOperationException("Failed to retrieve current header");
        IXdcReleaseSpec spec = _specProvider.GetXdcSpec(currentHeader, currentRound);

        ulong gapNumber;
        if (_epochSwitchManager.IsEpochSwitchAtRound(currentRound, currentHeader))
        {
            ulong currentNumber = currentHeader.Number + 1;
            ulong offset = currentNumber % spec.EpochLength + spec.Gap;
            gapNumber = currentNumber.SaturatingSub(offset);
        }
        else
        {
            EpochSwitchInfo epochSwitchInfo = _epochSwitchManager.GetEpochSwitchInfo(currentHeader)
                ?? throw new DataExtractionException(nameof(EpochSwitchInfo));
            ulong currentNumber = epochSwitchInfo.EpochSwitchBlockInfo.BlockNumber;
            ulong offset = currentNumber % spec.EpochLength + spec.Gap;
            gapNumber = currentNumber.SaturatingSub(offset);
        }

        ValueHash256 msgHash = ComputeTimeoutMsgHash(currentRound, gapNumber);
        if (!_signer.TrySign(in msgHash, out Signature signedHash))
        {
            if (_logger.IsWarn) _logger.Warn($"XDC signer {_signer.Address} could not sign timeout for round {currentRound} — skipping broadcast.");
            return;
        }
        Timeout timeoutMsg = new(currentRound, signedHash, gapNumber, isMyVote: true);
        timeoutMsg.Signer = _signer.Address;
        if (_logger.IsDebug) _logger.Debug($"Sending my timeout vote round={timeoutMsg.Round} gap={timeoutMsg.GapNumber}.");

        HandleTimeoutVote(timeoutMsg);
    }

    // Returns true if the signer is within the master node list
    private bool AllowedToSend()
    {
        XdcBlockHeader? currentHeader = (XdcBlockHeader?)_blockTree.Head?.Header;
        EpochSwitchInfo? epochSwitchInfo = _epochSwitchManager.GetEpochSwitchInfo(currentHeader!);
        if (epochSwitchInfo is null)
            return false;
        return epochSwitchInfo.Masternodes.Contains(_signer.Address);
    }

    internal static ValueHash256 ComputeTimeoutMsgHash(ulong round, ulong gap)
    {
        Timeout timeout = new(round, null, gap);
        return _timeoutDecoder.ComputeValueHash(timeout, RlpBehaviors.ForSealing);
    }

    public long GetTimeoutsCount(Timeout timeout) => _timeouts.GetCount(timeout);
    public IDictionary<(ulong Round, Hash256 Hash), Dictionary<Address, Timeout>> GetReceivedTimeouts() => _timeouts.GetItems();
}
