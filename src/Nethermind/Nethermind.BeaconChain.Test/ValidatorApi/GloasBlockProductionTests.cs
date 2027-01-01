// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Collections;
using System.Net;
using Autofac;
using CkzgLib;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.DataAvailability;
using Nethermind.BeaconChain.Test.ForkChoice;
using Nethermind.BeaconChain.Test.P2P.Gossip;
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
using NSubstitute;
using Snappier;
using static Nethermind.BeaconChain.Test.StateTransition.GloasTestFixtures;

namespace Nethermind.BeaconChain.Test.ValidatorApi;

/// <summary>
/// Gloas block production and publication through <see cref="IGloasProposerApi"/> on the real importer, state transition and engine driver,
/// from the last Fulu block on, with the execution layer scripted to build the payload its payload attributes describe.
/// </summary>
public class GloasBlockProductionTests
{
    private const ulong FirstSlot = 32;
    private static readonly BeaconChainSpec Spec = ForkCrossingChain.Instance.Spec;
    private static readonly Address FeeRecipient = new(Bytes.FromHexString("0x00000000000000000000000000000000000000fe"));
    private static readonly UInt256 PayloadValue = 123_456_789;

    /// <remarks>Each block is published and imported as any from gossip, with every signature checked, before the next is built on it.</remarks>
    [Test]
    public async Task Produced_blocks_extend_a_pre_fork_a_full_and_an_empty_head_and_import_with_every_signature_checked([Values] bool builtEarly)
    {
        using GloasProposingNode node = new();
        await node.Start(FirstSlot - 1);

        ProducedGloasBlock onFulu = await node.Produce(FirstSlot, builtEarly);
        await node.PublishBlock(onFulu);
        await node.PublishEnvelope(onFulu);
        Hash256 firstRoot = onFulu.Envelope.BeaconBlockRoot!;
        List<string> firstTopics = [.. node.Published.Select(static message => message.Topic)];
        List<DataColumnSidecarGloas> columns = [.. node.Published.Skip(2).Select(static message => DecodeColumn(message.Message))];
        node.PoolAttestation(FirstSlot, firstRoot);
        ulong[] committee = node.State.GetPtc(FirstSlot, Spec).Indices!;
        ulong repeated = committee.GroupBy(static validator => validator).First(static seats => seats.Count() > 1).Key;
        ulong other = committee.First(validator => validator != repeated);
        await node.GossipVote(repeated, FirstSlot, firstRoot, payloadPresent: true);
        await node.GossipVote(other, FirstSlot, firstRoot, payloadPresent: false);

        ProducedGloasBlock onFull = await node.Produce(FirstSlot + 1, builtEarly);
        await node.PublishBlock(onFull);
        ProducedGloasBlock onEmpty = await node.Produce(FirstSlot + 2, builtEarly);
        await node.PublishBlock(onEmpty);

        ForkDigest digest = ForkDigest.Compute(Spec, Spec.GloasForkEpoch);
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(new[] { onFulu, onFull, onEmpty }.Select(static produced => (produced.Block.Slot, produced.Block.ParentRoot, Bid(produced).ParentBlockHash, Bid(produced).BlockHash, Bid(produced).FeeRecipient, Bid(produced).Value)), Is.EqualTo(new[]
        {
            (FirstSlot, ForkCrossingChain.Instance.AnchorRoot, node.State.LatestBlockHash, onFulu.Envelope.Payload!.BlockHash, FeeRecipient, 0UL),
            (FirstSlot + 1, firstRoot, onFulu.Envelope.Payload.BlockHash, onFull.Envelope.Payload!.BlockHash, FeeRecipient, 0UL),
            (FirstSlot + 2, onFull.Envelope.BeaconBlockRoot, onFulu.Envelope.Payload.BlockHash, onEmpty.Envelope.Payload!.BlockHash, FeeRecipient, 0UL),
        }), "a block whose payload was not revealed is built over, on the payload before it");
        Assert.That(new[] { onFulu, onFull, onEmpty }.Select(static produced => produced.Block.Body!.ParentExecutionRequests!.Withdrawals!.Length), Is.EqualTo(new[] { 0, 1, 0 }), "only a block on its parent's payload carries that payload's requests");
        Assert.That(new[] { onFulu, onFull, onEmpty }.Select(node.IsHeldAsProduced), Is.All.True, "each block passed the importer's state transition");
        Assert.That(node.Heads.Current!.Status.HeadRoot, Is.EqualTo(onEmpty.Envelope.BeaconBlockRoot));
        Assert.That(node.NewPayloads, Is.EqualTo(new[] { (onFulu.Envelope.Payload.BlockHash, 1) }));
        Assert.That(node.Builds, Is.EqualTo(3), "a payload that started building early is not built again");
        Assert.That((onFulu.ExecutionPayloadValue, onFulu.Blobs, onFulu.KzgProofs), Is.EqualTo((PayloadValue, node.Blobs, node.Proofs)));

        Assert.That(onFull.Block.Body!.PayloadAttestations!.Select(static vote => (vote.Data!.PayloadPresent, Seats(vote))),
            Is.EquivalentTo(new[] { (true, SeatsOf(repeated)), (false, SeatsOf(other)) }), "a vote takes every seat its validator holds");
        Assert.That(onFull.Block.Body.Attestations!.Select(static attestation => attestation.Data!.BeaconBlockRoot), Is.EqualTo(new[] { firstRoot }));
        Assert.That(onFull.ConsensusBlockValue, Is.GreaterThan(UInt256.Zero), "the attestation rewards the proposer");
        Assert.That(onEmpty.Block.Body!.PayloadAttestations, Is.Empty, "votes on an older block are left out");

        Assert.That(firstTopics, Is.EqualTo(new[] { GossipTopics.Topic(digest, GossipTopics.BeaconBlock), GossipTopics.Topic(digest, GossipTopics.ExecutionPayload) }.Concat(Enumerable.Range(0, Eip7594DasConstants.NumberOfColumns)
            .Select(column => GossipTopics.Topic(digest, GossipTopics.DataColumnSidecarTopicName(CustodyGroups.ComputeSubnetForDataColumnSidecar((ulong)column)))))));
        Assert.That(columns.Select(static column => (column.Index, column.Slot, column.BeaconBlockRoot)), Is.EqualTo(Enumerable.Range(0, Eip7594DasConstants.NumberOfColumns).Select(column => ((ulong)column, FirstSlot, firstRoot))));
        Assert.That(columns.All(column => DataColumnSidecarVerifier.VerifyKzgProofs(column, Bid(onFulu).BlobKzgCommitments!)), Is.True);

        int[] SeatsOf(ulong validator) => [.. Enumerable.Range(0, committee.Length).Where(seat => committee[seat] == validator)];
        static int[] Seats(PayloadAttestation vote) => [.. Enumerable.Range(0, vote.AggregationBits!.Length).Where(seat => vote.AggregationBits[seat])];
    }

    [Test]
    public async Task A_payload_its_committee_voted_absent_is_built_over_from_the_payload_before_it()
    {
        using GloasProposingNode node = new();
        await node.Start(FirstSlot - 1);
        ProducedGloasBlock withheld = await node.Produce(FirstSlot, builtEarly: false);
        await node.PublishBlock(withheld);
        await node.PublishEnvelope(withheld);
        foreach (ulong validator in node.State.GetPtc(FirstSlot, Spec).Indices!.Distinct()) await node.GossipVote(validator, FirstSlot, withheld.Envelope.BeaconBlockRoot!, payloadPresent: false);

        ProducedGloasBlock produced = await node.Produce(FirstSlot + 1, builtEarly: true);
        await node.PublishBlock(produced);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((produced.Block.ParentRoot, Bid(produced).ParentBlockHash), Is.EqualTo((withheld.Envelope.BeaconBlockRoot, node.State.LatestBlockHash)));
        Assert.That(produced.Block.Body!.ParentExecutionRequests!.Withdrawals, Is.Empty);
        Assert.That((node.Builds, node.LastBuildHead), Is.EqualTo((2, node.State.LatestBlockHash)), "the execution head moves back only once the block is asked for");
        Assert.That(node.IsHeldAsProduced(produced), Is.True);
    }

    [Test]
    public async Task A_payload_that_arrives_after_the_next_build_started_restarts_it_unless_voted_absent([Values] bool votedAbsent)
    {
        using GloasProposingNode node = new();
        await node.Start(FirstSlot - 1);
        ProducedGloasBlock late = await node.Produce(FirstSlot, builtEarly: false);
        await node.PublishBlock(late);
        await node.BuildEarly(FirstSlot + 1);
        int buildsBefore = node.Builds;
        if (votedAbsent)
        {
            foreach (ulong validator in node.State.GetPtc(FirstSlot, Spec).Indices!.Distinct()) await node.GossipVote(validator, FirstSlot, late.Envelope.BeaconBlockRoot!, payloadPresent: false);
        }

        await node.PublishEnvelope(late);
        int buildsAfter = node.Builds;
        ProducedGloasBlock produced = await node.Produce(FirstSlot + 1, builtEarly: false);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((buildsBefore, buildsAfter, node.Builds), Is.EqualTo(votedAbsent ? (2, 2, 2) : (2, 3, 3)), "the proposal uses the early build");
        Assert.That(Bid(produced).ParentBlockHash, Is.EqualTo(votedAbsent ? node.State.LatestBlockHash : late.Envelope.Payload!.BlockHash));
    }

    public enum ProductionFlaw { RandaoOfAnotherValidator, NoFeeRecipient, PayloadOffParent, NoPayload, SlotBeforeGloas, SlotPastTheNext }

    [TestCase(ProductionFlaw.RandaoOfAnotherValidator, BeaconNodeApiError.InvalidRequest, "randao reveal is not the signature")]
    [TestCase(ProductionFlaw.NoFeeRecipient, BeaconNodeApiError.InvalidRequest, "No fee recipient is prepared")]
    [TestCase(ProductionFlaw.PayloadOffParent, BeaconNodeApiError.NotReady, "fails its own state transition")]
    [TestCase(ProductionFlaw.NoPayload, BeaconNodeApiError.NotReady, "built no usable payload")]
    [TestCase(ProductionFlaw.SlotBeforeGloas, BeaconNodeApiError.InvalidRequest, "before the Gloas fork")]
    [TestCase(ProductionFlaw.SlotPastTheNext, BeaconNodeApiError.InvalidRequest, "is not the current slot")]
    public async Task A_block_the_node_cannot_vouch_for_is_refused_and_a_retry_succeeds(ProductionFlaw flaw, BeaconNodeApiError expected, string reason)
    {
        using GloasProposingNode node = new();
        await node.Start(FirstSlot - 1);
        node.PayloadParent = flaw == ProductionFlaw.PayloadOffParent ? Keccak.Compute("another execution block") : null;
        node.PayloadMissing = flaw == ProductionFlaw.NoPayload;
        ulong slot = flaw switch
        {
            ProductionFlaw.SlotBeforeGloas => FirstSlot - 1,
            ProductionFlaw.SlotPastTheNext => FirstSlot + 2,
            _ => FirstSlot,
        };
        if (flaw != ProductionFlaw.NoFeeRecipient) await node.PrepareProposers();
        await node.BuildEarly(FirstSlot);
        await node.Tick(FirstSlot);
        int signer = (int)node.ProposerOf(FirstSlot) + (flaw == ProductionFlaw.RandaoOfAnotherValidator ? 1 : 0);

        BeaconNodeApiException? refusal = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.Produce(slot, signer));
        (node.PayloadParent, node.PayloadMissing) = (null, false);
        ProducedGloasBlock retried = await node.Produce(FirstSlot, builtEarly: false);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(refusal!.Error, Is.EqualTo(expected));
        Assert.That(refusal.Message, Does.Contain(reason));
        Assert.That(retried.Block.Slot, Is.EqualTo(FirstSlot));
        Assert.That(node.Builds, Is.EqualTo(flaw is ProductionFlaw.PayloadOffParent or ProductionFlaw.NoPayload ? 2 : 1), "a request refused before it takes the early build leaves it to the retry");
        Assert.That(node.Published, Is.Empty);
    }

    public enum PublicationFlaw { BlockSignature, BlockAlreadyPublished, BeforeGossip, EnvelopeSignature, EnvelopeOfUnknownBlock, EnvelopeSlot, Blob, Proof, NoBlobs, EnvelopeAlreadyPublished }

    [TestCase(PublicationFlaw.BlockSignature, BeaconNodeApiError.InvalidRequest, "fails a beacon_block gossip rule")]
    [TestCase(PublicationFlaw.BlockAlreadyPublished, BeaconNodeApiError.InvalidRequest, "already seen")]
    [TestCase(PublicationFlaw.BeforeGossip, BeaconNodeApiError.NotReady, "Gossip has not started")]
    [TestCase(PublicationFlaw.EnvelopeSignature, BeaconNodeApiError.InvalidRequest, "fails a execution_payload gossip rule")]
    [TestCase(PublicationFlaw.EnvelopeOfUnknownBlock, BeaconNodeApiError.InvalidRequest, "holds no Gloas block")]
    [TestCase(PublicationFlaw.EnvelopeSlot, BeaconNodeApiError.InvalidRequest, "not of its block's slot")]
    [TestCase(PublicationFlaw.Blob, BeaconNodeApiError.InvalidRequest, "do not match the KZG commitments")]
    [TestCase(PublicationFlaw.Proof, BeaconNodeApiError.InvalidRequest, "do not match the KZG commitments")]
    [TestCase(PublicationFlaw.NoBlobs, BeaconNodeApiError.InvalidRequest, "do not match the KZG commitments")]
    [TestCase(PublicationFlaw.EnvelopeAlreadyPublished, BeaconNodeApiError.InvalidRequest, "already seen")]
    public async Task A_block_or_envelope_that_fails_a_check_is_refused_and_not_published(PublicationFlaw flaw, BeaconNodeApiError expected, string reason)
    {
        using GloasProposingNode node = new();
        await node.Start(FirstSlot - 1);
        ProducedGloasBlock produced = await node.Produce(FirstSlot, builtEarly: false);
        int proposer = (int)produced.Block.ProposerIndex;
        if (flaw is not (PublicationFlaw.BlockSignature or PublicationFlaw.BeforeGossip or PublicationFlaw.EnvelopeOfUnknownBlock)) await node.PublishBlock(produced);
        if (flaw == PublicationFlaw.EnvelopeAlreadyPublished) await node.PublishEnvelope(produced);
        int publishedBefore = node.Published.Count;
        node.Orchestrator.GossipStarted = flaw != PublicationFlaw.BeforeGossip;
        List<byte[]> proofs = [.. produced.KzgProofs];
        (proofs[0], proofs[1]) = (proofs[1], proofs[0]);

        BeaconNodeApiException? refusal = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await (flaw switch
        {
            PublicationFlaw.BlockSignature => node.PublishBlock(produced, proposer + 1),
            PublicationFlaw.BlockAlreadyPublished or PublicationFlaw.BeforeGossip => node.PublishBlock(produced),
            PublicationFlaw.EnvelopeSignature => node.PublishEnvelope(produced, proposer + 1),
            PublicationFlaw.EnvelopeSlot => node.PublishEnvelope(produced with { Envelope = WithSlot(produced.Envelope, FirstSlot + 1) }),
            PublicationFlaw.Blob => node.PublishEnvelope(produced with { Blobs = [DataColumnKzgFixture.MakeBlob(0x77)] }),
            PublicationFlaw.Proof => node.PublishEnvelope(produced with { KzgProofs = proofs }),
            PublicationFlaw.NoBlobs => node.PublishEnvelope(produced with { Blobs = [], KzgProofs = [] }),
            _ => node.PublishEnvelope(produced),
        }));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(refusal!.Error, Is.EqualTo(expected));
        Assert.That(refusal.Message, Does.Contain(reason));
        Assert.That(node.Published, Has.Count.EqualTo(publishedBefore));

        static ExecutionPayloadEnvelope WithSlot(ExecutionPayloadEnvelope envelope, ulong slot)
        {
            ExecutionPayloadEnvelope.Decode(ExecutionPayloadEnvelope.Encode(envelope), out ExecutionPayloadEnvelope changed);
            changed.Payload!.SlotNumber = slot;
            return changed;
        }
    }

    [Test]
    public async Task An_envelope_published_without_one_message_publishes_only_that_when_published_again([Values] bool envelopeUnpublished)
    {
        using GloasProposingNode node = new();
        await node.Start(FirstSlot - 1);
        ProducedGloasBlock produced = await node.Produce(FirstSlot, builtEarly: false);
        await node.PublishBlock(produced);
        int proposer = (int)produced.Block.ProposerIndex;
        int publishedBefore = node.Published.Count;
        string topic = GossipTopics.Topic(ForkDigest.Compute(Spec, Spec.GloasForkEpoch), envelopeUnpublished ? GossipTopics.ExecutionPayload : GossipTopics.DataColumnSidecarTopicName(3));
        node.UnpublishableTopic = topic;

        BeaconNodeApiException? partial = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.PublishEnvelope(produced));
        int publishedFirst = node.Published.Count;
        node.UnpublishableTopic = null;
        BeaconNodeApiException? wrongSigner = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.PublishEnvelope(produced, proposer + 1));
        int publishedByWrongSigner = node.Published.Count - publishedFirst;
        await node.PublishEnvelope(produced);
        BeaconNodeApiException? complete = await Assert.ThrowsAsync<BeaconNodeApiException>(async () => await node.PublishEnvelope(produced));

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(partial!.Error, Is.EqualTo(envelopeUnpublished ? BeaconNodeApiError.NotReady : BeaconNodeApiError.ColumnsUnpublished));
        Assert.That(publishedFirst - publishedBefore, Is.EqualTo(Eip7594DasConstants.NumberOfColumns), "everything else of the envelope and its columns");
        Assert.That((wrongSigner!.Error, publishedByWrongSigner), Is.EqualTo((BeaconNodeApiError.InvalidRequest, 0)));
        Assert.That(node.Published.Skip(publishedFirst).Select(static published => published.Topic), Is.EqualTo(new[] { topic }));
        Assert.That(complete!.Message, Does.Contain("already seen"), "nothing is left to publish");
    }

    private static ExecutionPayloadBid Bid(ProducedGloasBlock produced) => produced.Block.Body!.SignedExecutionPayloadBid!.Message!;

    private static DataColumnSidecarGloas DecodeColumn(byte[] message)
    {
        DataColumnSidecarGloas.Decode(Snappy.DecompressToArray(message), out DataColumnSidecarGloas sidecar);
        return sidecar;
    }

    /// <summary>
    /// A node anchored at the Fulu block of slot 0 in <see cref="ForkCrossingChain"/>, whose validators all have real keys, with an execution
    /// layer that builds the payload its attributes describe, with one blob and one withdrawal request, and answers every payload VALID.
    /// </summary>
    private sealed class GloasProposingNode : IDisposable, IBeaconP2P
    {
        private readonly IContainer _container;
        private readonly ManualTimestamper _time = new();
        private readonly List<(ForkchoiceStateV1 Forkchoice, PayloadAttributes Attributes)> _builds = [];
        private readonly DataColumnKzgFixture.BlobFixture _blob = DataColumnKzgFixture.BuildBlob(0x10);

        public GloasProposingNode()
        {
            Blobs = [DataColumnKzgFixture.MakeBlob(0x10)];
            Proofs = [.. Enumerable.Range(0, Ckzg.CellsPerExtBlob).Select(cell => _blob.Proofs.AsSpan(cell * Ckzg.BytesPerProof, Ckzg.BytesPerProof).ToArray())];

            IEngineRpcModule engine = Substitute.For<IEngineRpcModule>();
            engine.engine_forkchoiceUpdatedV3(default!, default).ReturnsForAnyArgs(call => UpdateForkchoice(call.ArgAt<ForkchoiceStateV1>(0), call.ArgAt<PayloadAttributes?>(1)));
            engine.engine_forkchoiceUpdatedV4(default!, default, default).ReturnsForAnyArgs(call => UpdateForkchoice(call.ArgAt<ForkchoiceStateV1>(0), call.ArgAt<PayloadAttributes?>(1)));
            engine.engine_getPayloadV6(default!).ReturnsForAnyArgs(call => Task.FromResult(PayloadMissing
                ? ResultWrapper<GetPayloadV6Result?>.Fail("unknown payload")
                : ResultWrapper<GetPayloadV6Result?>.Success(Build(_builds[(int)BinaryPrimitives.ReadUInt64BigEndian(call.ArgAt<byte[]>(0)) - 1]))));
            engine.engine_newPayloadV5(default!, default!, default, default).ReturnsForAnyArgs(call =>
            {
                Hash256 blockHash = call.ArgAt<ExecutionPayloadV4>(0).BlockHash;
                NewPayloads.Add((blockHash, call.ArgAt<Hash256?[]>(1).Length));
                return Task.FromResult(ResultWrapper<PayloadStatusV1>.Success(new PayloadStatusV1 { Status = PayloadStatus.Valid, LatestValidHash = blockHash }));
            });
            _container = BeaconChainTestContainer.Builder(engine: engine).AddSingleton(Spec).AddSingleton<ITimestamper>(_time).AddSingleton<IBeaconP2P>(this).Build();
            _container.Resolve<PubkeyCache>().Build(State.Validators!);
            _container.Resolve<BeaconDiscovery>().CreateDiscv5Services(IPAddress.Loopback);
        }

        /// <summary>The state <c>upgrade_to_gloas</c> makes of the anchor's at the fork.</summary>
        public BeaconStateGloas State { get; } = ForkCrossingChain.Instance.UpgradedAnchor();
        public byte[][] Blobs { get; }
        public byte[][] Proofs { get; }
        public BeaconSyncOrchestrator Orchestrator => _container.Resolve<BeaconSyncOrchestrator>();
        public HeadSnapshotHolder Heads => _container.Resolve<HeadSnapshotHolder>();
        public List<(string Topic, byte[] Message)> Published { get; } = [];
        public List<(Hash256 BlockHash, int BlobCount)> NewPayloads { get; } = [];
        public int Builds => _builds.Count;
        public Hash256 LastBuildHead => _builds[^1].Forkchoice.HeadBlockHash;

        /// <summary>The execution block the built payload names as its parent, or <c>null</c> for the head of the forkchoice state it was asked on.</summary>
        public Hash256? PayloadParent { get; set; }

        public bool PayloadMissing { get; set; }

        public string? UnpublishableTopic { get; set; }

        private IGloasProposerApi Api => _container.Resolve<IGloasProposerApi>();

        PeerId? IBeaconP2P.LocalPeerId => null;
        Task IBeaconP2P.StartAsync(CancellationToken token) => Task.CompletedTask;
        ITopic IBeaconP2P.GetTopic(string topicId) => new GossipDigestWindowTests.SilentTopic();
        void IBeaconP2P.Publish(string topicId, byte[] data)
        {
            if (topicId == UnpublishableTopic) throw new InvalidOperationException("no peer");
            Published.Add((topicId, data));
        }

        /// <summary>Imports the anchor on a wall clock in <paramref name="wallSlot"/> and has the execution layer confirm it VALID.</summary>
        public async Task Start(ulong wallSlot)
        {
            SetClock(wallSlot);
            Heads.CaptureState = true;
            ForkedBeaconState.OfFulu state = new(ForkCrossingChain.Instance.AnchorState.Clone());
            ForkedSignedBeaconBlock.OfFulu block = new(new SignedBeaconBlock { Message = ForkCrossingChain.Instance.AnchorBlock });
            IBlockImporter importer = _container.Resolve<IBlockImporterFactory>().Create(state, block, ForkCrossingChain.Instance.AnchorRoot);
            Orchestrator.Initialize(importer, state, block, ForkCrossingChain.Instance.AnchorRoot);
            Orchestrator.GossipStarted = true;
            await Orchestrator.RunHeadStepAsync(CancellationToken.None);
        }

        /// <summary>Runs the worker's preparation of <paramref name="slot"/>, which the clock must be one slot before.</summary>
        public async Task BuildEarly(ulong slot)
        {
            Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.PrepareSlotItem(slot));
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }

        /// <summary>Moves the clock to <paramref name="slot"/> and runs the worker's tick of it.</summary>
        public async Task Tick(ulong slot)
        {
            SetClock(slot);
            Orchestrator.WorkWriter.TryWrite(new BeaconSyncOrchestrator.SlotTickItem(slot));
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }

        private void SetClock(ulong slot) => _time.Set(DateTimeOffset.FromUnixTimeSeconds((long)(Spec.GenesisTime + slot * Spec.SecondsPerSlot)).UtcDateTime.AddMilliseconds(100));

        public ulong ProposerOf(ulong slot) => State.ProposerLookahead![(int)(slot - FirstSlot)];

        public async Task PrepareProposers() => await _container.Resolve<IProposerApi>().PrepareBeaconProposers(
            [.. Enumerable.Range(0, 3).Select(offset => new ProposerPreparation(ProposerOf(FirstSlot + (ulong)offset), FeeRecipient))], CancellationToken.None);

        /// <summary>Moves the clock to <paramref name="slot"/>, after the worker's preparation of it in the slot before when <paramref name="builtEarly"/>, and asks for its block.</summary>
        public async Task<ProducedGloasBlock> Produce(ulong slot, bool builtEarly)
        {
            await PrepareProposers();
            if (builtEarly) await BuildEarly(slot);
            await Tick(slot);
            return await Produce(slot, (int)ProposerOf(slot));
        }

        public Task<ProducedGloasBlock> Produce(ulong slot, int randaoSigner) =>
            RunWorker(Api.ProduceGloasBlock(slot, SignBy(randaoSigner, ImportableBlobBlock.EpochRoot(Spec.GloasForkEpoch), DomainType.Randao), Hash256.Zero, CancellationToken.None).AsTask());

        public Task PublishBlock(ProducedGloasBlock produced) => PublishBlock(produced, (int)produced.Block.ProposerIndex);

        public Task PublishBlock(ProducedGloasBlock produced, int signer) => RunWorker(Api.PublishGloasBlock(
            new SignedBeaconBlockGloas { Message = produced.Block, Signature = SignBy(signer, SszRoots.HashTreeRoot(produced.Block), DomainType.BeaconProposer) }, CancellationToken.None).AsTask());

        public Task PublishEnvelope(ProducedGloasBlock produced) => PublishEnvelope(produced, (int)produced.Block.ProposerIndex);

        public Task PublishEnvelope(ProducedGloasBlock produced, int signer) => RunWorker(Api.PublishExecutionPayloadEnvelope(
            new SignedExecutionPayloadEnvelope { Message = produced.Envelope, Signature = SignBy(signer, SszRoots.HashTreeRoot(produced.Envelope), DomainType.BeaconBuilder) },
            produced.Blobs, produced.KzgProofs, CancellationToken.None).AsTask());

        /// <summary>Whether the node's store holds the block of <paramref name="produced"/> under the root its envelope names.</summary>
        public bool IsHeldAsProduced(ProducedGloasBlock produced) => _container.Resolve<BeaconChainStore>().TryGetForkedBlock(produced.Envelope.BeaconBlockRoot!, out _);

        /// <summary>Delivers the payload timeliness vote of <paramref name="validator"/> as one from gossip.</summary>
        public async Task GossipVote(ulong validator, ulong slot, Hash256 blockRoot, bool payloadPresent)
        {
            PayloadAttestationData data = new() { BeaconBlockRoot = blockRoot, Slot = slot, PayloadPresent = payloadPresent, BlobDataAvailable = payloadPresent };
            byte[] message = PayloadAttestationMessage.Encode(new PayloadAttestationMessage { ValidatorIndex = validator, Data = data, Signature = SignBy((int)validator, SszRoots.HashTreeRoot(data), DomainType.PtcAttester) });
            _container.Resolve<IGossipRouter>().Handle(GossipTopics.PayloadAttestationMessage, gloasTopic: true, Snappy.CompressToArray(message), new GossipVerdict(static _ => true, null), source: null);
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
        }

        /// <summary>Pools committee 0's same-slot vote on the block <paramref name="blockRoot"/> of <paramref name="slot"/>.</summary>
        public void PoolAttestation(ulong slot, Hash256 blockRoot)
        {
            int[] committee = CommitteeCache.Build(State, Spec.GloasForkEpoch).GetBeaconCommittee(slot, 0).ToArray();
            AttestationData vote = new()
            {
                Slot = slot,
                BeaconBlockRoot = blockRoot,
                Source = State.CurrentJustifiedCheckpoint,
                Target = new Checkpoint { Epoch = Spec.GloasForkEpoch, Root = blockRoot },
            };
            _container.Resolve<BlockAttestationPool>().Add(new Attestation
            {
                AggregationBits = new BitArray(committee.Length, true),
                Data = vote,
                Signature = AggregateSignature(Domains.ComputeSigningRoot(SszRoots.HashTreeRoot(vote), State.GetDomain(DomainType.BeaconAttester)), committee),
                CommitteeBits = new BitArray(Presets.MaxCommitteesPerSlot) { [0] = true },
            });
        }

        public void Dispose() => _container.Dispose();

        private BlsSignature SignBy(int validator, Hash256 objectRoot, ReadOnlySpan<byte> domainType) =>
            Sign(ValidatorKey(validator), Domains.ComputeSigningRoot(objectRoot, State.GetDomain(domainType)));

        private async Task<T> RunWorker<T>(Task<T> call)
        {
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
            return await call;
        }

        private async Task RunWorker(Task call)
        {
            await Orchestrator.ProcessQueuedAsync(CancellationToken.None);
            await call;
        }

        private Task<ResultWrapper<ForkchoiceUpdatedV1Result>> UpdateForkchoice(ForkchoiceStateV1 forkchoice, PayloadAttributes? attributes)
        {
            if (attributes is null) return Task.FromResult(ForkchoiceUpdatedV1Result.Valid(null, forkchoice.HeadBlockHash));
            _builds.Add((forkchoice, attributes));
            return Task.FromResult(ForkchoiceUpdatedV1Result.Valid($"0x{_builds.Count:x16}", forkchoice.HeadBlockHash));
        }

        private GetPayloadV6Result Build((ForkchoiceStateV1 Forkchoice, PayloadAttributes Attributes) build)
        {
            PayloadAttributes attributes = build.Attributes;
            byte[][] requests = PayloadConverter.ToExecutionRequestsList(new ExecutionRequestsGloas
            {
                Deposits = [],
                Withdrawals = [new WithdrawalRequest { SourceAddress = FeeRecipient, ValidatorPubkey = State.Validators![0].Pubkey, Amount = 0 }],
                Consolidations = [],
                BuilderDeposits = [],
                BuilderExits = [],
            });
            BlockHeader header = new(PayloadParent ?? build.Forkchoice.HeadBlockHash, Keccak.OfAnEmptySequenceRlp, attributes.SuggestedFeeRecipient!, UInt256.Zero, 1, attributes.TargetGasLimit!.Value,
                attributes.Timestamp, [], blobGasUsed: 0, excessBlobGas: 0, parentBeaconBlockRoot: attributes.ParentBeaconBlockRoot)
            {
                MixHash = attributes.PrevRandao,
                StateRoot = Keccak.Compute("payload state"),
                ReceiptsRoot = Keccak.EmptyTreeHash,
                Bloom = Bloom.Empty,
                BaseFeePerGas = 7,
                SlotNumber = attributes.SlotNumber,
                Hash = Keccak.Zero,
            };
            Block block = new(header, new BlockBody([], [], attributes.Withdrawals)) { EncodedBlockAccessList = [0xc0] };
            header.Hash = PayloadConverter.ComputeExecutionBlockHash(new ExecutionPayloadEnvelope
            {
                Payload = PayloadConverter.ToExecutionPayloadGloas(ExecutionPayloadV4.Create(block)),
                ExecutionRequests = PayloadConverter.ToExecutionRequestsGloas(requests),
                ParentBeaconBlockRoot = attributes.ParentBeaconBlockRoot,
            });
            return new GetPayloadV6Result(block, PayloadValue, new BlobsBundleV2([_blob.Commitment], Blobs, Proofs), requests, shouldOverrideBuilder: false);
        }
    }
}
