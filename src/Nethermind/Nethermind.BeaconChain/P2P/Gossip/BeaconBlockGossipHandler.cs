// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>Checks the blocks of the <c>beacon_block</c> topic and queues those that pass for import.</summary>
/// <param name="store">Where a block's parent is read from.</param>
/// <param name="status">Where the finalized checkpoint is read from.</param>
/// <param name="headers">
/// Checks a Fulu block's header against the published fork-choice snapshot, lookahead and key cache, so the block is accepted, and forwarded,
/// before its data and execution payload are.
/// </param>
public sealed class BeaconBlockGossipHandler(BeaconChainSpec spec, SlotClock slotClock, ILogManager logManager, BeaconChainStore store, IBeaconChainStatusSource status,
    ColumnGossipRouter headers,
    // Lazy because the import pipeline is built from this handler.
    Lazy<IGossipBeaconBlockQueue> importQueue) : ISeenProposals
{
    private const int SeenProposalCacheSize = 1024;

    /// <summary>The most held, uncached parent blocks decoded per slot for the parent-slot check.</summary>
    private const int ParentSlotReadsPerSlot = 16;

    // Written by the import worker once a block's proposer signature verifies; read on the network thread.
    private readonly LruKeyCache<(ulong Slot, ulong Proposer)> _seenProposals = new(SeenProposalCacheSize, "beacon gossip proposals");

    // The (slot, proposer) of each Fulu block accepted on its header, ahead of the import that marks _seenProposals.
    private readonly LruKeyCache<(ulong Slot, ulong Proposer)> _acceptedProposals = new(SeenProposalCacheSize, "beacon gossip accepted proposals");

    private readonly StoredBlockSlots _storedBlockSlots = new(store, slotClock, logManager.GetClassLogger<BeaconBlockGossipHandler>(), "beacon gossip block parent slots");
    private readonly PerSlotBudget _parentSlotReads = new(ParentSlotReadsPerSlot);

    private ulong FinalizedStartSlot => BeaconStateAccessors.ComputeStartSlotAtEpoch(status.CurrentStatus.FinalizedEpoch);

    /// <inheritdoc/>
    public bool IsProposalSeen(ulong slot, ulong proposerIndex) => _seenProposals.Get((slot, proposerIndex));

    /// <inheritdoc/>
    public void MarkProposalSeen(ulong slot, ulong proposerIndex) => _seenProposals.Set((slot, proposerIndex));

    /// <summary>Decodes a block as the SSZ shape of its topic's fork.</summary>
    public static ForkedSignedBeaconBlock Decode(byte[] payload, bool gloasTopic)
    {
        if (gloasTopic)
        {
            SignedBeaconBlockGloas.Decode(payload, out SignedBeaconBlockGloas gloas);
            return new ForkedSignedBeaconBlock.OfGloas(gloas);
        }

        SignedBeaconBlock.Decode(payload, out SignedBeaconBlock fulu);
        return new ForkedSignedBeaconBlock.OfFulu(fulu);
    }

    /// <summary>Runs every <c>beacon_block</c> check that needs no beacon state.</summary>
    /// <remarks>ethereum/consensus-specs fulu and gloas/p2p-interface.md: parent IGNOREs precede field REJECTs.</remarks>
    /// <returns><c>null</c> when the block passes and its import gives the verdict.</returns>
    public Verdict? Validate(ForkedSignedBeaconBlock block, bool gloasTopic)
    {
        ulong slot = block.Slot;
        if (IsProposalSeen(slot, block.ProposerIndex) || _acceptedProposals.Get((slot, block.ProposerIndex)))
        {
            return Verdict.Ignore(GossipDropReason.Duplicate);
        }

        Verdict? timing = Verdict.CheckNotFromFuture(slotClock, slot);
        if (timing is { DeferToSlot: null })
        {
            return timing;
        }

        if (slot <= FinalizedStartSlot)
        {
            return Verdict.Ignore(GossipDropReason.BeforeFinalized);
        }

        if (spec.IsGloasSlot(slot) != gloasTopic)
        {
            return Verdict.Ignore(GossipDropReason.InvalidField);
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
                return Verdict.Ignore(GossipDropReason.InvalidField);

            return timing is null && block is ForkedSignedBeaconBlock.OfFulu { Block: { Message: { } uncheckedMessage } uncheckedSigned }
                ? CheckHeader(uncheckedMessage, uncheckedSigned.Signature)
                : timing;
        }

        if (parentHeld && _storedBlockSlots.TryRead(block.ParentRoot, _parentSlotReads, out ulong parentSlot) && slot <= parentSlot)
        {
            return Invalid(GossipDropReason.NotAboveParentSlot);
        }

        ulong blobCount;
        if (gloasBody is not null)
        {
            ExecutionPayloadBid bid = gloasBody.SignedExecutionPayloadBid!.Message!;
            if (bid.ParentBlockRoot != block.ParentRoot)
            {
                return parentHeld ? Invalid(GossipDropReason.InvalidField) : Verdict.Ignore(GossipDropReason.InvalidField);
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
        Verdict Invalid(GossipDropReason reason) => timing is null ? Verdict.Reject(reason) : Verdict.Ignore(reason);
    }

    // phase0 p2p-interface.md beacon_block parent, slot, finalized-ancestor, signature and proposer rules: a block passing them is accepted before
    // its data and payload, which the topic does not require; one that cannot be checked yet is ignored, so no verdict waits on it.
    private Verdict CheckHeader(BeaconBlock message, BlsSignature signature)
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
                    ? Verdict.Settle(MessageValidity.Accepted, () => _acceptedProposals.Delete(proposal))
                    : Verdict.Ignore(GossipDropReason.Duplicate);
            case ColumnGossipRouter.BlockHeaderCheck.NotAboveParentSlot:
                return Verdict.Reject(GossipDropReason.NotAboveParentSlot);
            case ColumnGossipRouter.BlockHeaderCheck.NotFinalizedDescendant:
                return Verdict.Reject(GossipDropReason.NotFinalizedDescendant);
            case ColumnGossipRouter.BlockHeaderCheck.UnexpectedProposer:
                return Verdict.Reject(GossipDropReason.UnexpectedProposer);
            case ColumnGossipRouter.BlockHeaderCheck.InvalidSignature:
                return Verdict.Reject(GossipDropReason.InvalidProposerSignature);
            case ColumnGossipRouter.BlockHeaderCheck.InvalidTimestamp:
                return Verdict.Reject(GossipDropReason.InvalidField);
            case ColumnGossipRouter.BlockHeaderCheck.ExcessiveCommitments:
                return Verdict.Reject(GossipDropReason.LimitExceeded);
            default:
                return Verdict.Settle(MessageValidity.Ignored);
        }
    }

    /// <summary>Queues a block that passed for import, or throttles it when the queue is full: no penalty, and a later copy is checked again.</summary>
    public void Queue(ForkedSignedBeaconBlock block, GossipVerdict verdict)
    {
        if (!importQueue.Value.TryQueueBlock(block, verdict))
        {
            verdict.Complete(MessageValidity.Throttled);
        }
    }
}
