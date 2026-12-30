// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;

namespace Nethermind.BeaconChain.Test.ValidatorApi;

/// <summary>The chain the validator API tests run against: a Fulu head a few slots into its epoch, and helpers to build and sign on it.</summary>
public static class ValidatorApiChain
{
    public const int ValidatorCount = 64;
    public const long AttestationTimeMs = 4000;
    public static readonly ulong HeadEpoch = BeaconChainSpec.Mainnet.FuluForkEpoch + 10;
    public static readonly ulong EpochStart = BeaconStateAccessors.ComputeStartSlotAtEpoch(HeadEpoch);
    public static readonly ulong HeadSlot = EpochStart + 2;
    public static readonly ulong SyncPeriod = HeadEpoch / Presets.EpochsPerSyncCommitteePeriod;
    public static readonly CheckpointRef Finalized = new(HeadEpoch - 2, Keccak.Compute("finalized"));
    public static readonly Hash256 ParentRoot = Keccak.Compute("last block of the previous epoch");
    public static readonly Hash256 BoundaryRoot = Keccak.Compute("first block of the head epoch");
    public static readonly Hash256 HeadRoot = Keccak.Compute("head");
    public static readonly Hash256 SiblingRoot = Keccak.Compute("sibling of the boundary block");
    public static readonly Hash256 OrphanRoot = Keccak.Compute("block off the finalized chain");
    public static readonly Hash256 OptimisticRoot = Keccak.Compute("block whose payload is not verified yet");
    /// <summary>A block at the last slot before the epoch preceding the head epoch, off the head's chain, so the head epoch's shuffling differs on its chain.</summary>
    public static readonly Hash256 OtherShufflingRoot = Keccak.Compute("block of another shuffling");

    public static readonly ForkChoiceSnapshotNode[] Nodes =
    [
        Node(BeaconStateAccessors.ComputeStartSlotAtEpoch(Finalized.Epoch), Finalized.Root, null),
        Node(EpochStart - 1, ParentRoot, Finalized.Root),
        Node(EpochStart, BoundaryRoot, ParentRoot),
        Node(EpochStart, SiblingRoot, ParentRoot),
        Node(HeadSlot, HeadRoot, BoundaryRoot),
        Node(EpochStart - 5, OrphanRoot, null),
        Node(EpochStart - Presets.SlotsPerEpoch - 1, OtherShufflingRoot, Finalized.Root),
        Node(HeadSlot, OptimisticRoot, BoundaryRoot) with { ExecutionStatus = ExecutionStatus.Optimistic },
    ];

    public static Task<MessageValidity> Deliver(ValidatorNode node, ulong subnet, SingleAttestation attestation) =>
        Deliver(node, GossipTopics.BeaconAttestationTopicNames[subnet], SingleAttestation.Encode(attestation));

    public static async Task<MessageValidity> Deliver(ValidatorNode node, string topicName, byte[] message)
    {
        TaskCompletionSource<MessageValidity> given = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GossipVerdict verdict = new(given.TrySetResult, null);
        MessageValidity checkedNow = node.Gossip.Handle(topicName, gloasTopic: node.Spec.GloasForkEpoch <= HeadEpoch, Snappy.CompressToArray(message), verdict);
        if (!verdict.IsHandedOff) verdict.Complete(checkedNow);
        return await given.Task;
    }

    /// <summary>The post-state of a head block at <paramref name="slot"/>, on a chain with <see cref="ParentRoot"/> just before the head epoch and <see cref="BoundaryRoot"/> at its first slot.</summary>
    public static BeaconStateFulu HeadState(ulong slot)
    {
        BeaconStateFulu state = GloasTestFixtures.CreateFuluState(ValidatorCount);
        Validator[] validators = state.Validators!;
        GloasTestFixtures.InstallValidatorKeys(validators, ValidatorCount);
        state.Slot = slot;
        state.GenesisValidatorsRoot = BeaconChainSpec.Mainnet.GenesisValidatorsRoot;
        for (ulong past = slot - Presets.SlotsPerHistoricalRoot; past < slot; past++)
            state.BlockRoots![(int)(past % Presets.SlotsPerHistoricalRoot)] = BlockRootAt(past);
        state.ProposerLookahead = [.. Enumerable.Range(0, (int)Presets.ProposerLookaheadSlots).Select(static slotOffset => (ulong)(ValidatorCount - 1 - slotOffset))];
        state.CurrentJustifiedCheckpoint = new Checkpoint { Epoch = Finalized.Epoch, Root = Finalized.Root };
        state.CurrentSyncCommittee = Committee(validators, static position => position % 3);
        state.NextSyncCommittee = Committee(validators, static position => 3 + position % 2);
        return state;
    }

    /// <summary>A sync committee whose position <c>p</c> is held by <c>validators[member(p)]</c>.</summary>
    public static SyncCommittee Committee(Validator[] validators, Func<int, int> member) => new()
    {
        Pubkeys = [.. Enumerable.Range(0, Presets.SyncCommitteeSize).Select(position => validators[member(position)].Pubkey)],
        AggregatePubkey = GloasTestFixtures.Pubkey(0x60),
    };

    public static Hash256 BlockRootAt(ulong slot) => slot >= EpochStart ? BoundaryRoot : slot == EpochStart - 1 ? ParentRoot : Keccak.Compute(slot.ToString());

    /// <summary>beacon-APIs: <c>get_block_root_at_slot(state, compute_start_slot_at_epoch(epoch - 1) - 1)</c>.</summary>
    public static Hash256 DependentRoot(ulong epoch) => BlockRootAt(BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch - 1) - 1);

    public static HeadSnapshot Head(BeaconStateFulu state, Hash256 root, bool executionInSync) =>
        new(new StatusMessageV2 { ForkDigest = [], HeadRoot = root, HeadSlot = state.Slot, FinalizedRoot = Finalized.Root, FinalizedEpoch = Finalized.Epoch }, null, Finalized.Root, executionInSync)
        {
            State = new ForkedBeaconState.OfFulu(state),
            ForkChoice = new ForkChoiceSnapshot(Finalized, Finalized, Hash256.Zero, Nodes),
        };

    /// <param name="gloas">Whether the head's post-state is <paramref name="state"/> upgraded to Gloas.</param>
    public static HeadSnapshot Head(BeaconStateFulu state, Hash256 root, bool executionInSync, bool gloas)
    {
        HeadSnapshot head = Head(state, root, executionInSync);
        return gloas ? head with { State = new ForkedBeaconState.OfGloas(GloasForkTransition.UpgradeToGloas(state, BeaconChainSpec.Mainnet)) } : head;
    }

    /// <summary>A Gloas head at <see cref="HeadSlot"/> on <paramref name="state"/>, whose fork-choice node <paramref name="arrange"/> gives its payload's status.</summary>
    /// <param name="full">Whether <c>get_head</c> resolved the head FULL.</param>
    public static HeadSnapshot GloasHead(BeaconStateFulu state, bool full, Func<ForkChoiceSnapshotNode, ForkChoiceSnapshotNode> arrange) =>
        Head(state, HeadRoot, executionInSync: true, gloas: true) with
        {
            FullHeadRoot = full ? HeadRoot : null,
            ForkChoice = new ForkChoiceSnapshot(Finalized, Finalized, Hash256.Zero, [.. Nodes.Select(node => node.Root == HeadRoot ? arrange(node) : node)]),
        };

    public static ForkChoiceSnapshotNode Node(ulong slot, Hash256 root, Hash256? parent) => new(slot, root, parent, 0, 0, 0, ExecutionStatus.Valid, Keccak.Zero);

    public static BlsSignature Sign(BeaconStateFulu state, int validatorIndex, AttestationData data) =>
        GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(validatorIndex),
            Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(data), state.GetDomain(DomainType.BeaconAttester, data.Target!.Epoch)));

    /// <summary>Signs under the fork <paramref name="spec"/> schedules at the target epoch, whatever fork the head state is of.</summary>
    public static BlsSignature Sign(BeaconChainSpec spec, int validatorIndex, AttestationData data) =>
        GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(validatorIndex),
            Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(data), Domains.ComputeDomain(DomainType.BeaconAttester, spec.VersionForEpoch(data.Target!.Epoch), spec.GenesisValidatorsRoot)));

    public static async Task<BeaconNodeApiError?> Refusal(Func<Task> call)
    {
        try
        {
            await call();
            return null;
        }
        catch (BeaconNodeApiException e)
        {
            return e.Error;
        }
    }
}
