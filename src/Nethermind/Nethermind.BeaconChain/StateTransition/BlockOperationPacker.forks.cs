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
    /// <summary>The attestations the block includes, the state after running them in order on <paramref name="preState"/>, and the proposer's reward for them in Gwei.</summary>
    /// <remarks>
    /// The greedy pass skips signatures, so only the packed attestations are verified, on <paramref name="preState"/>: the pool verified
    /// them on the head's shuffling, which a reorg may have changed. The pass reruns on a fresh state without any that fail.
    /// </remarks>
    /// <param name="preState">The state the block's attestations are processed on.</param>
    /// <param name="candidates">The votes to choose from, the preferred first, each with the signatures to aggregate if it is included.</param>
    public static (ForkState Working, ForkAttestation[] Packed, ulong Rewards) PackAttestations(ForkState preState, EpochCache cache, PubkeyCache pubkeys,
        List<(Attestation Attestation, BlsSignature[] Signatures)> candidates, int proposerIndex)
    {
        HashSet<AttestationData> refused = [];
        while (true)
        {
            ForkState working = preState.Clone();
            using ArrayPoolList<ForkAttestation> packed = new(Presets.MaxAttestationsElectra);
            ulong rewards = 0;
            foreach ((Attestation candidate, BlsSignature[] signatures) in candidates)
            {
                if (packed.Count == Presets.MaxAttestationsElectra) break;
                if (refused.Contains(candidate.Data!)) continue;
#if GLOAS
                AttestationGloas attestation = AttestationGloas.From(candidate);
#else
                Attestation attestation = candidate;
#endif
                ulong balanceBefore = working.Balances![proposerIndex];
                try
                {
                    // Its checks all come before its writes, so a refused attestation leaves the state as it was.
#if GLOAS
                    GloasBlockProcessing.ProcessAttestation(working, attestation, working.LatestBlockHeader!.Slot, cache, pubkeys, verifySignature: false);
#else
                    BlockProcessing.ProcessAttestation(working, attestation, cache, pubkeys, verifySignature: false);
#endif
                }
                catch (BeaconStateException)
                {
                    continue;
                }

                // The proposer is rewarded for each participation flag the attestation sets, so no reward means it adds nothing.
                ulong reward = working.Balances[proposerIndex] - balanceBefore;
                if (reward == 0) continue;
                attestation.Signature = BlsSignature.Aggregate(signatures);
                packed.Add(attestation);
                rewards += reward;
            }

            int refusedBefore = refused.Count;
            foreach (ForkAttestation attestation in packed)
            {
                if (!HasValidSignature(preState, attestation, cache, pubkeys)) refused.Add(attestation.Data!);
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
}
