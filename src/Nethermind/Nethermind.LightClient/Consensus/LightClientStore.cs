// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Crypto;
using Nethermind.Serialization.Ssz;
using Nethermind.Serialization.Ssz.Merkleization;

namespace Nethermind.LightClient.Consensus;

internal sealed class IrrelevantLightClientUpdateException() : IOException("Update is not relevant to the current sync period.");
internal class LightClientLocalStateException(string message) : IOException(message);
internal sealed class LightClientClockException(string message = "Authenticated optimistic head is ahead of the local clock; verify the system clock.")
    : LightClientLocalStateException(message);
internal class LightClientFutureUpdateException(string message = "Verified update has future signature-slot metadata.")
    : LightClientLocalStateException(message);
internal sealed class LightClientFutureSlotException(ulong signatureSlot)
    : LightClientFutureUpdateException("Authenticated update is waiting for its signature slot.")
{
    internal ulong SignatureSlot { get; } = signatureSlot;
}

/// <summary>Authenticates finalized and optimistic headers from a trusted beacon checkpoint.</summary>
/// <remarks>
/// Implements the consensus-specs light client sync protocol using the Electra and Gloas proof indices.
/// A force step does not expose its target as finalized to RPC. Subsequent supermajority finality
/// still inherits the trust of any committee admitted by timeout recovery.
/// One synchronization owner calls <see cref="Process(LightClientUpdate, ulong)"/>;
/// RPC readers receive copies of atomically published snapshots.
/// https://ethereum.github.io/consensus-specs/specs/altair/light-client/sync-protocol/
/// </remarks>
internal sealed class LightClientStore
{
    private readonly BeaconChainSpec _spec;
    private Snapshot _snapshot;
    private PreparedCommittee? _currentCommitteeKeys;
    private PreparedCommittee? _nextCommitteeKeys;

    internal sealed class PreparedCommittee(SyncCommittee committee)
    {
        private readonly BlsPublicKey[] _keys = new BlsPublicKey[Presets.SyncCommitteeSize];
        private readonly long[] _points = new long[Presets.SyncCommitteeSize * Bls.P1Affine.Sz];
        private readonly bool[] _valid = new bool[Presets.SyncCommitteeSize];

        internal SyncCommittee Committee { get; } = committee;

        internal Bls.P1Affine Get(int index)
        {
            BlsPublicKey key = Committee.Pubkeys![index];
            Bls.P1Affine point = new(_points.AsSpan(index * Bls.P1Affine.Sz, Bls.P1Affine.Sz));
            if (!_valid[index] || _keys[index] != key)
            {
                // A changed or rejected encoding must never reuse the old decoded point.
                _valid[index] = false;
                Require(point.TryDecode(key.Bytes, out _) && !point.IsInf() && point.InGroup(), "Invalid sync committee public key.");
                _keys[index] = key;
                _valid[index] = true;
            }
            return point;
        }
    }

    private sealed record Snapshot(
        LightClientHeader Header,
        LightClientHeader SyncHeader,
        LightClientHeader OptimisticHeader,
        SyncCommittee CurrentCommittee,
        SyncCommittee? NextCommittee,
        LightClientUpdate? BestUpdate,
        int PreviousMaxParticipants,
        int CurrentMaxParticipants);

    public LightClientStore(BeaconChainSpec spec, Hash256 checkpoint, LightClientBootstrap bootstrap, ulong currentSlot)
    {
        _spec = spec;
        Require(bootstrap.Header?.Beacon is { ParentRoot: not null, StateRoot: not null, BodyRoot: not null } beacon &&
            SszRoots.HashTreeRoot(beacon) == checkpoint, "Bootstrap does not match the trusted checkpoint.");
        ValidateSupportedSlot(currentSlot);
        ValidateHeader(bootstrap.Header);
        LightClientHeader header = bootstrap.Header!;
        RequireLocal(header.Beacon!.Slot <= currentSlot, "Checkpoint is in the future.");
        ValidateCommittee(bootstrap.CurrentSyncCommittee);
        Require(VerifyBranch(SszRoots.HashTreeRoot(bootstrap.CurrentSyncCommittee!), bootstrap.CurrentSyncCommitteeBranch,
            HeaderFork(header).CurrentSyncCommitteeGindex, header.Beacon.StateRoot!), "Invalid current sync committee proof.");
        LightClientHeader copy = CloneHeader(header);
        _snapshot = new(copy, copy, copy, Clone(bootstrap.CurrentSyncCommittee!), null, null, 0, 0);
        RequireRecent(currentSlot);
    }

    /// <summary>Requires the most recent authenticated header to be no more than 256 epochs of slots old.</summary>
    /// <remarks>
    /// Uses the minimum validator withdrawal delay, a lower bound of the Electra and Gloas weak-subjectivity periods.
    /// The state-dependent churn term is not computed without the full authenticated validator state.
    /// https://ethereum.github.io/consensus-specs/specs/gloas/weak-subjectivity/
    /// </remarks>
    /// <exception cref="LightClientLocalStateException">The authenticated state is too old to trust.</exception>
    /// <exception cref="LightClientClockException">The authenticated head is ahead of the local clock.</exception>
    internal void RequireRecent(ulong currentSlot) => RequireRecent(Volatile.Read(ref _snapshot), currentSlot);

    internal bool IsRecent(ulong currentSlot) => IsRecent(Volatile.Read(ref _snapshot), currentSlot);

    private bool IsRecent(Snapshot snapshot, ulong currentSlot) =>
        GetOptimisticAge(snapshot, currentSlot) <= Presets.MinValidatorWithdrawabilityDelay * _spec.SlotsPerEpoch;

    private void RequireRecent(Snapshot snapshot, ulong currentSlot) =>
        RequireLocal(IsRecent(snapshot, currentSlot),
            "Authenticated light-client state is older than the conservative 256-epoch weak-subjectivity bound; supply a recent trusted checkpoint.");

    private static ulong GetOptimisticAge(Snapshot snapshot, ulong currentSlot)
    {
        ulong optimisticSlot = snapshot.OptimisticHeader.Beacon!.Slot;
        if (optimisticSlot > currentSlot) throw new LightClientClockException();
        return currentSlot - optimisticSlot;
    }

    /// <summary>A detached copy of the most recent authenticated finalized header.</summary>
    public LightClientHeader FinalizedHeader => CloneHeader(Volatile.Read(ref _snapshot).Header);

    /// <summary>A detached copy of the best authenticated header; it may be unfinalized.</summary>
    public LightClientHeader OptimisticHeader => CloneHeader(Volatile.Read(ref _snapshot).OptimisticHeader);

    internal (ulong Finalized, ulong Optimistic) HeadSlots
    {
        get
        {
            Snapshot snapshot = Volatile.Read(ref _snapshot);
            return (snapshot.Header.Beacon!.Slot, snapshot.OptimisticHeader.Beacon!.Slot);
        }
    }

    /// <summary>The sync committee period currently used to authenticate updates.</summary>
    public ulong Period => PeriodAtSlot(Volatile.Read(ref _snapshot).SyncHeader.Beacon!.Slot);

    /// <summary>Whether the next committee is authenticated and available for period rollover.</summary>
    public bool NextSyncCommitteeKnown => Volatile.Read(ref _snapshot).NextCommittee is not null;

    internal (ulong Period, bool NextKnown) SyncProgress
    {
        get
        {
            Snapshot snapshot = Volatile.Read(ref _snapshot);
            return (PeriodAtSlot(snapshot.SyncHeader.Beacon!.Slot), snapshot.NextCommittee is not null);
        }
    }

    internal int PreviousMaxParticipants => Volatile.Read(ref _snapshot).PreviousMaxParticipants;

    internal int CurrentMaxParticipants => Volatile.Read(ref _snapshot).CurrentMaxParticipants;
    internal bool HasBestUpdate => Volatile.Read(ref _snapshot).BestUpdate is not null;

    /// <summary>Compares authenticated replay state, excluding the separately persisted recovery candidate.</summary>
    internal bool HasSameAuthenticatedState(LightClientStore other)
    {
        Snapshot left = Volatile.Read(ref _snapshot), right = Volatile.Read(ref other._snapshot);
        return SszRoots.HashTreeRoot(left.Header.Beacon!) == SszRoots.HashTreeRoot(right.Header.Beacon!) &&
            SszRoots.HashTreeRoot(left.SyncHeader.Beacon!) == SszRoots.HashTreeRoot(right.SyncHeader.Beacon!) &&
            SszRoots.HashTreeRoot(left.OptimisticHeader.Beacon!) == SszRoots.HashTreeRoot(right.OptimisticHeader.Beacon!) &&
            SszRoots.HashTreeRoot(left.CurrentCommittee) == SszRoots.HashTreeRoot(right.CurrentCommittee) &&
            (left.NextCommittee is null ? right.NextCommittee is null : right.NextCommittee is not null &&
                SszRoots.HashTreeRoot(left.NextCommittee) == SszRoots.HashTreeRoot(right.NextCommittee)) &&
            left.PreviousMaxParticipants == right.PreviousMaxParticipants && left.CurrentMaxParticipants == right.CurrentMaxParticipants;
    }

    /// <summary>A detached copy of the best signed update available for timeout recovery.</summary>
    internal LightClientUpdate? BestUpdate
    {
        get
        {
            LightClientUpdate? update = Volatile.Read(ref _snapshot).BestUpdate;
            return update is null ? null : CloneUpdate(update);
        }
    }

    /// <summary>Revalidates a saved recovery candidate without changing authenticated heads or committee participation.</summary>
    internal void RestoreBestUpdate(LightClientUpdate? update, ulong currentSlot)
    {
        if (update is null)
        {
            Volatile.Write(ref _snapshot, _snapshot with { BestUpdate = null });
            return;
        }
        ProcessCore(update.AttestedHeader, update.FinalizedHeader, update.FinalityBranch,
            update.NextSyncCommittee, update.NextSyncCommitteeBranch, update.SyncAggregate,
            update.SignatureSlot, currentSlot, restoreCandidate: true);
    }

    public int Process(LightClientFinalityUpdate update, ulong currentSlot) => Process(new LightClientUpdate
    {
        AttestedHeader = update.AttestedHeader,
        FinalizedHeader = update.FinalizedHeader,
        FinalityBranch = update.FinalityBranch,
        SyncAggregate = update.SyncAggregate,
        SignatureSlot = update.SignatureSlot,
    }, currentSlot);

    /// <summary>Validates an update and advances the finalized header only with supermajority finality.</summary>
    /// <returns>The number of participating sync committee members in the verified signature.</returns>
    /// <exception cref="InvalidDataException">An update is malformed or unauthenticated.</exception>
    /// <exception cref="LightClientLocalStateException">The local clock or sync committee state cannot apply the update yet.</exception>
    public int Process(LightClientUpdate update, ulong currentSlot) => ProcessCore(
        update.AttestedHeader, update.FinalizedHeader, update.FinalityBranch,
        update.NextSyncCommittee, update.NextSyncCommitteeBranch, update.SyncAggregate,
        update.SignatureSlot, currentSlot);

    /// <summary>Tracks a signed head without making it available as finalized state.</summary>
    /// <returns>The number of participating sync committee members in the verified signature.</returns>
    public int Process(LightClientOptimisticUpdate update, ulong currentSlot) => ProcessCore(
        update.AttestedHeader, null, null, null, null, update.SyncAggregate,
        update.SignatureSlot, currentSlot);

    /// <summary>Returns the applied recovery candidate when its timeout has elapsed and its resulting head is recent.</summary>
    /// <remarks>Live sync can wait for a verified pending candidate to reach its timeout. Any resulting head must pass the same absolute recency bound.</remarks>
    /// <exception cref="LightClientLocalStateException">The proposed state is too old or ahead of the local clock.</exception>
    internal LightClientUpdate? ForceUpdateRecent(ulong currentSlot)
    {
        Snapshot snapshot = _snapshot;
        if (snapshot.BestUpdate is not { } candidate)
        {
            RequireRecent(snapshot, currentSlot);
            return null;
        }
        _ = GetOptimisticAge(snapshot, currentSlot);
        if (!IsForceDue(snapshot.SyncHeader.Beacon!.Slot, currentSlot)) return null;

        Snapshot proposal = ApplyForce(snapshot, candidate);
        RequireRecent(proposal, currentSlot);
        LightClientUpdate applied = CloneUpdate(candidate);
        Volatile.Write(ref _snapshot, proposal);
        return applied;
    }

    /// <summary>Advances the sync committee after an update timeout, while retaining the proven finalized head.</summary>
    public bool ForceUpdate(ulong currentSlot)
    {
        Snapshot snapshot = _snapshot;
        if (snapshot.BestUpdate is not { } best || !IsForceDue(snapshot.SyncHeader.Beacon!.Slot, currentSlot))
            return false;
        Volatile.Write(ref _snapshot, ApplyForce(snapshot, best));
        return true;
    }

    private bool IsForceDue(ulong syncSlot, ulong currentSlot) =>
        currentSlot > syncSlot && currentSlot - syncSlot > _spec.SlotsPerEpoch * Presets.EpochsPerSyncCommitteePeriod;

    private Snapshot ApplyForce(Snapshot snapshot, LightClientUpdate best)
    {
        LightClientHeader target = HasNonzeroBranch(best.FinalityBranch) &&
            best.FinalizedHeader!.Beacon!.Slot > snapshot.SyncHeader.Beacon!.Slot
            ? best.FinalizedHeader : best.AttestedHeader!;
        ulong storePeriod = PeriodAtSlot(snapshot.SyncHeader.Beacon!.Slot);
        ulong targetPeriod = PeriodAtSlot(target.Beacon!.Slot);
        Require(targetPeriod <= storePeriod + 1, "Forced update skips a sync committee period.");
        SyncCommittee currentCommittee = snapshot.CurrentCommittee;
        SyncCommittee? nextCommittee = snapshot.NextCommittee;
        if (targetPeriod == storePeriod + 1)
        {
            Require(nextCommittee is not null, "Cannot rotate an unknown committee.");
            currentCommittee = nextCommittee!;
            nextCommittee = HasNonzeroBranch(best.NextSyncCommitteeBranch) &&
                PeriodAtSlot(best.AttestedHeader!.Beacon!.Slot) == targetPeriod ? Clone(best.NextSyncCommittee!) : null;
        }
        else if (nextCommittee is null && HasNonzeroBranch(best.NextSyncCommitteeBranch) &&
            PeriodAtSlot(best.AttestedHeader!.Beacon!.Slot) == storePeriod)
        {
            nextCommittee = Clone(best.NextSyncCommittee!);
        }

        LightClientHeader optimistic = target.Beacon.Slot > snapshot.OptimisticHeader.Beacon!.Slot
            ? CloneHeader(target) : snapshot.OptimisticHeader;
        return snapshot with
        {
            SyncHeader = target.Beacon.Slot > snapshot.SyncHeader.Beacon.Slot ? CloneHeader(target) : snapshot.SyncHeader,
            OptimisticHeader = optimistic,
            CurrentCommittee = currentCommittee,
            NextCommittee = nextCommittee,
            BestUpdate = null,
            PreviousMaxParticipants = targetPeriod == storePeriod + 1 ? snapshot.CurrentMaxParticipants : snapshot.PreviousMaxParticipants,
            CurrentMaxParticipants = targetPeriod == storePeriod + 1 ? 0 : snapshot.CurrentMaxParticipants,
        };
    }

    private int ProcessCore(LightClientHeader? attested, LightClientHeader? finalized, Hash256[]? finalityBranch,
        SyncCommittee? next, Hash256[]? nextBranch, SyncAggregate? aggregate, ulong signatureSlot, ulong currentSlot,
        bool restoreCandidate = false)
    {
        ValidateSupportedSlot(currentSlot);
        ValidateSupportedSlot(signatureSlot);
        ValidateHeader(attested);
        Snapshot snapshot = _snapshot;
        bool hasFinality = HasNonzeroBranch(finalityBranch);
        bool hasNextCommittee = HasNonzeroBranch(nextBranch);
        ulong attestedSlot = attested!.Beacon!.Slot;
        ulong finalizedSlot = hasFinality ? finalized?.Beacon?.Slot ?? 0 : 0;
        Require(signatureSlot > attestedSlot && attestedSlot >= finalizedSlot, "Invalid light-client update slot ordering.");
        ulong storePeriod = PeriodAtSlot(snapshot.SyncHeader.Beacon!.Slot);
        ulong signaturePeriod = PeriodAtSlot(signatureSlot);
        ulong attestedPeriod = PeriodAtSlot(attestedSlot);
        Require(signaturePeriod <= PeriodAtSlot(currentSlot) ||
            signaturePeriod == storePeriod || signaturePeriod == storePeriod + 1 && snapshot.NextCommittee is not null ||
            signatureSlot > currentSlot && signatureSlot - currentSlot == 1,
            "Update signature period is implausibly ahead of the local clock.");
        if (signaturePeriod < storePeriod) throw new IrrelevantLightClientUpdateException();
        RequireLocal(signaturePeriod == storePeriod || signaturePeriod == storePeriod + 1 && snapshot.NextCommittee is not null,
            "Update skips a known sync committee period.");
        if (attestedSlot <= snapshot.SyncHeader.Beacon.Slot &&
            !(hasNextCommittee && snapshot.NextCommittee is null && attestedPeriod == storePeriod))
            throw new IrrelevantLightClientUpdateException();

        int finalityIndex = HeaderFork(attested!).FinalizedRootGindex;
        int nextIndex = HeaderFork(attested).NextSyncCommitteeGindex;
        Require(finalityBranch is null || finalityBranch.Length == System.Numerics.BitOperations.Log2((uint)finalityIndex),
            "Invalid finality branch length.");
        if (hasFinality)
        {
            Hash256 finalizedRoot;
            if (IsEmptyHeader(finalized))
            {
                // The state holds a zero root as its finalized checkpoint until the first epoch is finalized.
                finalizedRoot = Hash256.Zero;
            }
            else
            {
                ValidateHeader(finalized);
                finalizedRoot = SszRoots.HashTreeRoot(finalized!.Beacon!);
            }
            Require(VerifyBranch(finalizedRoot, finalityBranch, finalityIndex,
                attested.Beacon.StateRoot!), "Invalid finality proof.");
        }
        else Require(finalized is null || IsEmptyHeader(finalized), "Unproved finalized header is present.");

        Require(nextBranch is null || nextBranch.Length == System.Numerics.BitOperations.Log2((uint)nextIndex),
            "Invalid next committee branch length.");
        if (hasNextCommittee)
        {
            ValidateCommittee(next);
            Require(VerifyBranch(SszRoots.HashTreeRoot(next!), nextBranch, nextIndex, attested.Beacon.StateRoot!),
                "Invalid next sync committee proof.");
            if (attestedPeriod == storePeriod && snapshot.NextCommittee is not null)
                Require(SszRoots.HashTreeRoot(next!) == SszRoots.HashTreeRoot(snapshot.NextCommittee),
                    "Next committee conflicts with the authenticated committee.");
        }
        else Require(next is null || IsEmptyCommittee(next), "Committee is present without a proof.");

        SyncCommittee signingCommittee = signaturePeriod == storePeriod ? snapshot.CurrentCommittee : snapshot.NextCommittee!;
        int participants = VerifySignature(signingCommittee, aggregate, signatureSlot, attested.Beacon);
        if (currentSlot < signatureSlot && signatureSlot - currentSlot == 1 && attestedSlot == currentSlot)
            throw new LightClientFutureSlotException(signatureSlot);
        if (currentSlot < signatureSlot)
            throw new LightClientFutureUpdateException();
        LightClientUpdate candidate = new()
        {
            AttestedHeader = attested,
            FinalizedHeader = finalized,
            FinalityBranch = finalityBranch,
            NextSyncCommittee = next,
            NextSyncCommitteeBranch = nextBranch,
            SyncAggregate = aggregate,
            SignatureSlot = signatureSlot,
        };
        if (restoreCandidate)
        {
            Require(participants <= snapshot.CurrentMaxParticipants, "Saved recovery candidate exceeds authenticated participation history.");
            Volatile.Write(ref _snapshot, snapshot with { BestUpdate = CloneUpdate(candidate) });
            return participants;
        }

        int currentMax = Math.Max(snapshot.CurrentMaxParticipants, participants);
        int safetyThreshold = Math.Max(snapshot.PreviousMaxParticipants, currentMax) / 2;
        LightClientHeader optimistic = participants > safetyThreshold && attestedSlot > snapshot.OptimisticHeader.Beacon!.Slot
            ? CloneHeader(attested) : snapshot.OptimisticHeader;
        bool supermajorityFinality = participants * 3 >= Presets.SyncCommitteeSize * 2 && hasFinality;
        ulong finalizedPeriod = PeriodAtSlot(finalizedSlot);
        bool advancesSync = supermajorityFinality &&
            (finalizedSlot > snapshot.SyncHeader.Beacon.Slot ||
             snapshot.NextCommittee is null && hasNextCommittee && finalizedPeriod == attestedPeriod);
        if (!advancesSync)
        {
            // Forced progress can leave the exposed finalized head behind the sync committee state.
            LightClientHeader finalizedHeader = supermajorityFinality && finalizedSlot > snapshot.Header.Beacon!.Slot
                ? CloneHeader(finalized!) : snapshot.Header;
            Volatile.Write(ref _snapshot, snapshot with
            {
                Header = finalizedHeader,
                OptimisticHeader = optimistic.Beacon!.Slot < finalizedHeader.Beacon!.Slot ? finalizedHeader : optimistic,
                BestUpdate = snapshot.BestUpdate is null || Better(candidate, snapshot.BestUpdate)
                    ? CloneUpdate(candidate) : snapshot.BestUpdate,
                CurrentMaxParticipants = currentMax,
            });
            return participants;
        }

        SyncCommittee currentCommittee = snapshot.CurrentCommittee;
        SyncCommittee? nextCommittee = snapshot.NextCommittee;
        if (finalizedPeriod == storePeriod + 1)
        {
            currentCommittee = nextCommittee!;
            nextCommittee = hasNextCommittee && attestedPeriod == finalizedPeriod ? Clone(next!) : null;
        }
        else if (nextCommittee is null && hasNextCommittee && attestedPeriod == storePeriod)
            nextCommittee = Clone(next!);

        LightClientHeader header = finalizedSlot > snapshot.Header.Beacon!.Slot ? CloneHeader(finalized!) : snapshot.Header;
        LightClientHeader syncHeader = header.Beacon!.Slot > snapshot.SyncHeader.Beacon!.Slot ? header : snapshot.SyncHeader;
        Volatile.Write(ref _snapshot, snapshot with
        {
            Header = header,
            SyncHeader = syncHeader,
            OptimisticHeader = optimistic.Beacon!.Slot < header.Beacon!.Slot ? header : optimistic,
            CurrentCommittee = currentCommittee,
            NextCommittee = nextCommittee,
            BestUpdate = null,
            PreviousMaxParticipants = finalizedPeriod == storePeriod + 1 ? currentMax : snapshot.PreviousMaxParticipants,
            CurrentMaxParticipants = finalizedPeriod == storePeriod + 1 ? 0 : currentMax,
        });
        return participants;
    }

    private ulong PeriodAtSlot(ulong slot) => _spec.GetEpoch(slot) / Presets.EpochsPerSyncCommitteePeriod;

    private void ValidateSupportedSlot(ulong slot) => RequireLocal(
        _spec.GetEpoch(slot) >= _spec.ElectraForkEpoch,
        "Only Electra and later light client data is supported.");

    /// <summary>The fork whose state layout a header's format implies.</summary>
    private static BeaconFork HeaderFork(LightClientHeader header) => header.IsGloas ? BeaconFork.Gloas : BeaconFork.Electra;

    private void ValidateHeader(LightClientHeader? header)
    {
        Require(header?.Beacon is { ParentRoot: not null, StateRoot: not null, BodyRoot: not null }, "Missing beacon header fields.");
        ValidateSupportedSlot(header!.Beacon!.Slot);
        bool gloasSlot = _spec.IsGloasSlot(header.Beacon.Slot);
        Require(header.IsGloas || !gloasSlot, "Light-client header format does not match its fork.");
        if (header.IsGloas)
        {
            Require(header.Execution is null && header.ExecutionBlockHash is not null,
                "Missing or malformed Gloas execution block hash.");
            int index = _spec.GetFork(header.Beacon.Slot).ExecutionBlockHashGindex;
            Require(VerifyNormalizedBranch(header.ExecutionBlockHash!, header.ExecutionBranch, index, header.Beacon.BodyRoot!),
                "Invalid Gloas execution block hash proof.");
            return;
        }
        Require(header.Execution is
        {
            ParentHash: not null, FeeRecipient: not null, StateRoot: not null, ReceiptsRoot: not null,
            LogsBloom: not null, PrevRandao: not null, ExtraData: { Length: <= 32 }, BlockHash: not null,
            TransactionsRoot: not null, WithdrawalsRoot: not null,
        }, "Missing or malformed execution header fields.");
        Require(VerifyBranch(SszRoots.HashTreeRoot(header.Execution!), header.ExecutionBranch, 25, header.Beacon.BodyRoot!), "Invalid execution header proof.");
    }

    private static void ValidateCommittee(SyncCommittee? committee) =>
        Require(committee?.Pubkeys?.Length == Presets.SyncCommitteeSize, "Invalid sync committee size.");

    private static bool IsEmptyCommittee(SyncCommittee committee)
    {
        if (committee.Pubkeys?.Length != Presets.SyncCommitteeSize || committee.AggregatePubkey != default)
            return false;
        foreach (BlsPublicKey key in committee.Pubkeys)
            if (key != default) return false;
        return true;
    }

    private static bool IsEmptyHeader(LightClientHeader? header) => header?.Beacon is
    { Slot: 0, ProposerIndex: 0, ParentRoot: { } parent, StateRoot: { } state, BodyRoot: { } body } &&
        parent == Hash256.Zero && state == Hash256.Zero && body == Hash256.Zero &&
        (header.Execution is null || SszRoots.HashTreeRoot(header.Execution) == SszRoots.HashTreeRoot(new ExecutionPayloadHeader { ExtraData = [] })) &&
        (header.ExecutionBlockHash is null || header.ExecutionBlockHash == Hash256.Zero) &&
        !HasNonzeroBranch(header.ExecutionBranch);

    private static bool HasNonzeroBranch(Hash256[]? branch)
    {
        if (branch is null) return false;
        foreach (Hash256 hash in branch)
            if (hash is null || hash != Hash256.Zero) return true;
        return false;
    }

    private int VerifySignature(SyncCommittee committee, SyncAggregate? aggregate, ulong signatureSlot, BeaconBlockHeader attested)
    {
        ValidateCommittee(committee);
        Require(aggregate?.SyncCommitteeBits?.Length == Presets.SyncCommitteeSize, "Invalid sync committee bitfield.");
        int participants = 0;
        for (int i = 0; i < Presets.SyncCommitteeSize; i++)
            if (aggregate!.SyncCommitteeBits![i]) participants++;
        Require(participants > 0, "Update has no sync committee participants.");
        PreparedCommittee prepared = PrepareCommittee(committee);
        Bls.P1 publicKey = new(stackalloc long[Bls.P1.Sz]);
        for (int i = 0; i < Presets.SyncCommitteeSize; i++)
        {
            if (!aggregate!.SyncCommitteeBits![i]) continue;
            publicKey.Add(prepared.Get(i));
        }
        Require(!publicKey.ToAffine().IsInf(), "Aggregate public key is infinity.");
        byte[] version = _spec.VersionForEpoch(_spec.GetEpoch(signatureSlot - 1));
        Hash256 domain = Domains.ComputeDomain(DomainType.SyncCommittee, version, _spec.GenesisValidatorsRoot);
        Hash256 signingRoot = Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(attested), domain);
        Require(BlsSigner.Verify(publicKey.ToAffine(), aggregate!.SyncCommitteeSignature.Bytes, signingRoot.Bytes), "Invalid sync committee signature.");
        return participants;
    }

    private PreparedCommittee PrepareCommittee(SyncCommittee committee)
    {
        if (!ReferenceEquals(_currentCommitteeKeys?.Committee, _snapshot.CurrentCommittee))
            _currentCommitteeKeys = ReferenceEquals(_nextCommitteeKeys?.Committee, _snapshot.CurrentCommittee) ? _nextCommitteeKeys : null;
        if (!ReferenceEquals(_nextCommitteeKeys?.Committee, _snapshot.NextCommittee))
            _nextCommitteeKeys = null;
        ref PreparedCommittee? prepared = ref ReferenceEquals(committee, _snapshot.CurrentCommittee)
            ? ref _currentCommitteeKeys : ref _nextCommitteeKeys;
        return prepared ??= new PreparedCommittee(committee);
    }

    private bool Better(LightClientUpdate candidate, LightClientUpdate previous)
    {
        int candidateParticipants = CountParticipants(candidate.SyncAggregate!);
        int previousParticipants = CountParticipants(previous.SyncAggregate!);
        bool candidateSupermajority = candidateParticipants * 3 >= Presets.SyncCommitteeSize * 2;
        bool previousSupermajority = previousParticipants * 3 >= Presets.SyncCommitteeSize * 2;
        if (candidateSupermajority != previousSupermajority) return candidateSupermajority;
        if (!candidateSupermajority && candidateParticipants != previousParticipants)
            return candidateParticipants > previousParticipants;
        bool candidateCommittee = HasNonzeroBranch(candidate.NextSyncCommitteeBranch) &&
            PeriodAtSlot(candidate.AttestedHeader!.Beacon!.Slot) == PeriodAtSlot(candidate.SignatureSlot);
        bool previousCommittee = HasNonzeroBranch(previous.NextSyncCommitteeBranch) &&
            PeriodAtSlot(previous.AttestedHeader!.Beacon!.Slot) == PeriodAtSlot(previous.SignatureSlot);
        if (candidateCommittee != previousCommittee) return candidateCommittee;
        bool candidateFinality = HasNonzeroBranch(candidate.FinalityBranch);
        bool previousFinality = HasNonzeroBranch(previous.FinalityBranch);
        if (candidateFinality != previousFinality) return candidateFinality;
        if (candidateFinality)
        {
            bool candidateCommitteeFinality = PeriodAtSlot(candidate.FinalizedHeader!.Beacon!.Slot) ==
                PeriodAtSlot(candidate.AttestedHeader!.Beacon!.Slot);
            bool previousCommitteeFinality = PeriodAtSlot(previous.FinalizedHeader!.Beacon!.Slot) ==
                PeriodAtSlot(previous.AttestedHeader!.Beacon!.Slot);
            if (candidateCommitteeFinality != previousCommitteeFinality) return candidateCommitteeFinality;
        }
        if (candidateParticipants != previousParticipants) return candidateParticipants > previousParticipants;
        ulong candidateSlot = candidate.AttestedHeader!.Beacon!.Slot;
        ulong previousSlot = previous.AttestedHeader!.Beacon!.Slot;
        return candidateSlot != previousSlot ? candidateSlot < previousSlot : candidate.SignatureSlot < previous.SignatureSlot;
    }

    private static int CountParticipants(SyncAggregate aggregate)
    {
        int count = 0;
        for (int i = 0; i < Presets.SyncCommitteeSize; i++)
            if (aggregate.SyncCommitteeBits![i]) count++;
        return count;
    }

    private static LightClientHeader CloneHeader(LightClientHeader header)
    {
        if (!header.IsGloas)
        {
            LightClientHeader copy = Clone(header);
            copy.ExecutionBlockHash = copy.Execution?.BlockHash;
            return copy;
        }
        GloasLightClientHeader value = new()
        {
            Beacon = header.Beacon,
            ExecutionBlockHash = header.ExecutionBlockHash,
            ExecutionBranch = header.ExecutionBranch,
        };
        GloasLightClientHeader.Decode(GloasLightClientHeader.Encode(value), out GloasLightClientHeader copyGloas);
        return new()
        {
            Beacon = copyGloas.Beacon,
            ExecutionBlockHash = copyGloas.ExecutionBlockHash,
            ExecutionBranch = copyGloas.ExecutionBranch,
            IsGloas = true,
        };
    }

    private static LightClientUpdate CloneUpdate(LightClientUpdate update) => new()
    {
        AttestedHeader = CloneHeader(update.AttestedHeader!),
        FinalizedHeader = update.FinalizedHeader is null ? null : CloneHeader(update.FinalizedHeader),
        FinalityBranch = CloneBranch(update.FinalityBranch),
        NextSyncCommittee = update.NextSyncCommittee is null ? null : Clone(update.NextSyncCommittee),
        NextSyncCommitteeBranch = CloneBranch(update.NextSyncCommitteeBranch),
        SyncAggregate = Clone(update.SyncAggregate!),
        SignatureSlot = update.SignatureSlot,
    };

    private static Hash256[]? CloneBranch(Hash256[]? branch)
    {
        if (branch is null) return null;
        Hash256[] copy = new Hash256[branch.Length];
        for (int i = 0; i < branch.Length; i++)
            copy[i] = branch[i] is null ? null! : new Hash256(branch[i].Bytes);
        return copy;
    }

    internal static bool VerifyBranch(Hash256 leaf, Hash256[]? branch, int generalizedIndex, Hash256 root)
    {
        int depth = System.Numerics.BitOperations.Log2((uint)generalizedIndex);
        if (branch?.Length != depth) return false;
        Span<byte> pair = stackalloc byte[64];
        Span<byte> value = stackalloc byte[32];
        leaf.Bytes.CopyTo(value);
        for (int i = 0; i < depth; i++)
        {
            if (branch[i] is null) return false;
            bool right = (generalizedIndex & 1) != 0;
            value.CopyTo(pair.Slice(right ? 32 : 0, 32));
            branch[i].Bytes.CopyTo(pair.Slice(right ? 0 : 32, 32));
            ThreadSha256.HashData(pair, value);
            generalizedIndex >>= 1;
        }
        return value.SequenceEqual(root.Bytes);
    }

    private static bool VerifyNormalizedBranch(Hash256 leaf, Hash256[]? branch, int generalizedIndex, Hash256 root)
    {
        if (branch?.Length != 11) return false;
        int extra = branch.Length - System.Numerics.BitOperations.Log2((uint)generalizedIndex);
        for (int i = 0; i < extra; i++)
            if (branch[i] != Hash256.Zero) return false;
        return VerifyBranch(leaf, branch[extra..], generalizedIndex, root);
    }

    private static T Clone<T>(T value) where T : class, ISszCodec<T>
    {
        T.Decode(T.Encode(value), out T clone);
        return clone;
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException(message);
    }

    private static void RequireLocal(bool valid, string message)
    {
        if (!valid) throw new LightClientLocalStateException(message);
    }
}
