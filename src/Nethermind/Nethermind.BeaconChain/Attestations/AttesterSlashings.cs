// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Attributes;
using Nethermind.Core.Caching;
using Nethermind.Core.Collections;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;
using Nethermind.Serialization.Ssz;

namespace Nethermind.BeaconChain.Attestations;

/// <summary>Joins the <c>attester_slashing</c> topic of every fork, checks its gossip rules and has fork choice apply the slashings that pass them.</summary>
/// <remarks>
/// The spec IGNOREs a slashing only once each of its intersecting indices was in a slashing that passed every check, its signatures included,
/// so an index is marked seen only when fork choice accepts a slashing: a forged one would otherwise suppress the real slashing of the same validators.
/// </remarks>
public sealed class AttesterSlashings
{
    private const int SeenSlashedIndexCacheSize = 8192;

    private static readonly StringLabel GossipAttesterSlashingRejected = new("gossip_attester_slashing");

    private readonly IBeaconSyncOrchestrator _orchestrator;
    private readonly PubkeyCache _pubkeys;
    private readonly ILogger _logger;

    // Written on the worker; read on the network thread. An evicted index only makes a later slashing consumed again.
    private readonly LruKeyCache<ulong> _seenSlashedIndices = new(SeenSlashedIndexCacheSize, "beacon gossip slashed indices");

    public AttesterSlashings(IGossipRouter gossip, IBeaconSyncOrchestrator orchestrator, PubkeyCache pubkeys, ILogManager logManager)
    {
        _orchestrator = orchestrator;
        _pubkeys = pubkeys;
        _logger = logManager.GetClassLogger<AttesterSlashings>();
        gossip.AddTopic(GossipTopics.AttesterSlashing, BeaconFork.Fulu, new FuluHandler(this));
        gossip.AddTopic(GossipTopics.AttesterSlashing, BeaconFork.Gloas, new GloasHandler(this));
    }

    /// <summary>Records the indices in both <paramref name="indices1"/> and <paramref name="indices2"/> as slashed by an accepted slashing.</summary>
    public void MarkSeen(ulong[] indices1, ulong[] indices2)
    {
        HashSet<ulong> second = [.. indices2];
        foreach (ulong index in indices1)
        {
            if (second.Contains(index)) _seenSlashedIndices.Set(index);
        }
    }

    /// <param name="intersects">Whether the two sets share any index, seen or not.</param>
    private bool HasUnseenIndex(ulong[] indices1, ulong[] indices2, out bool intersects)
    {
        HashSet<ulong> second = [.. indices2];
        intersects = false;
        foreach (ulong index in indices1)
        {
            if (second.Contains(index))
            {
                intersects = true;
                if (!_seenSlashedIndices.Get(index))
                    return true;
            }
        }

        return false;
    }

    // phase0 attester_slashing: IGNORE unless an intersecting index is not in the seen set, then REJECT non-slashable data.
    private GossipTopicResult Check(IndexedVote vote1, IndexedVote vote2, bool gloas, Action<IForkChoiceState> apply)
    {
        if (!HasUnseenIndex(vote1.AttestingIndices, vote2.AttestingIndices, out bool intersects))
        {
            return GossipTopicResult.Drop(MessageValidity.Ignored, intersects ? GossipDropReason.Duplicate : GossipDropReason.InvalidField);
        }

        if (!BeaconStateAccessors.IsSlashableAttestationData(vote1.Data, vote2.Data) || !HasValidIndices(vote1.AttestingIndices, gloas) || !HasValidIndices(vote2.AttestingIndices, gloas))
        {
            return GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidField);
        }

        return GossipTopicResult.Defer(verdict =>
        {
            // A full queue refuses the slashing for local load: no penalty, and a later copy is checked again.
            if (!_orchestrator.QueueWork(state => verdict.Settle(Process(state, vote1, vote2, apply))))
            {
                verdict.Complete(MessageValidity.Throttled);
            }
        });
    }

    /// <summary>Runs the gossip rules that need the head state, then has fork choice apply the slashing.</summary>
    /// <returns>True when accepted, false for a gossip rejection, or null when the check could not decide or must ignore.</returns>
    private bool? Process(IForkChoiceState state, IndexedVote vote1, IndexedVote vote2, Action<IForkChoiceState> apply)
    {
        // Another slashing of the same validators may have been accepted while this one was queued.
        if (!HasUnseenIndex(vote1.AttestingIndices, vote2.AttestingIndices, out _)) return null;

        try
        {
            ForkedBeaconState head = state.GetHeldHeadState();
            ReadOnlySpan<Validator> validators = head switch
            {
                ForkedBeaconState.OfFulu fulu => fulu.State.ReadOnlyValidators,
                ForkedBeaconState.OfGloas gloas => gloas.State.ReadOnlyValidators,
                _ => throw new NotSupportedException("Unsupported head state"),
            };

            // ethereum/consensus-specs p2p-interface.md: "[REJECT] At least one validator in the intersection is slashable".
            if (!HasSlashableValidator(validators, BeaconStateAccessors.ComputeEpochAtSlot(head.Slot), vote1.AttestingIndices, vote2.AttestingIndices))
                return Refuse(false, "it has no slashable validator");
            if (!_pubkeys.HasKeys(vote1.AttestingIndices, validators.Length) || !_pubkeys.HasKeys(vote2.AttestingIndices, validators.Length))
                return Refuse(null, "the validator public key cache is incomplete");
            // ethereum/consensus-specs electra/p2p-interface.md: "[REJECT] The first indexed attestation has valid properties", and the second.
            if (!vote1.IsValid(head, _pubkeys, verifySignature: true, deferral: null) || !vote2.IsValid(head, _pubkeys, verifySignature: true, deferral: null))
                return Refuse(false, "an attestation is invalid");

            // Fork choice replays blocks to regenerate a justified state that is not held, which gossip must not cause.
            state.GetHeldJustifiedState();
            apply(state);
        }
        catch (Exception e)
        {
            return Refuse(null, e.Message);
        }

        MarkSeen(vote1.AttestingIndices, vote2.AttestingIndices);
        return true;
    }

    private bool? Refuse(bool? accepted, string reason)
    {
        Metrics.BeaconChainForkChoiceRejections.Increment(GossipAttesterSlashingRejected);
        if (_logger.IsTrace) _logger.Trace($"Refused gossip attester slashing: {reason}");
        return accepted;
    }

    private static bool HasSlashableValidator(ReadOnlySpan<Validator> validators, ulong epoch, ulong[] indices1, ulong[] indices2)
    {
        HashSet<ulong> second = [.. indices2];
        foreach (ulong index in indices1)
        {
            if (index < (ulong)validators.Length && second.Contains(index) && validators[(int)index].IsSlashableValidator(epoch)) return true;
        }

        return false;
    }

    // is_valid_indexed_attestation index rules needing no state: sorted and unique, and in Gloas (EIP-7688) within the committee bound.
    private static bool HasValidIndices(ulong[] indices, bool gloas)
    {
        if (gloas && indices.Length > Presets.MaxValidatorsPerCommittee * Presets.MaxCommitteesPerSlot)
        {
            return false;
        }

        for (int i = 1; i < indices.Length; i++)
        {
            if (indices[i] <= indices[i - 1])
            {
                return false;
            }
        }

        return true;
    }

    private bool TryDecode<T>(ReadOnlySpan<byte> payload, [NotNullWhen(true)] out T? slashing) where T : class, ISszCodec<T>
    {
        try
        {
            T.Decode(payload, out slashing);
            return true;
        }
        catch (Exception e)
        {
            if (_logger.IsTrace) _logger.Trace($"Malformed attester slashing: {e.Message}");
            slashing = null;
            return false;
        }
    }

    private sealed class FuluHandler(AttesterSlashings slashings) : IGossipTopicHandler
    {
        public int MaxMessageSize => Eth2MessageId.MaxGossipSize;

        public GossipTopicResult Handle(ReadOnlySpan<byte> payload) => slashings.TryDecode(payload, out AttesterSlashing? slashing)
            ? slashings.Check(new IndexedVote(slashing.Attestation1!), new IndexedVote(slashing.Attestation2!), gloas: false, state => state.OnAttesterSlashing(slashing, verifySignatures: true))
            : GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidSsz);
    }

    private sealed class GloasHandler(AttesterSlashings slashings) : IGossipTopicHandler
    {
        // gloas/p2p-interface.md type-specific SSZ bound: the Gloas lists are progressive, so the type itself carries none.
        public int MaxMessageSize => 2097616;

        public GossipTopicResult Handle(ReadOnlySpan<byte> payload) => slashings.TryDecode(payload, out AttesterSlashingGloas? slashing)
            ? slashings.Check(new IndexedVote(slashing.Attestation1!), new IndexedVote(slashing.Attestation2!), gloas: true, state => state.OnAttesterSlashing(slashing, verifySignatures: true))
            : GossipTopicResult.Drop(MessageValidity.Rejected, GossipDropReason.InvalidSsz);
    }
}
