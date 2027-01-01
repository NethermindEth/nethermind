// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Libp2p.Protocols.Pubsub;
using Snappier;

namespace Nethermind.BeaconChain.ValidatorApi.ProposerDuties;

/// <summary>Serves <see cref="IGloasProposerApi"/>.</summary>
/// <remarks>
/// A block is built on the import worker by <see cref="GloasBlockProducer"/>. A signed block or envelope goes through the checks one from
/// gossip does: the stateless ones in <see cref="IGossipRouter"/> on the calling thread, then those against the state on the worker, which
/// also imports it. It is published once accepted, whether or not the call still waits for the verdict. What failed to publish of the last such
/// message is kept: the same message again skips the checks, which would refuse it as already seen, and publishes only that.
/// </remarks>
public sealed class GloasProposerApi(
    BeaconChainSpec spec,
    SlotClock slotClock,
    BeaconChainStore store,
    BeaconSyncOrchestrator orchestrator,
    IGossipRouter gossip,
    SingleAttestationValidator attestationValidator,
    AttestationPool attestationPool,
    BlockAttestationPool blockAttestationPool,
    DataColumnSidecarPool columnPool,
    INodeColumnCustodySource custodySource,
    ValidatorApiHead apiHead) : IGloasProposerApi
{
    private ProducedGloasBlock? _lastProduced;
    private PartialPublication? _partialPublication;

    /// <inheritdoc/>
    /// <remarks>As <see cref="ProposerApi.ProduceBlock"/>, with the same refusals.</remarks>
    public async ValueTask<ProducedGloasBlock> ProduceGloasBlock(ulong slot, BlsSignature randaoReveal, Hash256 graffiti, CancellationToken cancellationToken)
    {
        if (!spec.IsGloasSlot(slot)) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is before the Gloas fork.");
        (_, ulong latestSlot) = attestationValidator.CurrentSlots();
        if (slot < slotClock.CurrentSlot || slot > latestSlot) throw ValidatorApiHead.InvalidRequest($"Slot {slot} is not the current slot {slotClock.CurrentSlot}.");
        apiHead.RequireHeadToBuildOn(slot);

        foreach (Attestation aggregate in attestationPool.GetAggregates()) blockAttestationPool.Add(aggregate);
        TaskCompletionSource<ProducedGloasBlock> produced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!orchestrator.TryQueueGloasBlockProduction(slot, randaoReveal, graffiti, produced))
            throw ValidatorApiHead.NotReady("The import worker is too busy to build a block.");
        try
        {
            // Past the attestation deadline attesters have voted without the block.
            ProducedGloasBlock block = await produced.Task.WaitAsync(TimeSpan.FromMilliseconds(spec.GetSlotComponentMilliseconds(spec.GetFork(slot).AttestationDueBps)), cancellationToken);
            Volatile.Write(ref _lastProduced, block);
            return block;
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
    public ProducedGloasBlock? GetProducedBlock(Hash256 blockRoot) =>
        Volatile.Read(ref _lastProduced) is { } produced && produced.Envelope.BeaconBlockRoot == blockRoot ? produced : null;

    /// <inheritdoc/>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotReady"/> before gossip has started, or when the verdict takes longer than a slot.</exception>
    public async ValueTask PublishGloasBlock(SignedBeaconBlockGloas block, CancellationToken cancellationToken)
    {
        if (block.Message is not { Body.SignedExecutionPayloadBid.Message: not null }) throw ValidatorApiHead.InvalidRequest("The block has no body or no execution payload bid.");
        await PublishOnceAccepted(GossipTopics.BeaconBlock, SignedBeaconBlockGloas.Encode(block), block.Message.Slot, "block", [], cancellationToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The sidecars are computed from the blobs (gloas/validator.md <c>get_data_column_sidecars</c>), and the ones the node samples are held
    /// before the envelope is checked, so its import finds them available.
    /// </remarks>
    /// <exception cref="BeaconNodeApiException"><see cref="BeaconNodeApiError.NotReady"/> before gossip has started, or when the verdict takes longer than a slot.</exception>
    public async ValueTask PublishExecutionPayloadEnvelope(SignedExecutionPayloadEnvelope envelope, IReadOnlyList<byte[]> blobs, IReadOnlyList<byte[]> kzgProofs, CancellationToken cancellationToken)
    {
        if (envelope.Message is not { Payload: { } payload, BeaconBlockRoot: { } blockRoot }) throw ValidatorApiHead.InvalidRequest("The envelope has no payload or no beacon block root.");
        if (!store.TryGetForkedBlock(blockRoot, out ForkedSignedBeaconBlock? stored)
            || stored is not ForkedSignedBeaconBlock.OfGloas { Block.Message: { Body.SignedExecutionPayloadBid.Message: { } bid } block })
            throw ValidatorApiHead.InvalidRequest($"The node holds no Gloas block {blockRoot}, whose envelope this would be.");
        if (payload.SlotNumber != block.Slot) throw ValidatorApiHead.InvalidRequest($"The payload is of slot {payload.SlotNumber}, not of its block's slot {block.Slot}.");

        SszKzgCommitment[] commitments = bid.BlobKzgCommitments ?? [];
        DataColumnSidecarGloas[] columns = [];
        if (LocalBlobColumns.PairWithProofs(blobs, kzgProofs) is { } blobsWithProofs) columns = LocalBlobColumns.CreateGloas(blockRoot, block.Slot, commitments, blobsWithProofs, LocalBlobColumns.AllColumns);
        if (blobs.Count != commitments.Length || (commitments.Length > 0 && columns.Length == 0))
            throw ValidatorApiHead.InvalidRequest("The blobs or their cell proofs do not match the KZG commitments of the block's bid.");
        if (columns.Length > 0 && custodySource.Current is { } custody)
        {
            foreach (ulong column in custody.SampledColumns) columnPool.AddGloas(columns[column]);
        }

        await PublishOnceAccepted(GossipTopics.ExecutionPayload, SignedExecutionPayloadEnvelope.Encode(envelope), block.Slot, "execution payload envelope", columns, cancellationToken);
    }

    /// <summary>Hands an encoded message of <paramref name="slot"/> to the gossip checks and publishes it, and then <paramref name="columns"/>, once it is accepted.</summary>
    private async Task PublishOnceAccepted(string topicName, byte[] ssz, ulong slot, string what, DataColumnSidecarGloas[] columns, CancellationToken cancellationToken)
    {
        if (!orchestrator.GossipStarted) throw ValidatorApiHead.NotReady("Gossip has not started yet; the node is still catching up.");
        byte[] compressed = Snappy.CompressToArray(ssz);
        if (Volatile.Read(ref _partialPublication) is { } partial && compressed.AsSpan().SequenceEqual(partial.Accepted)
            && ReferenceEquals(Interlocked.CompareExchange(ref _partialPublication, null, partial), partial))
        {
            PublishMessages(compressed, what, partial.Unpublished);
            return;
        }

        TaskCompletionSource<MessageValidity> verdictGiven = new(TaskCreationOptions.RunContinuationsAsynchronously);
        GossipVerdict verdict = new(verdictGiven.TrySetResult, null);
        MessageValidity checkedHere = gossip.Handle(topicName, gloasTopic: true, compressed, verdict, source: null);
        if (!verdict.IsHandedOff) verdict.Complete(checkedHere);

        try
        {
            await Publish().WaitAsync(TimeSpan.FromSeconds(Presets.SecondsPerSlot), cancellationToken);
        }
        catch (TimeoutException)
        {
            throw ValidatorApiHead.NotReady($"The node did not finish checking the {what} in time; it is published if accepted later.");
        }

        // Runs to the verdict even when the call stops waiting for it.
        async Task Publish()
        {
            switch (await verdictGiven.Task)
            {
                case MessageValidity.Accepted: break;
                case MessageValidity.Rejected: throw ValidatorApiHead.InvalidRequest($"The {what} fails a {topicName} gossip rule.");
                case MessageValidity.Throttled: throw ValidatorApiHead.NotReady($"The node is too busy to check the {what}.");
                default: throw ValidatorApiHead.InvalidRequest($"The {what} is not one to publish now, such as one already seen or one whose slot or parent the node does not take.");
            }

            PublishMessages(compressed, what, Messages());
        }

        IEnumerable<GossipMessage> Messages()
        {
            ForkDigest digest = ForkDigest.Compute(spec, spec.GetEpoch(slot));
            yield return new GossipMessage(GossipTopics.Topic(digest, topicName), compressed, what);
            foreach (DataColumnSidecarGloas column in columns)
            {
                string topic = GossipTopics.Topic(digest, GossipTopics.DataColumnSidecarTopicName(CustodyGroups.ComputeSubnetForDataColumnSidecar(column.Index)));
                yield return new GossipMessage(topic, Snappy.CompressToArray(DataColumnSidecarGloas.Encode(column)), "data column sidecar");
            }
        }
    }

    /// <summary>Publishes <paramref name="messages"/>: the <paramref name="accepted"/> block or envelope and its data column sidecars, or what is left of them.</summary>
    /// <exception cref="BeaconNodeApiException">
    /// <see cref="BeaconNodeApiError.NotReady"/> when <paramref name="accepted"/> was not published, <see cref="BeaconNodeApiError.ColumnsUnpublished"/>
    /// when only sidecars were not; those not published are kept for a retry.
    /// </exception>
    private void PublishMessages(byte[] accepted, string what, IEnumerable<GossipMessage> messages)
    {
        List<GossipMessage> unpublished = [];
        string? failure = null;
        foreach (GossipMessage message in messages)
        {
            if (apiHead.Publish(message.Topic, message.Compressed, message.What) is not { } messageFailure) continue;
            unpublished.Add(message);
            failure ??= messageFailure;
        }

        if (failure is null) return;
        Volatile.Write(ref _partialPublication, new PartialPublication(accepted, unpublished));
        if (unpublished[0].What == what) throw ValidatorApiHead.NotReady(failure);
        throw new BeaconNodeApiException(BeaconNodeApiError.ColumnsUnpublished, $"The {what} was published, but not {unpublished.Count} of its data column sidecars: {failure}");
    }

    private sealed record GossipMessage(string Topic, byte[] Compressed, string What);

    /// <param name="Accepted">The compressed block or envelope the gossip checks accepted.</param>
    /// <param name="Unpublished">What was not published of it and its data column sidecars.</param>
    private sealed record PartialPublication(byte[] Accepted, IReadOnlyList<GossipMessage> Unpublished);
}
