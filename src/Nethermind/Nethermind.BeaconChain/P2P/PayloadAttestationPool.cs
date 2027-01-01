// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Core.Crypto;

namespace Nethermind.BeaconChain.P2P;

/// <summary>The payload timeliness committee votes this node verified, kept for the block it proposes in the next slot to include.</summary>
/// <remarks>
/// <para>
/// A block includes only votes of the slot before it (gloas/beacon-chain.md <c>process_payload_attestation</c>), so votes older than that
/// are dropped. As in <see cref="BlockAttestationPool"/>, votes are added only while a validator is prepared to propose.
/// </para>
/// <para>Thread safety: every member may be called from any thread and concurrently.</para>
/// </remarks>
public sealed class PayloadAttestationPool(SlotClock slotClock, ProposerPreparations preparations)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(ulong Slot, ulong ValidatorIndex), PayloadAttestationMessage> _votes = [];

    /// <summary>Adds a verified vote; only the committee of its slot can cast one, which bounds the pool.</summary>
    public void Add(PayloadAttestationMessage vote)
    {
        if (preparations.IsEmpty) return;
        ulong currentSlot = slotClock.CurrentSlot;
        lock (_lock)
        {
            foreach ((ulong Slot, ulong ValidatorIndex) key in _votes.Keys)
            {
                if (key.Slot + 1 < currentSlot) _votes.Remove(key);
            }

            if (vote.Data!.Slot + 1 >= currentSlot) _votes[(vote.Data.Slot, vote.ValidatorIndex)] = vote;
        }
    }

    /// <summary>The votes held of <paramref name="slot"/> on the block <paramref name="blockRoot"/>.</summary>
    public List<PayloadAttestationMessage> GetVotes(ulong slot, Hash256 blockRoot)
    {
        List<PayloadAttestationMessage> votes = [];
        lock (_lock)
        {
            foreach (PayloadAttestationMessage vote in _votes.Values)
            {
                if (vote.Data!.Slot == slot && vote.Data.BeaconBlockRoot == blockRoot) votes.Add(vote);
            }
        }

        return votes;
    }
}
