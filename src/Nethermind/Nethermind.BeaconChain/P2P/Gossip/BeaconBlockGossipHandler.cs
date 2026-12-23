// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Network.Libp2p;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Decodes and checks <c>beacon_block</c> messages, as the block type of the topic's fork.</summary>
/// <param name="store">Where a block's parent is read from.</param>
/// <param name="headers">
/// Checks a Fulu block's header against the published fork-choice snapshot, lookahead and key cache, so the block is accepted, and forwarded,
/// before its data and execution payload are.
/// </param>
public sealed class BeaconBlockGossipHandler(BeaconChainSpec spec, BeaconChainStore store, ColumnGossipRouter headers, GossipSeen seen, GossipRules rules,
    Lazy<IGossipConsumer> consumer)
    : IGossipMessageHandler<ForkedSignedBeaconBlock.OfFulu>, IGossipMessageHandler<ForkedSignedBeaconBlock.OfGloas>
{
    private const int SeenProposalCacheSize = 1024;

    /// <summary>The most held, uncached parent blocks decoded per slot for the parent-slot check.</summary>
    internal const int ParentSlotReadsPerSlot = 16;

    // The (slot, proposer) of each Fulu block accepted on its header, ahead of the import that marks it seen.
    private readonly LruKeyCache<(ulong Slot, ulong Proposer)> _acceptedProposals = new(SeenProposalCacheSize, "beacon gossip accepted proposals");
    private readonly PerSlotBudget _parentSlotReads = new(ParentSlotReadsPerSlot);

    int IGossipMessageHandler<ForkedSignedBeaconBlock.OfFulu>.MaxSize => Eth2MessageId.MaxGossipSize;

    int IGossipMessageHandler<ForkedSignedBeaconBlock.OfGloas>.MaxSize => Eth2MessageId.MaxGossipSize;

    ForkedSignedBeaconBlock.OfFulu IGossipMessageHandler<ForkedSignedBeaconBlock.OfFulu>.Decode(ReadOnlySpan<byte> payload, string topic) => new(GossipRules.Decode<SignedBeaconBlock>(payload));

    ForkedSignedBeaconBlock.OfGloas IGossipMessageHandler<ForkedSignedBeaconBlock.OfGloas>.Decode(ReadOnlySpan<byte> payload, string topic) => new(GossipRules.Decode<SignedBeaconBlockGloas>(payload));

    GossipCheck? IGossipMessageHandler<ForkedSignedBeaconBlock.OfFulu>.Check(ForkedSignedBeaconBlock.OfFulu block, PeerId? source) => ValidateBlock(block, gloasTopic: false);

    GossipCheck? IGossipMessageHandler<ForkedSignedBeaconBlock.OfGloas>.Check(ForkedSignedBeaconBlock.OfGloas block, PeerId? source) => ValidateBlock(block, gloasTopic: true);

    bool IGossipMessageHandler<ForkedSignedBeaconBlock.OfFulu>.Handle(ForkedSignedBeaconBlock.OfFulu block, GossipVerdict verdict) => consumer.Value.TryQueueBeaconBlock(block, verdict);

    bool IGossipMessageHandler<ForkedSignedBeaconBlock.OfGloas>.Handle(ForkedSignedBeaconBlock.OfGloas block, GossipVerdict verdict) => consumer.Value.TryQueueBeaconBlock(block, verdict);

    // ethereum/consensus-specs fulu and gloas/p2p-interface.md: parent IGNOREs precede field REJECTs.
    private GossipCheck? ValidateBlock(ForkedSignedBeaconBlock block, bool gloasTopic)
    {
        ulong slot = block.Slot;
        if (seen.IsProposalSeen(slot, block.ProposerIndex) || _acceptedProposals.Get((slot, block.ProposerIndex)))
        {
            return GossipCheck.Ignore(GossipDropReason.Duplicate);
        }

        GossipCheck? timing = rules.CheckNotFromFuture(slot);
        if (timing is { DeferToSlot: null })
        {
            return timing;
        }

        if (slot <= rules.FinalizedStartSlot)
        {
            return GossipCheck.Ignore(GossipDropReason.BeforeFinalized);
        }

        if (spec.IsGloasSlot(slot) != gloasTopic)
        {
            return GossipCheck.Ignore(GossipDropReason.InvalidField);
        }

        BeaconBlockBodyGloas? gloasBody = block is ForkedSignedBeaconBlock.OfGloas { Block.Message.Body: { } gloas } ? gloas : null;
        if (gloasBody is not null)
        {
            try
            {
                GloasBlockProcessing.VerifyBlockBodyOperationLimits(gloasBody);
                GloasBlockProcessing.VerifyExecutionRequestsLimits(gloasBody.ParentExecutionRequests ?? new ExecutionRequestsGloas());
            }
            catch (BeaconStateException)
            {
                return Invalid(GossipDropReason.LimitExceeded);
            }
        }

        bool parentHeld = store.HasBlock(block.ParentRoot);
        if (!headers.CanRejectBlockFields(block))
        {
            if (!parentHeld && gloasBody is not null && gloasBody.SignedExecutionPayloadBid!.Message!.ParentBlockRoot != block.ParentRoot)
                return GossipCheck.Ignore(GossipDropReason.InvalidField);

            return timing is null && block is ForkedSignedBeaconBlock.OfFulu { Block: { Message: { } uncheckedMessage } uncheckedSigned }
                ? CheckHeader(uncheckedMessage, uncheckedSigned.Signature)
                : timing;
        }

        // ethereum/consensus-specs gloas/p2p-interface.md (EIP-8560): "[REJECT] The block does not contain attester slashings".
        if (gloasBody?.AttesterSlashings is { Length: > 0 } && spec.AttesterSlashingsDisabledAt(slot))
        {
            return Invalid(GossipDropReason.AttesterSlashingsDisabled);
        }

        if (parentHeld && rules.TryReadBlockSlot(block.ParentRoot, _parentSlotReads, out ulong parentSlot) && slot <= parentSlot)
        {
            return Invalid(GossipDropReason.NotAboveParentSlot);
        }

        ulong blobCount;
        if (gloasBody is not null)
        {
            ExecutionPayloadBid bid = gloasBody.SignedExecutionPayloadBid!.Message!;
            if (bid.ParentBlockRoot != block.ParentRoot)
            {
                return parentHeld ? Invalid(GossipDropReason.InvalidField) : GossipCheck.Ignore(GossipDropReason.InvalidField);
            }

            blobCount = (ulong)(bid.BlobKzgCommitments?.Length ?? 0);
        }
        else
        {
            BeaconBlockBody body = ((ForkedSignedBeaconBlock.OfFulu)block).Block.Message!.Body!;
            if (body.ExecutionPayload!.Timestamp != (UInt128)spec.GenesisTime + (UInt128)slot * spec.SecondsPerSlot)
            {
                return Invalid(GossipDropReason.InvalidField);
            }

            blobCount = (ulong)(body.BlobKzgCommitments?.Length ?? 0);
        }

        if (blobCount > (spec.GetBlobParameters(spec.GetEpoch(slot))?.MaxBlobsPerBlock ?? spec.MaxBlobsPerBlockElectra))
        {
            return Invalid(GossipDropReason.LimitExceeded);
        }

        return timing is null && block is ForkedSignedBeaconBlock.OfFulu { Block: { Message: { } message } signed }
            ? CheckHeader(message, signed.Signature)
            : timing;

        // An early next-slot block has not yet passed the future-slot IGNORE ordered before every REJECT.
        GossipCheck Invalid(GossipDropReason reason) => timing is null ? GossipCheck.Reject(reason) : GossipCheck.Ignore(reason);
    }

    // phase0 p2p-interface.md beacon_block parent, slot, finalized-ancestor, signature and proposer rules: a block passing them is accepted before
    // its data and payload, which the topic does not require; one that cannot be checked yet is ignored, so no verdict waits on it.
    private GossipCheck CheckHeader(BeaconBlock message, BlsSignature signature)
    {
        BeaconBlockHeader header = new()
        {
            Slot = message.Slot,
            ProposerIndex = message.ProposerIndex,
            ParentRoot = message.ParentRoot,
            StateRoot = message.StateRoot,
            BodyRoot = SszRoots.HashTreeRoot(message.Body!),
        };
        switch (headers.CheckBlockHeader(header, SszRoots.HashTreeRoot(header), signature, message.Body!))
        {
            case ColumnGossipRouter.BlockHeaderCheck.Verified:
                // [IGNORE] the first block with a valid signature for its (slot, proposer_index); Set is false when a concurrent copy won.
                (ulong, ulong) proposal = (message.Slot, message.ProposerIndex);
                return _acceptedProposals.Set(proposal)
                    ? GossipCheck.Settle(MessageValidity.Accepted, () => _acceptedProposals.Delete(proposal))
                    : GossipCheck.Ignore(GossipDropReason.Duplicate);
            case ColumnGossipRouter.BlockHeaderCheck.NotAboveParentSlot:
                return GossipCheck.Reject(GossipDropReason.NotAboveParentSlot);
            case ColumnGossipRouter.BlockHeaderCheck.NotFinalizedDescendant:
                return GossipCheck.Reject(GossipDropReason.NotFinalizedDescendant);
            case ColumnGossipRouter.BlockHeaderCheck.UnexpectedProposer:
                return GossipCheck.Reject(GossipDropReason.UnexpectedProposer);
            case ColumnGossipRouter.BlockHeaderCheck.InvalidSignature:
                return GossipCheck.Reject(GossipDropReason.InvalidProposerSignature);
            case ColumnGossipRouter.BlockHeaderCheck.InvalidTimestamp:
                return GossipCheck.Reject(GossipDropReason.InvalidField);
            case ColumnGossipRouter.BlockHeaderCheck.ExcessiveCommitments:
                return GossipCheck.Reject(GossipDropReason.LimitExceeded);
            default:
                return GossipCheck.Settle(MessageValidity.Ignored);
        }
    }
}
