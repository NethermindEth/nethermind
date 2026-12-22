// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Logging;
using Nethermind.Network.Libp2p;

namespace Nethermind.BeaconChain.P2P.Gossip;

/// <summary>
/// Decodes and checks <c>execution_payload</c> messages: every rule except the envelope signature, which needs the block's state.
/// An envelope passing them, or naming a block not held yet, is raised for the import pipeline to verify, which gives its verdict.
/// </summary>
/// <param name="store">Where an envelope's block and bid are read from.</param>
/// <param name="failedBlocks">Roots known to have failed block validation.</param>
public sealed class ExecutionPayloadEnvelopeGossipHandler(BeaconChainSpec spec, SlotClock slotClock, ILogManager logManager, BeaconChainStore store,
    FailedBlockRoots failedBlocks, GossipSeen seen, GossipRules rules, Lazy<IGossipConsumer> consumer) : IGossipMessageHandler<SignedExecutionPayloadEnvelope>
{
    private const int EnvelopeBlockCacheSize = 1024;

    /// <summary>The most stored blocks decoded per slot for envelopes whose block is not cached and not canonical at a recent slot.</summary>
    /// <remarks>
    /// A REJECT costs only the delivering peer's gossip score, which a new peer id escapes, so it cannot bound decode work. An envelope
    /// naming the canonical block at its own slot, for the current or previous slot, is decoded outside the budget: that is the honest
    /// case, and the block is then cached. A root the store does not hold costs a key lookup, not a decode.
    /// </remarks>
    internal const int StoreDecodesPerSlot = 16;

    /// <summary>The spec <c>MIN_TRANSACTION_GAS</c>: a lower bound on a transaction's gas, which bounds a payload's transaction count by its gas limit.</summary>
    internal const ulong MinTransactionGas = 4096;

    /// <summary>The most held ancestors read when searching for the closest full one; past it the bid's gas limit bounds the payload.</summary>
    /// <remarks>Two epochs of consecutive empty payloads; the bid's gas limit only loosens the bound, as the engine still checks the gas limit transition.</remarks>
    internal const int MaxFullAncestorReads = 64;

    private readonly ILogger _logger = logManager.GetClassLogger<ExecutionPayloadEnvelopeGossipHandler>();
    private readonly PerSlotBudget _envelopeBlockDecodes = new(StoreDecodesPerSlot);

    // A held block never changes, so its bid is decoded once, not once per envelope; a root not held is never cached, as it may arrive a moment later.
    private readonly LruCache<Hash256, EnvelopeBlock> _envelopeBlocks = new(EnvelopeBlockCacheSize, "beacon gossip envelope blocks");

    /// <inheritdoc/>
    public int MaxSize => Eth2MessageId.MaxGossipSize;

    /// <inheritdoc/>
    public SignedExecutionPayloadEnvelope Decode(ReadOnlySpan<byte> payload, string topic) => GossipRules.Decode<SignedExecutionPayloadEnvelope>(payload);

    /// <inheritdoc/>
    public GossipCheck? Check(SignedExecutionPayloadEnvelope envelope, PeerId? source) => ValidateEnvelope(envelope);

    /// <inheritdoc/>
    public bool Handle(SignedExecutionPayloadEnvelope envelope, GossipVerdict verdict) => consumer.Value.TryQueueExecutionPayloadEnvelope(envelope, verdict);

    // validate_execution_payload_envelope_gossip (gloas/p2p-interface.md). verify_execution_requests_limits MAY run at
    // deserialization, so it rejects first. Known invalid blocks reject; other unheld roots MAY be queued until retrieved.
    private GossipCheck? ValidateEnvelope(SignedExecutionPayloadEnvelope envelope)
    {
        ExecutionPayloadEnvelope message = envelope.Message!;
        ExecutionRequestsGloas requests = message.ExecutionRequests ?? new ExecutionRequestsGloas();
        try
        {
            GloasBlockProcessing.VerifyExecutionRequestsLimits(requests);
        }
        catch (BeaconStateException)
        {
            return GossipCheck.Reject(GossipDropReason.LimitExceeded);
        }

        Hash256 blockRoot = message.BeaconBlockRoot!;
        if (seen.IsEnvelopeSeen(blockRoot, message.BuilderIndex))
        {
            return GossipCheck.Ignore(GossipDropReason.Duplicate);
        }

        ExecutionPayloadGloas payload = message.Payload!;
        if (failedBlocks.Contains(blockRoot))
        {
            return GossipCheck.Reject(GossipDropReason.InvalidField);
        }

        switch (ReadEnvelopeBlock(blockRoot, payload.SlotNumber, out EnvelopeBlock? block))
        {
            // [IGNORE] the block is unseen (MAY queue): the envelope still imports, but is never accepted as its block rules did not run. A pre-Gloas
            // payload slot is dropped instead; a held Gloas block reaches the slot-match REJECT.
            case EnvelopeBlockLookup.NotHeld:
                return spec.IsGloasSlot(payload.SlotNumber)
                    && payload.SlotNumber >= slotClock.CurrentSlot && payload.SlotNumber - slotClock.CurrentSlot <= 1
                    ? GossipCheck.Settle(MessageValidity.Ignored) with { UnseenBlock = true } : GossipCheck.Ignore(GossipDropReason.InvalidField);
            case EnvelopeBlockLookup.BudgetSpent:
                return GossipCheck.Ignore(GossipDropReason.StoreDecodeBudgetSpent);
        }

        if (!block!.IsGloas)
        {
            return GossipCheck.Ignore(GossipDropReason.InvalidField);
        }

        if (payload.SlotNumber < rules.FinalizedStartSlot)
        {
            return GossipCheck.Ignore(GossipDropReason.BeforeFinalized);
        }

        if (block.Slot != payload.SlotNumber
            || message.ParentBeaconBlockRoot != block.ParentRoot
            || message.BuilderIndex != block.BuilderIndex
            || payload.PrevRandao != block.PrevRandao
            || payload.GasLimit != block.GasLimit
            || payload.BlockHash != block.BlockHash
            || SszRoots.HashTreeRoot(requests) != block.ExecutionRequestsRoot)
        {
            return GossipCheck.Reject(GossipDropReason.InvalidField);
        }

        // [REJECT] the transaction count is within the bound implied by the parent payload's gas limit.
        if ((ulong)(payload.Transactions?.Length ?? 0) > block.MaxPayloadGasLimit / MinTransactionGas)
        {
            return GossipCheck.Reject(GossipDropReason.LimitExceeded);
        }

        if ((payload.Withdrawals?.Length ?? 0) > Presets.MaxWithdrawalsPerPayload)
        {
            return GossipCheck.Reject(GossipDropReason.LimitExceeded);
        }

        foreach (TransactionGloas transaction in payload.Transactions ?? [])
        {
            if (transaction.Bytes is not { Length: > 0 })
            {
                return GossipCheck.Reject(GossipDropReason.InvalidField);
            }
        }

        return null;
    }

    private EnvelopeBlockLookup ReadEnvelopeBlock(Hash256 blockRoot, ulong payloadSlot, out EnvelopeBlock? block)
    {
        if (_envelopeBlocks.TryGet(blockRoot, out block))
        {
            return EnvelopeBlockLookup.Found;
        }

        if (!store.HasBlock(blockRoot))
        {
            return EnvelopeBlockLookup.NotHeld;
        }

        if (!IsCanonicalAtRecentSlot(blockRoot, payloadSlot) && !_envelopeBlockDecodes.TryTake(slotClock.CurrentSlot))
        {
            return EnvelopeBlockLookup.BudgetSpent;
        }

        // A corrupt record reads as a held non-Gloas block; any other store fault is a node failure and surfaces through Handle as a REJECT.
        try
        {
            if (!store.TryGetStoredBlock(blockRoot, out StoredBlock stored))
            {
                return EnvelopeBlockLookup.NotHeld;
            }

            block = EnvelopeBlock.NotGloas;
            if (stored.IsGloas)
            {
                ExecutionPayloadBid.RefReader bid = stored.Bid;
                block = new EnvelopeBlock(true, stored.Slot, stored.ParentRoot, bid.BuilderIndex, bid.PrevRandao.ToHash256(), bid.GasLimit, bid.BlockHash.ToHash256(), bid.ExecutionRequestsRoot.ToHash256(),
                    MaxPayloadGasLimit(stored));
            }
        }
        catch (Exception e) when (e is BeaconStateException or InvalidDataException)
        {
            if (_logger.IsWarn) _logger.Warn($"Unreadable stored block {blockRoot} named by an execution payload envelope: {e.Message}");
            block = EnvelopeBlock.NotGloas;
        }

        _envelopeBlocks.Set(blockRoot, block);
        return EnvelopeBlockLookup.Found;
    }

    /// <summary>
    /// <c>get_max_payload_gas_limit</c> (gloas/p2p-interface.md): the highest gas limit the EIP-1559 transition allows above the payload of the
    /// closest full held ancestor, or the bid's gas limit when none is found.
    /// </summary>
    /// <remarks>
    /// A block builds on its parent's payload when its bid's parent block hash is the parent bid's block hash (<c>is_parent_node_full</c>), and a
    /// payload's gas limit is its bid's. A pre-Gloas or unreadable ancestor ends the search, as does <see cref="MaxFullAncestorReads"/>; all fall back
    /// to the bid, so an ancestor's corrupt record does not make the block itself unreadable.
    /// </remarks>
    private ulong MaxPayloadGasLimit(in StoredBlock block)
    {
        ExecutionPayloadBid.RefReader bid = block.Bid;
        ulong bidGasLimit = bid.GasLimit;
        Hash256 parentBlockHash = bid.ParentBlockHash.ToHash256();
        Hash256 parentRoot = block.ParentRoot;
        try
        {
            for (int read = 0; read < MaxFullAncestorReads && store.HasBlock(parentRoot); read++)
            {
                if (!store.TryGetStoredBlock(parentRoot, out StoredBlock parent) || !parent.IsGloas)
                {
                    break;
                }

                ExecutionPayloadBid.RefReader parentBid = parent.Bid;
                if (parentBid.BlockHash == parentBlockHash)
                {
                    ulong parentGasLimit = parentBid.GasLimit;
                    return parentGasLimit + Math.Max(parentGasLimit / 1024, 1) - 1;
                }

                parentBlockHash = parentBid.ParentBlockHash.ToHash256();
                parentRoot = parent.ParentRoot;
            }
        }
        catch (Exception e) when (e is BeaconStateException or InvalidDataException)
        {
            if (_logger.IsWarn) _logger.Warn($"Unreadable stored ancestor {parentRoot} of a block named by an execution payload envelope, bounding its payload by the bid's gas limit: {e.Message}");
        }

        return bidGasLimit;
    }

    // Only exempts a decode from the budget: the decoded block is still checked against the envelope.
    private bool IsCanonicalAtRecentSlot(Hash256 blockRoot, ulong payloadSlot)
    {
        ulong currentSlot = slotClock.CurrentSlot;
        return (payloadSlot == currentSlot || payloadSlot + 1 == currentSlot)
            && store.TryGetCanonicalRoot(payloadSlot, out Hash256? canonical)
            && canonical == blockRoot;
    }

    private enum EnvelopeBlockLookup
    {
        Found,
        NotHeld,
        BudgetSpent,
    }

    /// <summary>The parent root and bid fields of a held block that an envelope is checked against; <see cref="IsGloas"/> is false for a held block with no readable bid.</summary>
    /// <param name="MaxPayloadGasLimit">The <c>get_max_payload_gas_limit</c> of the block, which bounds its payload's transaction count.</param>
    private sealed record EnvelopeBlock(bool IsGloas, ulong Slot, Hash256? ParentRoot, ulong BuilderIndex, Hash256? PrevRandao, ulong GasLimit, Hash256? BlockHash, Hash256? ExecutionRequestsRoot,
        ulong MaxPayloadGasLimit)
    {
        public static readonly EnvelopeBlock NotGloas = new(false, 0, null, 0, null, 0, null, null, 0);
    }
}
