// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Concurrent;
using System.Threading.Channels;
using CkzgLib;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Merge.Plugin.Data;
using Snappier;

namespace Nethermind.BeaconChain.ValidatorApi.ProposerDuties;

/// <summary>Serves <see cref="IProposerApi"/> from the head the import worker last published (<see cref="ValidatorApiHead"/>).</summary>
/// <remarks>
/// A block is built on the import worker by <see cref="BeaconBlockProducer"/>, as only the worker holds the head's state and drives the execution
/// layer. A published block is checked as gossip on the calling thread, published with its data column sidecars, and queued to the worker
/// for import.
/// </remarks>
public sealed class ProposerApi(
    BeaconChainSpec spec,
    SlotClock slotClock,
    BeaconSyncOrchestrator orchestrator,
    IGossipSeen gossipSeen,
    SingleAttestationValidator attestationValidator,
    AttestationPool attestationPool,
    ProposerPreparations proposerPreparations,
    BlockAttestationPool blockAttestationPool,
    PubkeyCache pubkeys,
    ValidatorApiHead apiHead) : IProposerApi
{
    private static readonly ulong[] AllColumns = CreateAllColumns();
    // The blocks published without some of their data column sidecars, by root, until they are finalized.
    private readonly ConcurrentDictionary<Hash256, PartialPublication> _partialPublications = new();

    /// <inheritdoc/>
    public ValueTask<DutiesResult<ProposerDuty>> GetProposerDuties(ulong epoch, CancellationToken cancellationToken)
    {
        apiHead.RequireDutyEpoch(epoch);
        (HeadSnapshot head, BeaconStateFulu state) = apiHead.RequireHeadState();
        // EIP-7917: proposer_lookahead holds the proposers of the state's current and next epochs.
        ulong headEpoch = state.GetCurrentEpoch();
        if (epoch > headEpoch + 1) throw ValidatorApiHead.NotReady($"The head at epoch {headEpoch} is too far behind to know the proposers of epoch {epoch}.");
        if (epoch < headEpoch) throw ValidatorApiHead.InvalidRequest($"The proposer lookahead of the head at epoch {headEpoch} no longer holds epoch {epoch}.");

        ReadOnlySpan<Validator> validators = state.ReadOnlyValidators;
        ReadOnlySpan<ulong> proposers = state.ProposerLookahead.AsSpan((int)((epoch - headEpoch) * Presets.SlotsPerEpoch), (int)Presets.SlotsPerEpoch);
        ulong startSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(epoch);
        ProposerDuty[] duties = new ProposerDuty[proposers.Length];
        for (int i = 0; i < duties.Length; i++)
        {
            duties[i] = new ProposerDuty(validators[(int)proposers[i]].Pubkey, proposers[i], startSlot + (ulong)i);
        }

        return new(new DutiesResult<ProposerDuty>(ValidatorApiHead.DependentRoot(head, state, epoch), !head.ExecutionInSync, duties));
    }

    /// <inheritdoc/>
    /// <remarks>A preparation holds through the current epoch and the <see cref="ProposerPreparations.RetainedEpochs"/> after it.</remarks>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> when the node would hold more than <see cref="ProposerPreparations.MaxPreparations"/> validators;
    /// then nothing is prepared.
    /// </exception>
    public ValueTask PrepareBeaconProposers(IReadOnlyList<ProposerPreparation> preparations, CancellationToken cancellationToken) =>
        proposerPreparations.TryPrepare(preparations) ? default : throw ValidatorApiHead.InvalidRequest($"The node holds the fee recipients of at most {ProposerPreparations.MaxPreparations} validators.");

    /// <inheritdoc/>
    /// <remarks>
    /// The aggregates the <see cref="AttestationPool"/> holds join the <see cref="BlockAttestationPool"/> here, off the import worker, which then
    /// builds the block with <see cref="BeaconBlockProducer"/>; the call waits for it at most a third of a slot.
    /// </remarks>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> for a slot other than the current one or not after the head, a randao reveal that is not the
    /// proposer's or a proposer with no fee recipient prepared; <see cref="BeaconNodeApiError.NotReady"/> also when the worker is too busy, the
    /// execution layer builds no usable payload or the block fails its own state transition.
    /// </exception>
    public async ValueTask<ProducedBlock> ProduceBlock(ulong slot, BlsSignature randaoReveal, Hash256 graffiti, CancellationToken cancellationToken)
    {
        apiHead.RefuseGloas(spec.GetEpoch(slot));
        (_, ulong latestSlot) = attestationValidator.CurrentSlots();
        if (slot < slotClock.CurrentSlot || slot > latestSlot) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is not the current slot {slotClock.CurrentSlot}.");
        HeadSnapshot head = apiHead.RequireHeadState().Head;
        SyncingStatus status = apiHead.Status(head);
        if (status.IsSyncing || status.IsOptimistic) throw ValidatorApiHead.NotReady(status.IsSyncing ? $"The node is syncing: its head is {status.SyncDistance} slots behind." : "The head's execution payload is not yet verified.");
        if (slot <= status.HeadSlot) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is not after the head at slot {status.HeadSlot}.");

        foreach (Attestation aggregate in attestationPool.GetAggregates()) blockAttestationPool.Add(aggregate);
        TaskCompletionSource<ProducedBlock> produced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!orchestrator.TryQueueBlockProduction(slot, randaoReveal, graffiti, produced))
            throw ValidatorApiHead.NotReady("The import worker is too busy to build a block.");
        // A third of a slot, past which attesters have voted without the block.
        TimeSpan productionTimeout = TimeSpan.FromMilliseconds(spec.SecondsPerSlot * 1000 * GloasTiming.AttestationDueBps / Presets.BasisPoints);
        try
        {
            return await produced.Task.WaitAsync(productionTimeout, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw ValidatorApiHead.NotReady($"The node did not build the block of slot {slot} in time.");
        }
        finally
        {
            // Abandons the item a timeout or cancellation leaves queued, so the worker skips it.
            produced.TrySetCanceled(CancellationToken.None);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// <para>
    /// beacon-APIs <c>broadcast_validation</c> <c>gossip</c>: before anything is published, the block passes the fulu/p2p-interface.md
    /// <c>beacon_block</c> checks the node can make against the head snapshot (<see cref="CheckGossipBlock"/>), and its blobs and cell proofs must
    /// match its commitments, from which every data column sidecar is computed (fulu/validator.md <c>get_data_column_sidecars_from_block</c>).
    /// </para>
    /// <para>
    /// The block and its sidecars are then published, and the block is queued to the import worker as one from gossip, with the sidecars of the
    /// columns the node samples. The call returns once the worker has imported it or refused it; a refused block was still published.
    /// </para>
    /// <para>
    /// The sidecars that failed to publish are kept under the block's root until it is finalized. Publishing the same block again, with the
    /// signature, blobs and cell proofs it was first published with, skips its checks, which would refuse it as already seen, and publishes
    /// only those sidecars.
    /// </para>
    /// </remarks>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.InvalidRequest"/> as the interface says; <see cref="BeaconNodeApiError.NotReady"/> before gossip has started,
    /// or when publishing the block failed; <see cref="BeaconNodeApiError.ColumnsUnpublished"/> when publishing a data column sidecar failed.
    /// </exception>
    public async ValueTask<bool> PublishBlock(SignedBlockContents contents, CancellationToken cancellationToken)
    {
        SignedBeaconBlock signed = contents.SignedBlock;
        if (signed.Message is not { Body.ExecutionPayload: not null } block) throw ValidatorApiHead.InvalidRequest("The block has no body or no execution payload.");
        apiHead.RefuseGloas(spec.GetEpoch(block.Slot));
        (HeadSnapshot head, BeaconStateFulu state) = apiHead.RequireHeadState();
        if (!orchestrator.GossipStarted) throw ValidatorApiHead.NotReady("Gossip has not started yet; the node is still catching up.");
        ForkDigest digest = ForkDigest.Compute(spec, spec.GetEpoch(block.Slot));
        Hash256 root = SszRoots.HashTreeRoot(block);
        ForgetFinalizedPublications(head);
        if (_partialPublications.TryGetValue(root, out PartialPublication? partial))
        {
            if (signed.Signature != partial.Signature || DataColumns(signed, contents) is null)
                throw ValidatorApiHead.InvalidRequest("The block's signature, blobs or cell proofs are not those it was first published with.");
            // A concurrent retry that took the entry first publishes the columns; this one is refused below as already seen.
            if (_partialPublications.TryRemove(root, out partial))
                return await AnswerPublicationAsync(root, partial, PublishColumns(digest, partial.Unpublished), cancellationToken);
        }

        if (CheckGossipBlock(head, state, signed) is { } refusal) throw ValidatorApiHead.InvalidRequest(refusal);
        DataColumnSidecar[] columns = DataColumns(signed, contents) ?? throw ValidatorApiHead.InvalidRequest("The blobs or their cell proofs do not match the block's KZG commitments.");

        string? failure = apiHead.Publish(GossipTopics.Topic(digest, GossipTopics.BeaconBlock), Snappy.CompressToArray(SignedBeaconBlock.Encode(signed)), "block");
        if (failure is not null) throw ValidatorApiHead.NotReady(failure);
        gossipSeen.MarkProposalSeen(block.Slot, block.ProposerIndex);
        // Published before the import is queued, which can wait for room, so peers get the columns with the block.
        (DataColumnSidecar[] Columns, string Failure)? unpublished = PublishColumns(digest, columns);
        PartialPublication publication = new(block.Slot, signed.Signature, [], new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
        // Started before the import waits for room, so a retry meanwhile finds the columns that were not published.
        ValueTask<bool> answer = AnswerPublicationAsync(root, publication, unpublished, cancellationToken);
        try
        {
            // The block is on the network and marked seen, so its import must not depend on the caller.
            await orchestrator.QueueLocalBlockAsync(signed, root, columns, publication.Integrated, CancellationToken.None);
        }
        catch (ChannelClosedException)
        {
            publication.Integrated.TrySetException(ValidatorApiHead.NotReady("The block was published, but the node stopped before importing it."));
        }

        return await answer;
    }

    /// <summary>Publishes <paramref name="columns"/>.</summary>
    /// <returns>The columns that were not published, with the first failure, or <c>null</c> when all were.</returns>
    private (DataColumnSidecar[] Columns, string Failure)? PublishColumns(ForkDigest digest, DataColumnSidecar[] columns)
    {
        List<DataColumnSidecar> unpublished = [];
        string? failure = null;
        foreach (DataColumnSidecar column in columns)
        {
            string topic = GossipTopics.Topic(digest, GossipTopics.DataColumnSidecarTopicName(CustodyGroups.ComputeSubnetForDataColumnSidecar(column.Index)));
            if (apiHead.Publish(topic, Snappy.CompressToArray(DataColumnSidecar.Encode(column)), "data column sidecar") is not { } columnFailure) continue;
            unpublished.Add(column);
            failure ??= columnFailure;
        }

        return failure is null ? null : ([.. unpublished], failure);
    }

    /// <summary>Waits for the import of the block <paramref name="root"/>, once all its data column sidecars are published.</summary>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.ColumnsUnpublished"/> when some were not; they are kept, for a retry of the block to publish them.
    /// </exception>
    private async ValueTask<bool> AnswerPublicationAsync(Hash256 root, PartialPublication publication, (DataColumnSidecar[] Columns, string Failure)? unpublished, CancellationToken cancellationToken)
    {
        if (unpublished is { } missing)
        {
            _partialPublications[root] = publication with { Unpublished = missing.Columns };
            throw new BeaconNodeApiException(BeaconNodeApiError.ColumnsUnpublished, $"The block was published, but not {missing.Columns.Length} of its data column sidecars: {missing.Failure}");
        }

        return await publication.Integrated.Task.WaitAsync(cancellationToken);
    }

    private void ForgetFinalizedPublications(HeadSnapshot head)
    {
        ulong finalizedSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(head.Status.FinalizedEpoch);
        foreach ((Hash256 root, PartialPublication publication) in _partialPublications)
        {
            if (publication.Slot <= finalizedSlot) _partialPublications.TryRemove(root, out _);
        }
    }

    /// <summary>The fulu/p2p-interface.md <c>beacon_block</c> checks of <paramref name="signed"/> the node can make against the head snapshot.</summary>
    /// <remarks>The expected proposer is checked only for a block on the head, whose state holds the lookahead of the block's slot.</remarks>
    /// <returns>Why the block must not be published, or <c>null</c>.</returns>
    private string? CheckGossipBlock(HeadSnapshot head, BeaconStateFulu state, SignedBeaconBlock signed)
    {
        BeaconBlock block = signed.Message!;
        (_, ulong latestSlot) = attestationValidator.CurrentSlots();
        if (block.Slot > latestSlot) return $"Slot {block.Slot} is in the future.";
        ulong finalizedSlot = BeaconStateAccessors.ComputeStartSlotAtEpoch(head.Status.FinalizedEpoch);
        if (block.Slot <= finalizedSlot) return $"Slot {block.Slot} is not after the finalized slot {finalizedSlot}.";
        if (gossipSeen.IsProposalSeen(block.Slot, block.ProposerIndex)) return $"A block of proposer {block.ProposerIndex} at slot {block.Slot} was already seen.";

        ForkChoiceSnapshotNode? parent = null;
        foreach (ForkChoiceSnapshotNode node in head.ForkChoice?.Nodes ?? [])
        {
            if (node.Root == block.ParentRoot) parent = node;
        }

        if (parent is null) return $"The parent {block.ParentRoot} is not known.";
        if (block.Slot <= parent.Slot) return $"Slot {block.Slot} is not after the parent's slot {parent.Slot}.";
        ulong headEpoch = state.GetCurrentEpoch();
        ulong blockEpoch = spec.GetEpoch(block.Slot);
        if (block.ParentRoot == head.Status.HeadRoot && blockEpoch <= headEpoch + 1)
        {
            ulong expected = state.ProposerLookahead![(int)((blockEpoch - headEpoch) * Presets.SlotsPerEpoch + block.Slot % Presets.SlotsPerEpoch)];
            if (expected != block.ProposerIndex) return $"Proposer {block.ProposerIndex} is not the proposer {expected} of slot {block.Slot}.";
        }

        try
        {
            if (!SignatureSets.VerifyProposerSignature(state, signed, pubkeys)) return "The proposer signature is invalid.";
        }
        catch (BeaconStateException e)
        {
            return e.Message;
        }

        BeaconBlockBody body = block.Body!;
        ulong timestamp = state.GenesisTime + block.Slot * Presets.SecondsPerSlot;
        if (body.ExecutionPayload!.Timestamp != timestamp) return $"The payload timestamp {body.ExecutionPayload.Timestamp} is not the time {timestamp} of slot {block.Slot}.";
        ulong maxBlobs = spec.GetBlobParameters(blockEpoch)?.MaxBlobsPerBlock ?? spec.MaxBlobsPerBlockElectra;
        int blobCount = body.BlobKzgCommitments?.Length ?? 0;
        return (ulong)blobCount > maxBlobs ? $"The block has {blobCount} blob commitments, more than the {maxBlobs} allowed." : null;
    }

    /// <summary>Every data column sidecar of the block, computed from its blobs and checked against their cell proofs.</summary>
    /// <returns>The sidecars in column order, none for a block without blobs, or <c>null</c> when the blobs or proofs do not match the commitments.</returns>
    private static DataColumnSidecar[]? DataColumns(SignedBeaconBlock signed, SignedBlockContents contents)
    {
        int blobCount = signed.Message!.Body!.BlobKzgCommitments?.Length ?? 0;
        if (contents.Blobs.Count != blobCount || contents.KzgProofs.Count != blobCount * Ckzg.CellsPerExtBlob) return null;
        if (blobCount == 0) return [];

        using ArrayPoolList<BlobAndProofV2?> blobs = new(blobCount);
        for (int i = 0; i < blobCount; i++)
        {
            byte[][] proofs = new byte[Ckzg.CellsPerExtBlob][];
            for (int cell = 0; cell < proofs.Length; cell++) proofs[cell] = contents.KzgProofs[i * Ckzg.CellsPerExtBlob + cell];
            blobs.Add(new BlobAndProofV2(contents.Blobs[i], proofs));
        }

        DataColumnSidecar[] columns = LocalBlobColumns.Create(signed, blobs, AllColumns);
        return columns.Length == AllColumns.Length ? columns : null;
    }

    /// <param name="Signature">The signature the block was first published with.</param>
    /// <param name="Unpublished">The data column sidecars of the block that were not published.</param>
    /// <param name="Integrated">The block's import: whether it was integrated.</param>
    private sealed record PartialPublication(ulong Slot, BlsSignature Signature, DataColumnSidecar[] Unpublished, TaskCompletionSource<bool> Integrated);

    private static ulong[] CreateAllColumns()
    {
        ulong[] columns = new ulong[Eip7594DasConstants.NumberOfColumns];
        for (int column = 0; column < columns.Length; column++) columns[column] = (ulong)column;
        return columns;
    }
}
