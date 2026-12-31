// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Collections;

namespace Nethermind.BeaconChain.StateTransition;

/// <summary>Chooses the attestations of a block this node builds and values them and its sync aggregate for the proposer.</summary>
public static class BlockOperationPacker
{
    private static readonly Comparer<ulong> MostFirst = Comparer<ulong>.Create(static (first, second) => second.CompareTo(first));

    /// <summary>The attestations the block includes, the state after running them in order on <paramref name="preState"/>, and the proposer's reward for them in Gwei.</summary>
    /// <remarks>
    /// The rank of a candidate only falls as others set its flags, so one is ranked again when it leaves the queue and packed only while it
    /// still leads. The greedy pass skips signatures, so only the packed attestations are verified, on <paramref name="preState"/>: the pool
    /// verified them on the head's shuffling, which a reorg may have changed. The pass reruns on a fresh state without any that fail.
    /// </remarks>
    /// <param name="preState">The state the block's attestations are processed on.</param>
    /// <param name="votes">The votes to choose from, each with the signatures to aggregate if it is included.</param>
    public static (ForkState Working, ForkAttestation[] Packed, ulong Rewards) PackAttestations(ForkState preState, EpochCache cache, PubkeyCache pubkeys,
        List<(Attestation Attestation, BlsSignature[] Signatures)> votes, int proposerIndex)
    {
        List<Candidate> candidates = [];
        foreach ((Attestation attestation, BlsSignature[] signatures) in votes)
        {
            if (ToCandidate(preState, cache, attestation, signatures) is { } candidate) candidates.Add(candidate);
        }

        HashSet<ForkAttestation> refused = [];
        while (true)
        {
            ForkState working = preState.Clone();
            PriorityQueue<Candidate, ulong> byWeight = new(MostFirst);
            foreach (Candidate candidate in candidates)
            {
                if (!refused.Contains(candidate.Attestation)) byWeight.Enqueue(candidate, NewFlagWeight(working, candidate));
            }

            using ArrayPoolList<ForkAttestation> packed = new(Presets.MaxAttestationsElectra);
            ulong rewards = 0;
            while (packed.Count < Presets.MaxAttestationsElectra && byWeight.TryDequeue(out Candidate? best, out _))
            {
                // The proposer is rewarded for each participation flag the attestation sets, so no new flag means it adds nothing.
                ulong weight = NewFlagWeight(working, best);
                if (weight == 0) continue;
                if (byWeight.TryPeek(out _, out ulong next) && weight < next)
                {
                    byWeight.Enqueue(best, weight);
                    continue;
                }

                ulong balanceBefore = working.Balances![proposerIndex];
                try
                {
                    // Its checks all come before its writes, so a refused attestation leaves the state as it was.
#if GLOAS
                    GloasBlockProcessing.ProcessAttestation(working, best.Attestation, working.LatestBlockHeader!.Slot, cache, pubkeys, verifySignature: false);
#else
                    BlockProcessing.ProcessAttestation(working, best.Attestation, cache, pubkeys, verifySignature: false);
#endif
                }
                catch (BeaconStateException)
                {
                    continue;
                }

                best.Attestation.Signature = BlsSignature.Aggregate(best.Signatures);
                packed.Add(best.Attestation);
                rewards += working.Balances[proposerIndex] - balanceBefore;
            }

            int refusedBefore = refused.Count;
            foreach (ForkAttestation attestation in packed)
            {
                if (!HasValidSignature(preState, attestation, cache, pubkeys)) refused.Add(attestation);
            }

            if (refused.Count == refusedBefore) return (working, packed.AsSpan().ToArray(), rewards);
        }
    }

    /// <summary>Runs the block's sync aggregate on <paramref name="working"/> and gives the proposer's balance gain from it in Gwei, which counts its own participation when it is a member.</summary>
    /// <exception cref="BeaconStateException">The aggregate does not verify.</exception>
    public static ulong ProcessSyncAggregate(ForkState working, SyncAggregate aggregate, EpochCache cache, PubkeyCache pubkeys, int proposerIndex)
    {
        ulong balanceBefore = working.Balances![proposerIndex];
#if GLOAS
        GloasBlockProcessing.ProcessSyncAggregate(working, aggregate, cache, pubkeys, verifySignature: true);
#else
        BlockProcessing.ProcessSyncAggregate(working, aggregate, cache, pubkeys, verifySignature: true);
#endif
        ulong balanceAfter = working.Balances[proposerIndex];
        return balanceAfter > balanceBefore ? balanceAfter - balanceBefore : 0;
    }

    /// <returns>The candidate with its attesters and the participation flags it earns on <paramref name="state"/>, or <c>null</c> when <c>process_attestation</c> would refuse it for its committee or source.</returns>
    private static Candidate? ToCandidate(ForkState state, EpochCache cache, Attestation vote, BlsSignature[] signatures)
    {
        AttestationData data = vote.Data!;
#if GLOAS
        AttestationGloas attestation = AttestationGloas.From(vote);
#else
        Attestation attestation = vote;
#endif
        try
        {
            CommitteeCache committees = cache.GetCommitteeCache(state, data.Target!.Epoch);
#if GLOAS
            byte flags = GloasBlockProcessing.GetAttestationParticipationFlagIndices(state, data, state.Slot - data.Slot, state.LatestBlockHeader!.Slot);
#else
            byte flags = BlockProcessing.GetAttestationParticipationFlagIndices(state, data, state.Slot - data.Slot);
#endif
            return new Candidate(attestation, signatures, state.GetAttestingIndices(attestation, committees), flags);
        }
        catch (BeaconStateException)
        {
            return null;
        }
    }

    /// <summary>
    /// The participation flags <paramref name="candidate"/> sets that <paramref name="state"/> does not have yet, each weighed by its flag weight
    /// and its attester's effective balance increments, to which <c>process_attestation</c> makes the proposer's reward proportional.
    /// </summary>
    private static ulong NewFlagWeight(ForkState state, Candidate candidate)
    {
        byte[] participation = candidate.Attestation.Data!.Target!.Epoch == state.GetCurrentEpoch() ? state.CurrentEpochParticipation! : state.PreviousEpochParticipation!;
        ulong weight = 0;
        foreach (ulong index in candidate.AttestingIndices)
        {
            int newFlags = candidate.Flags & ~participation[index];
            if (newFlags == 0) continue;
            ulong increments = state.ReadOnlyValidators[(int)index].EffectiveBalance / Presets.EffectiveBalanceIncrement;
            for (int flagIndex = 0; flagIndex < Presets.ParticipationFlagWeights.Length; flagIndex++)
            {
                if ((newFlags & (1 << flagIndex)) != 0) weight += increments * Presets.ParticipationFlagWeights[flagIndex];
            }
        }

        return weight;
    }

    private static bool HasValidSignature(ForkState state, ForkAttestation attestation, EpochCache cache, PubkeyCache pubkeys)
    {
        CommitteeCache committees = cache.GetCommitteeCache(state, attestation.Data!.Target!.Epoch);
        ForkIndexedAttestation indexed = new() { AttestingIndices = state.GetAttestingIndices(attestation, committees), Data = attestation.Data, Signature = attestation.Signature };
#if GLOAS
        return GloasBlockProcessing.IsValidIndexedAttestation(state, indexed, pubkeys, verifySignature: true);
#else
        return BlockProcessing.IsValidIndexedAttestation(state, indexed, pubkeys, verifySignature: true);
#endif
    }

    /// <param name="Flags">The participation flags the attestation earns, as <c>get_attestation_participation_flag_indices</c> gives them.</param>
    private sealed record Candidate(ForkAttestation Attestation, BlsSignature[] Signatures, ulong[] AttestingIndices, byte Flags);
}
