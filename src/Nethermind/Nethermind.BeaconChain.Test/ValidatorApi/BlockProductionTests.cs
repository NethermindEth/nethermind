// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using System.Net;
using Autofac;
using CkzgLib;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.P2P.SyncCommittee;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.DataAvailability;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.BeaconChain.Test.StateTransition;
using Nethermind.BeaconChain.Test.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.SszRest;
using NSubstitute;
using Snappier;

namespace Nethermind.BeaconChain.Test.ValidatorApi;

/// <summary>
/// Block production and publication through <see cref="IProposerApi"/> on the real importer, state transition and engine driver,
/// with the execution layer scripted to build the payload its payload attributes describe.
/// </summary>
public class BlockProductionTests
{
    private const int ValidatorCount = 64;
    private const int Proposer = 0;
    private const int WithdrawingValidator = 5;
    private const ulong ExcessBalance = 1_000_000_000;
    private const ulong ProposalSlot = 1;
    private static readonly BeaconChainSpec Spec = ImportableBlobBlock.FuluFromGenesis;
    private static readonly Address FeeRecipient = new(Bytes.FromHexString("0x00000000000000000000000000000000000000fe"));
    private static readonly Hash256 Graffiti = new(Bytes.FromHexString("0x6e65746865726d696e6400000000000000000000000000000000000000000000"));
    private static readonly Hash256 PayloadHash = new(Bytes.FromHexString("0x8888888888888888888888888888888888888888888888888888888888888888"));
    private static readonly UInt256 PayloadValue = 123_456_789;

    private static readonly WithdrawalRequest Request = new()
    {
        SourceAddress = new Address(Bytes.FromHexString("0x00000000000000000000000000000000000000aa")),
        ValidatorPubkey = new BlsPublicKey(Bytes.FromHexString("0xa0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0")),
        Amount = 0,
    };

    [Test]
    public async Task A_produced_block_signed_by_its_proposer_is_published_with_its_data_columns_and_imported_with_every_signature_checked(
        [Values(0, 1)] int blobCount, [Values] bool builtEarly, [Values] bool genesisAnchor)
    {
        using ProposingNode node = new(blobCount, genesisAnchor);
        await node.Start(builtEarly ? ProposalSlot - 1 : ProposalSlot, millisecondsIntoSlot: builtEarly ? 8_000 : 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        AttestationData vote = node.SeedOperations();
        if (builtEarly)
        {
            await node.PrepareNextSlot();
            await node.Tick(ProposalSlot, 100);
            await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.Produce(node.RandaoReveal(Proposer + 1)));
        }

        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        SignedBeaconBlock signed = node.Sign(produced.Block, Proposer);
        bool integrated = await node.Publish(new SignedBlockContents(signed, produced.Blobs, produced.KzgProofs));

        BeaconBlock block = produced.Block;
        BeaconBlockBody body = block.Body!;
        Hash256 root = SszRoots.HashTreeRoot(block);
        ForkDigest digest = ForkDigest.Compute(Spec, 0);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((block.Slot, block.ProposerIndex, block.ParentRoot, body.RandaoReveal, body.Graffiti), Is.EqualTo((ProposalSlot, (ulong)Proposer, node.AnchorRoot, node.RandaoReveal(Proposer), Graffiti)));
        Assert.That((body.ExecutionPayload!.BlockHash, body.ExecutionPayload.FeeRecipient, body.ExecutionPayload.Withdrawals),
            Is.EqualTo((PayloadHash, FeeRecipient, new[] { new SszWithdrawal { Index = 0, ValidatorIndex = WithdrawingValidator, Address = node.WithdrawalAddress, Amount = ExcessBalance } })));
        Assert.That(PayloadConverter.ToExecutionRequestsList(body.ExecutionRequests), Is.EqualTo(node.ExecutionRequests), "the requests round-trip through get_execution_requests");
        Assert.That(body.Attestations!.Select(static attestation => (attestation.Data!.BeaconBlockRoot, attestation.Data.Source!.Root, attestation.AggregationBits!.Cast<bool>().ToArray())),
            Is.EqualTo(new[] { (node.AnchorRoot, vote.Source!.Root, new[] { true, true }) }), "the block pool's aggregate merged with the attestation pool's one; the vote off the justified source left out");
        Assert.That(Enumerable.Range(0, Presets.SyncCommitteeSize).Where(position => body.SyncAggregate!.SyncCommitteeBits![position]), Is.EqualTo(new[] { 0, 1, 2, 3 }));
        Assert.That(body.BlobKzgCommitments!.Select(static commitment => commitment.AsSpan().ToArray()), Is.EqualTo(node.Commitments));
        Assert.That((produced.Blobs, produced.KzgProofs), Is.EqualTo((node.Blobs, node.Proofs)));
        Assert.That(produced.ExecutionPayloadValue, Is.EqualTo(PayloadValue));
        Assert.That(produced.ConsensusBlockValue, Is.GreaterThan(UInt256.Zero), "the attestations and the sync aggregate reward the proposer");
        Assert.That(node.Builds, Is.EqualTo(1), builtEarly ? "the payload of the next slot was built two thirds into the slot before, and a refused request left it" : "the payload was built when the block was asked for");

        Assert.That(node.Published.Select(static message => message.Topic), Is.EqualTo(new[] { GossipTopics.Topic(digest, GossipTopics.BeaconBlock) }.Concat(Enumerable.Range(0, blobCount == 0 ? 0 : Eip7594DasConstants.NumberOfColumns)
            .Select(column => GossipTopics.Topic(digest, GossipTopics.DataColumnSidecarTopicName(CustodyGroups.ComputeSubnetForDataColumnSidecar((ulong)column)))))));
        Assert.That(node.Published[0].Message, Is.EqualTo(Snappy.CompressToArray(SignedBeaconBlock.Encode(signed))));
        Assert.That(node.Published.Skip(1).Select(static message => Decode(message.Message)).All(static column => DataColumnSidecarVerifier.VerifyInclusionProof(column) && DataColumnSidecarVerifier.VerifyKzgProofs(column)),
            Is.True, "every published column proves its commitments and cells");
        Assert.That((integrated, node.Importer.IsKnown(root)), Is.EqualTo((true, true)), "the block passed the importer's state transition with every signature checked");
        DataColumnSidecarPool columnPool = node.ColumnPool;
        Assert.That(Enumerable.Range(0, Eip7594DasConstants.NumberOfColumns).Count(column => columnPool.TryGet(root, (ulong)column, out _)), Is.EqualTo(blobCount == 0 ? 0 : Eip7594DasConstants.NumberOfColumns),
            "the proposer keeps every column it published to serve, not only those it samples");
        Assert.That(node.Heads.Current!.Status.HeadRoot, Is.EqualTo(root), "the node's head moved to its own block");
        Assert.That(node.NewPayloads, Is.EqualTo(new[] { (PayloadHash, blobCount, node.ExecutionRequests) }));
    }

    [Test]
    public async Task A_pooled_aggregate_whose_signature_fails_on_the_proposal_state_is_left_out_and_the_block_imports()
    {
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        node.PoolVoteSignedOutsideItsCommittee();

        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        await node.Publish(new SignedBlockContents(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(produced.Block.Body!.Attestations, Is.Empty, "the aggregate's signature does not match the proposal state's committee");
        Assert.That(node.Importer.IsKnown(SszRoots.HashTreeRoot(produced.Block)), Is.True, "the block passed the importer's state transition with every signature checked");
    }

    [Test]
    public async Task A_published_block_that_fails_its_import_is_still_published_and_reported_as_not_integrated()
    {
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        produced.Block.StateRoot = Keccak.Compute("another post-state");

        bool integrated = await node.Publish(new SignedBlockContents(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(integrated, Is.False);
        Assert.That(node.Published, Has.Count.EqualTo(1), "the state root is not a gossip check, so the block was published");
        Assert.That(node.Importer.IsKnown(SszRoots.HashTreeRoot(produced.Block)), Is.False);
    }

    [Test]
    public async Task A_broadcast_block_is_imported_although_its_caller_stopped_waiting()
    {
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        using CancellationTokenSource stopped = new();
        await stopped.CancelAsync();

        Task<bool> publication = node.Api.PublishBlock(new SignedBlockContents(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs), stopped.Token).AsTask();
        await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(await Assert.CatchAsync<Exception>(async () => await publication), Is.InstanceOf<OperationCanceledException>());
        Assert.That(node.Published, Has.Count.EqualTo(1));
        Assert.That(node.Importer.IsKnown(SszRoots.HashTreeRoot(produced.Block)), Is.True);
    }

    [Test]
    public async Task A_block_published_without_one_of_its_columns_publishes_only_that_column_when_published_again()
    {
        using ProposingNode node = new(blobCount: 1, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        SignedBlockContents contents = new(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs);
        string columnTopic = GossipTopics.Topic(ForkDigest.Compute(Spec, Spec.GetEpoch(ProposalSlot)), GossipTopics.DataColumnSidecarTopicName(3));
        node.UnpublishableTopic = columnTopic;

        BeaconNodeApiException? partial = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.Publish(contents));
        int publishedFirst = node.Published.Count;
        node.UnpublishableTopic = null;
        BeaconNodeApiException? wrongSigner = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.Publish(new SignedBlockContents(node.Sign(produced.Block, Proposer + 1), produced.Blobs, produced.KzgProofs)));
        BeaconNodeApiException? mismatched = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.Publish(new SignedBlockContents(contents.SignedBlock, [], [])));
        int publishedAfterMismatch = node.Published.Count;
        bool integrated = await node.Publish(contents);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(partial!.Error, Is.EqualTo(BeaconNodeApiError.ColumnsUnpublished));
        Assert.That(publishedFirst, Is.EqualTo(1 + Eip7594DasConstants.NumberOfColumns - 1), "the block and every other column");
        Assert.That((wrongSigner!.Error, mismatched!.Error, publishedAfterMismatch), Is.EqualTo((BeaconNodeApiError.InvalidRequest, BeaconNodeApiError.InvalidRequest, publishedFirst)),
            "a retry by another signer or without the blobs publishes nothing");
        Assert.That(node.Published.Skip(publishedFirst).Select(static published => published.Topic), Is.EqualTo(new[] { columnTopic }), "the retry passes the already-seen check");
        Assert.That(integrated, Is.True);
        Assert.That(node.Importer.IsKnown(SszRoots.HashTreeRoot(produced.Block)), Is.True);
    }

    [Test]
    public async Task A_retry_while_the_import_waits_for_room_in_the_full_queue_publishes_the_missing_column()
    {
        using ProposingNode node = new(blobCount: 1, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        SignedBlockContents contents = new(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs);
        string columnTopic = GossipTopics.Topic(ForkDigest.Compute(Spec, Spec.GetEpoch(ProposalSlot)), GossipTopics.DataColumnSidecarTopicName(3));
        while (node.Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.PrepareSlotItem(ProposalSlot))) { }
        node.UnpublishableTopic = columnTopic;

        Task<bool> first = node.Api.PublishBlock(contents, CancellationToken.None).AsTask();
        node.UnpublishableTopic = null;
        Task<bool> retry = node.Api.PublishBlock(contents, CancellationToken.None).AsTask();
        bool retryWaitsForTheImport = !retry.IsCompleted;
        int published = node.Published.Count;
        string lastTopic = node.Published[^1].Topic;
        using CancellationTokenSource stopping = new();
        await stopping.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(async () => await node.Orchestrator.RunWorkerAsync(stopping.Token));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(retryWaitsForTheImport, Is.True);
        Assert.That((published, lastTopic), Is.EqualTo((1 + Eip7594DasConstants.NumberOfColumns, columnTopic)), "the retry published the missing column while the queue was full");
        Assert.That((await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await first.WaitAsync(TimeSpan.FromSeconds(10))))!.Error, Is.EqualTo(BeaconNodeApiError.ColumnsUnpublished));
        Assert.That((await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await retry.WaitAsync(TimeSpan.FromSeconds(10))))!.Error, Is.EqualTo(BeaconNodeApiError.NotReady));
    }

    /// <summary>The block of <see cref="ProposalSlot"/>, built by another node that has ticked into that slot.</summary>
    private static async Task<ProducedBlock> ProduceInItsSlot(int blobCount)
    {
        using ProposingNode builder = new(blobCount, genesisAnchor: false);
        await builder.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await builder.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        return await builder.Produce(builder.RandaoReveal(Proposer));
    }

    public enum Admission { QueueFull, Queued, HeldForItsSlot }

    [Test]
    public async Task A_published_block_the_worker_stops_before_importing_has_its_columns_published_and_is_refused([Values] Admission admission)
    {
        ProducedBlock produced = await ProduceInItsSlot(blobCount: 1);
        using ProposingNode node = new(blobCount: 1, genesisAnchor: false);
        await node.Start(admission == Admission.HeldForItsSlot ? ProposalSlot - 1 : ProposalSlot, admission == Admission.HeldForItsSlot ? (long)Spec.SecondsPerSlot * 1000 - 200 : 100);
        if (admission == Admission.QueueFull)
        {
            while (node.Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.PrepareSlotItem(ProposalSlot))) { }
        }

        Task<bool> publication = node.Api.PublishBlock(new SignedBlockContents(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs), CancellationToken.None).AsTask();
        if (admission == Admission.HeldForItsSlot) await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        bool waiting = !publication.IsCompleted;
        int publishedBeforeStop = node.Published.Count;
        using CancellationTokenSource stopping = new();
        await stopping.CancelAsync();
        await Assert.CatchAsync<OperationCanceledException>(async () => await node.Orchestrator.RunWorkerAsync(stopping.Token));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(waiting, Is.True);
        Assert.That(publishedBeforeStop, Is.EqualTo(1 + Eip7594DasConstants.NumberOfColumns), "the columns go out with the block, before the import is admitted");
        BeaconNodeApiException? refusal = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await publication.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(refusal!.Error, Is.EqualTo(BeaconNodeApiError.NotReady));
        Assert.That(refusal.Message, Does.Contain("stopped before importing"));
    }

    [Test]
    public async Task A_block_requested_inside_the_clock_allowance_before_its_slot_is_built_once_its_slot_is_ticked()
    {
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(ProposalSlot - 1, millisecondsIntoSlot: (long)Spec.SecondsPerSlot * 1000 - 200);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);

        Task<ProducedBlock> request = node.Api.ProduceBlock(ProposalSlot, node.RandaoReveal(Proposer), Graffiti, CancellationToken.None).AsTask();
        await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        int buildsBeforeItsTick = node.Builds;
        await node.Tick(ProposalSlot, 100);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(buildsBeforeItsTick, Is.Zero, "the head is selected only once the slot's tick has cleared the proposer boost and applied the votes before it");
        Assert.That((await request).Block.Slot, Is.EqualTo(ProposalSlot));
        HeadSnapshot headBeforeRequest = node.Heads.Current!;
        await node.Produce(node.RandaoReveal(Proposer));
        Assert.That(node.Heads.Current, Is.Not.SameAs(headBeforeRequest), "a request selects its parent with a head step of its own, as an applied vote leaves the cached head current");
    }

    [Test]
    public async Task A_block_published_inside_the_clock_allowance_before_its_slot_is_answered_once_its_slot_imports_it()
    {
        ProducedBlock produced = await ProduceInItsSlot(blobCount: 0);
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(ProposalSlot - 1, millisecondsIntoSlot: (long)Spec.SecondsPerSlot * 1000 - 200);

        Task<bool> publication = node.Api.PublishBlock(new SignedBlockContents(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs), CancellationToken.None).AsTask();
        await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        bool answeredBeforeItsSlot = publication.IsCompleted;
        node.SetClock(ProposalSlot, 100);
        await node.Orchestrator.ProcessSlotAsync(ProposalSlot, CancellationToken.None);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(answeredBeforeItsSlot, Is.False, "the importer holds a block before its slot for a retry");
        Assert.That(await publication, Is.True);
        Assert.That(node.Importer.IsKnown(SszRoots.HashTreeRoot(produced.Block)), Is.True);
    }

    [Test]
    public async Task A_block_request_whose_caller_stopped_waiting_or_whose_slot_passed_is_not_built([Values] bool slotPassed)
    {
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        using CancellationTokenSource stopped = new();
        Task<ProducedBlock> request = node.Api.ProduceBlock(ProposalSlot, node.RandaoReveal(Proposer), Graffiti, stopped.Token).AsTask();
        if (slotPassed) node.SetClock(ProposalSlot + 1, 100);
        else stopped.Cancel();

        await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        Exception? refusal = await Assert.CatchAsync<Exception>(async () => await request);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(refusal, slotPassed ? Is.TypeOf<BeaconNodeApiException>() : Is.InstanceOf<OperationCanceledException>());
        Assert.That(node.Builds, Is.Zero);
    }

    [Test]
    public async Task The_block_packs_the_votes_whose_new_flags_reward_the_proposer_most_before_those_with_more_attesters()
    {
        // Each slot of the anchor's epoch has one committee, of two members.
        const ulong slot = 14;
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(slot, millisecondsIntoSlot: 100);
        int proposer = (int)node.State.ProposerLookahead![(int)slot];
        await node.Api.PrepareBeaconProposers([new ProposerPreparation((ulong)proposer, FeeRecipient)], CancellationToken.None);
        // Included more than five slots late, a vote earns its target flag only; the vote of the slot before earns its source and head flags too.
        for (ulong late = 0; late < Presets.MaxAttestationsElectra; late++) node.PoolVote(late, members: 2);
        node.PoolVote(slot - 1, members: 1);

        Task<ProducedBlock> request = node.Api.ProduceBlock(slot, node.RandaoReveal(proposer), Graffiti, CancellationToken.None).AsTask();
        await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        Attestation[] packed = (await request).Block.Body!.Attestations!;

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(packed, Has.Length.EqualTo(Presets.MaxAttestationsElectra));
        Assert.That(packed.Select(static attestation => attestation.Data!.Slot), Has.Member(slot - 1));
    }

    [Test]
    public async Task A_head_that_moves_after_the_next_slot_was_prepared_has_that_payload_built_again_on_it()
    {
        const ulong nextSlot = ProposalSlot + 1;
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        ulong nextProposer = node.State.ProposerLookahead![(int)nextSlot];
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient), new ProposerPreparation(nextProposer, FeeRecipient)], CancellationToken.None);
        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        node.SetClock(ProposalSlot, 9_000);
        node.Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.PrepareSlotItem(nextSlot));
        await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        await node.Publish(new SignedBlockContents(node.Sign(produced.Block, Proposer), produced.Blobs, produced.KzgProofs));

        ulong nextSlotTime = Spec.GenesisTime + nextSlot * Spec.SecondsPerSlot;
        Hash256? anchorPayload = node.State.LatestExecutionPayloadHeader!.BlockHash;
        Assert.That(node.BuildRequests.Select(static build => (build.Forkchoice.HeadBlockHash, build.Attributes.Timestamp)),
            Is.EqualTo(new[] { (anchorPayload, Spec.GenesisTime + ProposalSlot * Spec.SecondsPerSlot), (anchorPayload, nextSlotTime), (PayloadHash, nextSlotTime) }),
            "the next slot's payload was built on the anchor, then again on the block that became the head");
    }

    [Test]
    public async Task The_next_slots_payload_is_not_built_early_while_the_node_is_syncing()
    {
        ulong wallSlot = Presets.SlotsPerEpoch + 2;
        using ProposingNode node = new(blobCount: 0, genesisAnchor: false);
        await node.Start(wallSlot, millisecondsIntoSlot: 9_000);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(node.State.ProposerLookahead![(int)wallSlot + 1], FeeRecipient)], CancellationToken.None);

        node.Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.PrepareSlotItem(wallSlot + 1));
        await node.Orchestrator.ProcessQueuedAsync(CancellationToken.None);

        Assert.That(node.Builds, Is.Zero, "a build on the head last sent would move an execution layer that is ahead back to it");
    }

    public enum ProductionFlaw { RandaoOfAnotherValidator, NoFeeRecipient, PayloadOffParent, NoPayload, SlotOfHead }

    [TestCase(ProductionFlaw.RandaoOfAnotherValidator, BeaconNodeApiError.InvalidRequest, "randao reveal is not the signature")]
    [TestCase(ProductionFlaw.NoFeeRecipient, BeaconNodeApiError.InvalidRequest, "No fee recipient is prepared")]
    [TestCase(ProductionFlaw.PayloadOffParent, BeaconNodeApiError.NotReady, "fails its own state transition")]
    [TestCase(ProductionFlaw.NoPayload, BeaconNodeApiError.NotReady, "built no usable payload")]
    [TestCase(ProductionFlaw.SlotOfHead, BeaconNodeApiError.InvalidRequest, "is not after the head")]
    public async Task A_block_the_node_cannot_vouch_for_is_refused_and_nothing_is_published(ProductionFlaw flaw, BeaconNodeApiError expected, string reason)
    {
        using ProposingNode node = new(blobCount: 1, genesisAnchor: false);
        await node.Start(flaw == ProductionFlaw.SlotOfHead ? 0 : ProposalSlot, millisecondsIntoSlot: 100);
        if (flaw != ProductionFlaw.NoFeeRecipient) await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        node.SeedOperations();
        node.PayloadParent = flaw == ProductionFlaw.PayloadOffParent ? Keccak.Compute("another execution block") : null;
        node.PayloadMissing = flaw == ProductionFlaw.NoPayload;

        BeaconNodeApiException? refusal = flaw == ProductionFlaw.SlotOfHead
            ? await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.Api.ProduceBlock(0, node.RandaoReveal(Proposer), Graffiti, CancellationToken.None))
            : await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.Produce(node.RandaoReveal(flaw == ProductionFlaw.RandaoOfAnotherValidator ? Proposer + 1 : Proposer)));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(refusal!.Error, Is.EqualTo(expected));
        Assert.That(refusal.Message, Does.Contain(reason));
        Assert.That(node.Published, Is.Empty);
    }

    public enum PublicationFlaw { None, Signature, Proposer, Blob, Proof, AlreadyPublished, BeforeGossip }

    [TestCase(PublicationFlaw.None, null, null)]
    [TestCase(PublicationFlaw.Signature, BeaconNodeApiError.InvalidRequest, "proposer signature is invalid")]
    [TestCase(PublicationFlaw.Proposer, BeaconNodeApiError.InvalidRequest, "is not the proposer")]
    [TestCase(PublicationFlaw.Blob, BeaconNodeApiError.InvalidRequest, "do not match the block's KZG commitments")]
    [TestCase(PublicationFlaw.Proof, BeaconNodeApiError.InvalidRequest, "do not match the block's KZG commitments")]
    [TestCase(PublicationFlaw.AlreadyPublished, BeaconNodeApiError.InvalidRequest, "was already seen")]
    [TestCase(PublicationFlaw.BeforeGossip, BeaconNodeApiError.NotReady, "Gossip has not started")]
    public async Task A_published_block_that_fails_a_gossip_check_is_refused_before_anything_is_published(PublicationFlaw flaw, BeaconNodeApiError? expected, string? reason)
    {
        using ProposingNode node = new(blobCount: 1, genesisAnchor: false);
        await node.Start(ProposalSlot, millisecondsIntoSlot: 100);
        await node.Api.PrepareBeaconProposers([new ProposerPreparation(Proposer, FeeRecipient)], CancellationToken.None);
        ProducedBlock produced = await node.Produce(node.RandaoReveal(Proposer));
        BeaconBlock block = produced.Block;
        List<byte[]> blobs = [.. produced.Blobs];
        List<byte[]> proofs = [.. produced.KzgProofs];
        int signer = Proposer;
        switch (flaw)
        {
            case PublicationFlaw.Signature: signer = Proposer + 1; break;
            case PublicationFlaw.Proposer: signer = Proposer + 1; block.ProposerIndex = (ulong)signer; break;
            case PublicationFlaw.Blob: blobs[0] = DataColumnKzgFixture.MakeBlob(0x77); break;
            case PublicationFlaw.Proof: (proofs[0], proofs[1]) = (proofs[1], proofs[0]); break;
            case PublicationFlaw.AlreadyPublished: await node.Publish(new SignedBlockContents(node.Sign(block, Proposer), blobs, proofs)); break;
            case PublicationFlaw.BeforeGossip: node.Orchestrator.GossipStarted = false; break;
        }

        int publishedBefore = node.Published.Count;
        BeaconNodeApiException? refusal = null;
        try
        {
            await node.Publish(new SignedBlockContents(node.Sign(block, signer), blobs, proofs));
        }
        catch (BeaconNodeApiException e)
        {
            refusal = e;
        }

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(refusal?.Error, Is.EqualTo(expected));
        if (reason is not null) Assert.That(refusal?.Message, Does.Contain(reason));
        Assert.That(node.Published.Count - publishedBefore, Is.EqualTo(expected is null ? 1 + Eip7594DasConstants.NumberOfColumns : 0));
        Assert.That(node.Importer.IsKnown(SszRoots.HashTreeRoot(block)), Is.EqualTo(expected is null || flaw == PublicationFlaw.AlreadyPublished), "only a published block is imported");
    }

    [Test]
    public void Committee_aggregates_merge_when_disjoint_and_combine_into_one_on_chain_attestation_of_each_vote_until_their_epoch_is_too_old()
    {
        ManualTimestamper time = new(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + 40 * Spec.SecondsPerSlot)).UtcDateTime);
        SlotClock clock = new(Spec, time);
        ProposerPreparations preparations = new(clock);
        BlockAttestationPool pool = new(Spec, clock, preparations);
        AttestationData vote = Vote(slot: 40, 0x01), otherVote = Vote(slot: 40, 0x02), laterVote = Vote(slot: 41, 0x03), unpreparedVote = Vote(slot: 40, 0x04);
        BlsSignature[] signatures = [.. Enumerable.Range(0, 9).Select(static fill => GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(fill), Keccak.Compute("message")))];

        pool.Add(Aggregate(unpreparedVote, committee: 0, [true], signatures[8]));
        preparations.TryPrepare([new ProposerPreparation(1, FeeRecipient)]);

        pool.Add(Aggregate(vote, committee: 3, [true, false, false, true], signatures[0]));
        pool.Add(Aggregate(vote, committee: 3, [false, true, false, false], signatures[1]));
        pool.Add(Aggregate(vote, committee: 3, [true, false, false, false], signatures[2]));
        pool.Add(Aggregate(vote, committee: 1, [true, true], signatures[3]));
        pool.Add(Aggregate(otherVote, committee: 0, [false, true, true], signatures[4]));
        pool.Add(Aggregate(otherVote, committee: 0, [true, true, false], signatures[5]));
        pool.Add(Aggregate(laterVote, committee: 0, [true], signatures[6]));
        pool.Add(new Attestation { AggregationBits = new BitArray(1) { [0] = true }, Data = vote, Signature = signatures[7], CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [1] = true, [2] = true } });

        List<(Attestation Attestation, BlsSignature[] Signatures)> candidates = pool.GetOnChainCandidates(slot: 41);
        time.Add(TimeSpan.FromSeconds(2 * Spec.SlotsPerEpoch * Spec.SecondsPerSlot));
        List<(Attestation Attestation, BlsSignature[] Signatures)> pruned = pool.GetOnChainCandidates(slot: 200);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(candidates.Select(static candidate => (candidate.Attestation.Data!.BeaconBlockRoot, candidate.Attestation.AggregationBits!.Cast<bool>().ToArray(),
                Enumerable.Range(0, Presets.MaxCommitteesPerSlot).Where(committee => candidate.Attestation.CommitteeBits![committee]).ToArray(), candidate.Signatures)),
            Is.EquivalentTo(new[]
            {
                (vote.BeaconBlockRoot, new[] { true, true, true, true, false, true }, new[] { 1, 3 }, new[] { signatures[3], BlsSignature.Aggregate([signatures[0], signatures[1]]) }),
                (otherVote.BeaconBlockRoot, new[] { false, true, true }, new[] { 0 }, new[] { signatures[4] }),
            }),
            "no aggregate is kept before a validator is prepared, a disjoint aggregate merges, an overlapping one replaces only a smaller one, committees join in index order, and a later slot or a several-committee aggregate is left out");
        Assert.That(pruned, Is.Empty, "a block includes only attestations of its own epoch or the one before");

        static AttestationData Vote(ulong slot, byte fill) => new()
        {
            Slot = slot,
            BeaconBlockRoot = new Hash256(Enumerable.Repeat(fill, Hash256.Size).ToArray()),
            Source = new Checkpoint { Epoch = 0, Root = Hash256.Zero },
            Target = new Checkpoint { Epoch = 1, Root = Hash256.Zero },
        };

        static Attestation Aggregate(AttestationData data, int committee, bool[] bits, BlsSignature signature) =>
            new() { AggregationBits = new BitArray(bits), Data = data, Signature = signature, CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [committee] = true } };
    }

    [Test]
    public void A_preparation_holds_through_its_epoch_and_the_two_after_and_a_batch_past_the_bound_is_refused_whole()
    {
        ManualTimestamper time = new(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + 10 * Spec.SlotsPerEpoch * Spec.SecondsPerSlot)).UtcDateTime);
        ProposerPreparations preparations = new(new SlotClock(Spec, time));
        Address other = new(Bytes.FromHexString("0x00000000000000000000000000000000000000ff"));

        bool prepared = preparations.TryPrepare([new ProposerPreparation(1, FeeRecipient), new ProposerPreparation(2, FeeRecipient)]);
        bool replaced = preparations.TryPrepare([new ProposerPreparation(2, other)]);
        bool overBound = preparations.TryPrepare([.. Enumerable.Range(3, ProposerPreparations.MaxPreparations - 1).Select(static index => new ProposerPreparation((ulong)index, FeeRecipient))]);
        time.Add(TimeSpan.FromSeconds(ProposerPreparations.RetainedEpochs * Spec.SlotsPerEpoch * Spec.SecondsPerSlot));
        (Address?, Address?, Address?) lastEpoch = (preparations.GetFeeRecipient(1), preparations.GetFeeRecipient(2), preparations.GetFeeRecipient(3));
        time.Add(TimeSpan.FromSeconds(Spec.SlotsPerEpoch * Spec.SecondsPerSlot));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((prepared, replaced, overBound), Is.EqualTo((true, true, false)));
        Assert.That(lastEpoch, Is.EqualTo(((Address?)FeeRecipient, (Address?)other, (Address?)null)));
        Assert.That((preparations.GetFeeRecipient(1), preparations.IsEmpty), Is.EqualTo(((Address?)null, true)));
    }

    private static DataColumnSidecar Decode(byte[] message)
    {
        DataColumnSidecar.Decode(Snappy.DecompressToArray(message), out DataColumnSidecar sidecar);
        return sidecar;
    }

    /// <summary>
    /// A node with the real importer, orchestrator, engine driver and validator API on an anchor at slot 0 of <see cref="ValidatorCount"/> validators
    /// with real keys, one of them due a partial withdrawal, and an execution layer that builds the payload its attributes describe, with
    /// <c>blobCount</c> blobs and one withdrawal request, and answers every payload VALID.
    /// </summary>
    private sealed class ProposingNode : IDisposable, IBeaconP2P
    {
        private readonly IContainer _container;
        private readonly ManualTimestamper _time = new();
        private readonly List<(ForkchoiceStateV1 Forkchoice, PayloadAttributes Attributes)> _builds = [];

        public ProposingNode(int blobCount, bool genesisAnchor)
        {
            DataColumnKzgFixture.BlobFixture[] fixtures = [.. Enumerable.Range(0, blobCount).Select(static blob => DataColumnKzgFixture.BuildBlob((byte)(0x10 * (blob + 1))))];
            Commitments = [.. fixtures.Select(static blob => blob.Commitment)];
            Blobs = [.. Enumerable.Range(0, blobCount).Select(static blob => DataColumnKzgFixture.MakeBlob((byte)(0x10 * (blob + 1))))];
            Proofs = [.. fixtures.SelectMany(static blob => Enumerable.Range(0, Ckzg.CellsPerExtBlob).Select(cell => blob.Proofs.AsSpan(cell * Ckzg.BytesPerProof, Ckzg.BytesPerProof).ToArray()))];
            ExecutionRequests = PayloadConverter.ToExecutionRequestsList(new ExecutionRequests { Deposits = [], Withdrawals = [Request], Consolidations = [] });
            (State, AnchorBlock, AnchorRoot) = Anchor(genesisAnchor);

            IEngineRpcModule engine = Substitute.For<IEngineRpcModule>();
            engine.engine_forkchoiceUpdatedV3(default!, default).ReturnsForAnyArgs(call =>
            {
                ForkchoiceStateV1 forkchoice = call.ArgAt<ForkchoiceStateV1>(0);
                if (call.ArgAt<PayloadAttributes?>(1) is not { } attributes) return Task.FromResult(ForkchoiceUpdatedV1Result.Valid(null, forkchoice.HeadBlockHash));
                _builds.Add((forkchoice, attributes));
                return Task.FromResult(ForkchoiceUpdatedV1Result.Valid($"0x{_builds.Count:x16}", forkchoice.HeadBlockHash));
            });
            engine.engine_getPayloadV5(default!).ReturnsForAnyArgs(call => Task.FromResult(PayloadMissing
                ? ResultWrapper<GetPayloadV5Result?>.Fail("unknown payload")
                : ResultWrapper<GetPayloadV5Result?>.Success(Build(_builds[(int)BinaryPrimitives.ReadUInt64BigEndian(call.ArgAt<byte[]>(0)) - 1]))));
            engine.engine_newPayloadV4(default!, default!, default, default).ReturnsForAnyArgs(call =>
            {
                NewPayloads.Add((call.ArgAt<ExecutionPayloadV3>(0).BlockHash, call.ArgAt<Hash256?[]>(1).Length, call.ArgAt<byte[][]?>(3)!));
                return Task.FromResult(ResultWrapper<PayloadStatusV1>.Success(new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = call.ArgAt<ExecutionPayloadV3>(0).BlockHash }));
            });
            _container = BeaconChainTestContainer.Builder(engine: engine).AddSingleton(Spec).AddSingleton<ITimestamper>(_time).AddSingleton<IBeaconP2P>(this).Build();
            _container.Resolve<PubkeyCache>().Build(State.Validators!);
            _container.Resolve<BeaconDiscovery>().CreateDiscv5Services(IPAddress.Loopback);
        }

        public BeaconStateFulu State { get; }
        public SignedBeaconBlock AnchorBlock { get; }
        public Hash256 AnchorRoot { get; }
        public byte[][] Commitments { get; }
        public byte[][] Blobs { get; }
        public byte[][] Proofs { get; }
        public byte[][] ExecutionRequests { get; }
        public Address WithdrawalAddress => new(State.Validators![WithdrawingValidator].WithdrawalCredentials!.Bytes[12..]);
        public BlockImporter Importer { get; private set; } = null!;
        public IProposerApi Api => _container.Resolve<IProposerApi>();
        public BeaconSyncOrchestrator Orchestrator => _container.Resolve<BeaconSyncOrchestrator>();
        public HeadSnapshotHolder Heads => _container.Resolve<HeadSnapshotHolder>();
        public DataColumnSidecarPool ColumnPool => _container.Resolve<DataColumnSidecarPool>();
        public List<(string Topic, byte[] Message)> Published { get; } = [];

        PeerId? IBeaconP2P.LocalPeerId => null;
        Task IBeaconP2P.StartAsync(CancellationToken token) => Task.CompletedTask;
        ITopic IBeaconP2P.GetTopic(string topicId) => new GossipDigestWindowTests.SilentTopic();
        /// <summary>The topic publishing to fails, as with no peer on it.</summary>
        public string? UnpublishableTopic { get; set; }

        void IBeaconP2P.Publish(string topicId, byte[] data)
        {
            if (topicId == UnpublishableTopic) throw new InvalidOperationException("no peer on the topic");
            Published.Add((topicId, data));
        }
        public List<(Hash256 BlockHash, int BlobCount, byte[][] Requests)> NewPayloads { get; } = [];
        public int Builds => _builds.Count;
        public IReadOnlyList<(ForkchoiceStateV1 Forkchoice, PayloadAttributes Attributes)> BuildRequests => _builds;

        /// <summary>The execution block the built payload names as its parent, or <c>null</c> for the head of the forkchoice state it was asked on.</summary>
        public Hash256? PayloadParent { get; set; }

        public bool PayloadMissing { get; set; }

        /// <summary>Imports the anchor on a wall clock <paramref name="millisecondsIntoSlot"/> into <paramref name="wallSlot"/> and has the execution layer confirm it VALID.</summary>
        public async Task Start(ulong wallSlot, long millisecondsIntoSlot)
        {
            SetClock(wallSlot, millisecondsIntoSlot);
            Heads.CaptureState = true;
            Importer = (BlockImporter)_container.Resolve<IBlockImporterFactory>().Create(new ForkedBeaconState.OfFulu(State), new ForkedSignedBeaconBlock.OfFulu(AnchorBlock), AnchorRoot);
            Orchestrator.Initialize(Importer, new ForkedBeaconState.OfFulu(State), new ForkedSignedBeaconBlock.OfFulu(AnchorBlock), AnchorRoot);
            Orchestrator.GossipStarted = true;
            await Orchestrator.RunHeadStepAsync(CancellationToken.None);
        }

        /// <summary>Sets the clock <paramref name="millisecondsIntoSlot"/> into <paramref name="slot"/> and runs the worker's tick of that slot.</summary>
        public async Task Tick(ulong slot, long millisecondsIntoSlot)
        {
            SetClock(slot, millisecondsIntoSlot);
            Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.SlotTickItem(slot));
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }

        public void SetClock(ulong slot, long millisecondsIntoSlot) =>
            _time.Set(DateTimeOffset.FromUnixTimeMilliseconds((long)(Spec.GenesisTime + slot * Spec.SecondsPerSlot) * 1000 + millisecondsIntoSlot).UtcDateTime);

        /// <summary>Runs the worker's preparation of the next slot, as its timer does two thirds into a slot.</summary>
        public async Task PrepareNextSlot()
        {
            Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.PrepareSlotItem(ProposalSlot));
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }

        /// <summary>Asks for the block of <see cref="ProposalSlot"/> and runs the worker that builds it.</summary>
        public async Task<ProducedBlock> Produce(BlsSignature randaoReveal)
        {
            Task<ProducedBlock> produced = Api.ProduceBlock(ProposalSlot, randaoReveal, Graffiti, CancellationToken.None).AsTask();
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
            return await produced;
        }

        /// <summary>Publishes the block and runs the worker that imports it.</summary>
        /// <returns>Whether the block was imported.</returns>
        public async Task<bool> Publish(SignedBlockContents contents)
        {
            Task<bool> published = Api.PublishBlock(contents, CancellationToken.None).AsTask();
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
            return await published;
        }

        /// <summary>
        /// Pools what a block of <see cref="ProposalSlot"/> can include: committee 0's vote at slot 0 for the anchor, one member's attestation in
        /// the block pool and the other's in the attestation pool, the same vote with a source the state does not justify, and a contribution of
        /// sync committee positions 0 to 3.
        /// </summary>
        /// <returns>The vote a block includes.</returns>
        public AttestationData SeedOperations()
        {
            int[] committee = CommitteeCache.Build(State, 0).GetBeaconCommittee(0, 0).ToArray();
            AttestationData vote = Vote(Hash256.Zero, 0);
            AttestationData offSource = Vote(Keccak.Compute("a source the state does not justify"), 0);
            BlockAttestationPool blockPool = _container.Resolve<BlockAttestationPool>();
            blockPool.Add(new Attestation
            {
                AggregationBits = new BitArray(committee.Length) { [0] = true },
                Data = vote,
                Signature = GloasTestFixtures.AggregateSignature(AttesterSigningRoot(vote), [committee[0]]),
                CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [0] = true },
            });
            _container.Resolve<AttestationPool>().Add(vote, SszRoots.HashTreeRoot(vote), 0, committee.Length, 1, GloasTestFixtures.AggregateSignature(AttesterSigningRoot(vote), [committee[1]]));
            blockPool.Add(new Attestation
            {
                AggregationBits = new BitArray(committee.Length) { [0] = true, [1] = true },
                Data = offSource,
                Signature = GloasTestFixtures.AggregateSignature(AttesterSigningRoot(offSource), committee),
                CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [0] = true },
            });

            Hash256 syncSigningRoot = Domains.ComputeSigningRoot(AnchorRoot, State.GetDomain(DomainType.SyncCommittee, 0));
            _container.Resolve<SyncCommitteePool>().AddContribution(new SyncCommitteeContribution
            {
                Slot = 0,
                BeaconBlockRoot = AnchorRoot,
                SubcommitteeIndex = 0,
                AggregationBits = new BitArray(SyncCommitteeContribution.SubcommitteeSize) { [0] = true, [1] = true, [2] = true, [3] = true },
                Signature = GloasTestFixtures.AggregateSignature(syncSigningRoot, [0, 1, 2, 3]),
            });
            return vote;
        }

        /// <summary>
        /// Pools committee 0's vote at slot 0 for the anchor with every member's bit set but signed by as many validators outside the
        /// committee, as an aggregate verified on the shuffling of another branch would be.
        /// </summary>
        public void PoolVoteSignedOutsideItsCommittee()
        {
            int[] committee = CommitteeCache.Build(State, 0).GetBeaconCommittee(0, 0).ToArray();
            int[] outsiders = [.. Enumerable.Range(0, ValidatorCount).Except(committee).Take(committee.Length)];
            AttestationData vote = Vote(Hash256.Zero, 0);
            _container.Resolve<BlockAttestationPool>().Add(new Attestation
            {
                AggregationBits = new BitArray(committee.Length, true),
                Data = vote,
                Signature = GloasTestFixtures.AggregateSignature(AttesterSigningRoot(vote), outsiders),
                CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [0] = true },
            });
        }

        /// <summary>Pools the aggregate of the first <paramref name="members"/> of committee 0 at <paramref name="slot"/>, voting for the anchor.</summary>
        public void PoolVote(ulong slot, int members)
        {
            int[] committee = CommitteeCache.Build(State, 0).GetBeaconCommittee(slot, 0).ToArray();
            AttestationData vote = Vote(Hash256.Zero, slot);
            BitArray bits = new(committee.Length);
            for (int position = 0; position < members; position++) bits[position] = true;
            _container.Resolve<BlockAttestationPool>().Add(new Attestation
            {
                AggregationBits = bits,
                Data = vote,
                Signature = GloasTestFixtures.AggregateSignature(AttesterSigningRoot(vote), committee[..members]),
                CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [0] = true },
            });
        }

        private AttestationData Vote(Hash256 sourceRoot, ulong slot) => new()
        {
            Slot = slot,
            BeaconBlockRoot = AnchorRoot,
            Source = new Checkpoint { Epoch = 0, Root = sourceRoot },
            Target = new Checkpoint { Epoch = 0, Root = AnchorRoot },
        };

        private Hash256 AttesterSigningRoot(AttestationData data) => Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(data), State.GetDomain(DomainType.BeaconAttester, 0));

        public BlsSignature RandaoReveal(int validatorIndex) =>
            GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(validatorIndex), Domains.ComputeSigningRoot(ImportableBlobBlock.EpochRoot(0), State.GetDomain(DomainType.Randao, 0)));

        public SignedBeaconBlock Sign(BeaconBlock block, int validatorIndex) => new()
        {
            Message = block,
            Signature = GloasTestFixtures.Sign(GloasTestFixtures.ValidatorKey(validatorIndex), Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(block), State.GetDomain(DomainType.BeaconProposer, 0))),
        };

        public void Dispose() => _container.Dispose();

        private GetPayloadV5Result Build((ForkchoiceStateV1 Forkchoice, PayloadAttributes Attributes) build)
        {
            PayloadAttributes attributes = build.Attributes;
            BlockHeader header = new(PayloadParent ?? build.Forkchoice.HeadBlockHash, Keccak.OfAnEmptySequenceRlp, attributes.SuggestedFeeRecipient!, UInt256.Zero, 1, 30_000_000,
                attributes.Timestamp, [], blobGasUsed: 0, excessBlobGas: 0, parentBeaconBlockRoot: attributes.ParentBeaconBlockRoot)
            {
                Hash = PayloadHash,
                MixHash = attributes.PrevRandao,
                StateRoot = Keccak.Compute("payload state"),
                ReceiptsRoot = Keccak.EmptyTreeHash,
                Bloom = Bloom.Empty,
                BaseFeePerGas = 7,
            };
            return new GetPayloadV5Result(new Block(header, new BlockBody([], [], attributes.Withdrawals)), PayloadValue, new BlobsBundleV2(Commitments, Blobs, Proofs), ExecutionRequests,
                shouldOverrideBuilder: false);
        }

        /// <param name="genesis">Whether the anchor block carries a genesis block's default payload, whose hash is zero, rather than the one the state's header names.</param>
        private static (BeaconStateFulu State, SignedBeaconBlock Block, Hash256 Root) Anchor(bool genesis)
        {
            BeaconStateFulu state = GloasTestFixtures.CreateFuluState(ValidatorCount);
            Validator[] validators = state.Validators!;
            GloasTestFixtures.InstallValidatorKeys(validators, ValidatorCount);
            Validator withdrawing = validators[WithdrawingValidator].Clone();
            withdrawing.WithdrawalCredentials = GloasTestFixtures.EthWithdrawalCredentials(0xee);
            validators[WithdrawingValidator] = withdrawing;
            state.Balances![WithdrawingValidator] += ExcessBalance;
            BlsPublicKey[] committee = [.. Enumerable.Range(0, Presets.SyncCommitteeSize).Select(position => validators[position % ValidatorCount].Pubkey)];
            state.CurrentSyncCommittee = new SyncCommittee { Pubkeys = committee, AggregatePubkey = validators[0].Pubkey };
            state.NextSyncCommittee = new SyncCommittee { Pubkeys = committee, AggregatePubkey = validators[0].Pubkey };
            state.FinalizedCheckpoint = new Checkpoint { Epoch = 0, Root = Hash256.Zero };
            state.LatestExecutionPayloadHeader!.ExtraData = [];
            state.HistoricalSummaries = [];
            state.DepositRequestsStartIndex = Presets.UnsetDepositRequestsStartIndex;

            SignedBeaconBlock anchor = TestChain.CreateBlock(slot: 0, parentRoot: GloasTestFixtures.Hash(0x02));
            BeaconBlock message = anchor.Message!;
            message.Body!.ExecutionPayload!.BlockHash = genesis ? Hash256.Zero : state.LatestExecutionPayloadHeader.BlockHash;
            // Genesis shape: the first process_slot fills in the header's state root, which makes its root the anchor's.
            state.LatestBlockHeader = ImportableBlobBlock.HeaderFor(message).Message!;
            message.StateRoot = SszRoots.HashTreeRoot(state);
            return (state, anchor, SszRoots.HashTreeRoot(message));
        }
    }
}
