// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CkzgLib;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Test.ValidatorApi;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using NSubstitute;
using NSubstitute.ClearExtensions;
using NSubstitute.ExceptionExtensions;
using static Nethermind.BeaconChain.Test.Api.BeaconApiTestHost;

namespace Nethermind.BeaconChain.Test.Api;

public class ValidatorEndpointsTests : BeaconApiFixture
{
    private static readonly BlsPublicKey Key = FilledPubkey(0xab);
    private static readonly BlsSignature Signature = FilledSignature(0xef);
    private static readonly Hash256 Root = FilledHash(0xcd);
    private static readonly Hash256 OtherRoot = FilledHash(0xce);

    private readonly IValidatorApis _api = Substitute.For<IValidatorApis>();

    [OneTimeSetUp]
    public async Task StartHost() => _host = await BeaconApiTestHost.StartAsync(BeaconChainSpec.Mainnet with { GloasForkEpoch = BeaconChainSpec.Mainnet.GetEpoch(GloasSlot) }, validatorApis: _api);

    [SetUp]
    public void ResetApi() => _api.ClearSubstitute();

    private static IEnumerable<TestCaseData> ServedRoutes()
    {
        yield return new TestCaseData(HttpMethod.Post, "/eth/v1/validator/duties/attester/5", """["1","2"]""",
            (Action<IValidatorApis>)(api => api.GetAttesterDuties(5, Arg.Is<IReadOnlyList<ulong>>(indices => indices.SequenceEqual(new ulong[] { 1, 2 })), Arg.Any<CancellationToken>())
                .Returns(new ValueTask<DutiesResult<AttesterDuty>>(new DutiesResult<AttesterDuty>(Root, true, [new AttesterDuty(Key, 2, 3, 4, 5, 6, 7)])))),
            $$"""{"dependent_root":"{{Root}}","execution_optimistic":true,"data":[{"pubkey":"{{Key}}","validator_index":"2","committee_index":"3","committee_length":"4","committees_at_slot":"5","validator_committee_index":"6","slot":"7"}]}""")
            .SetName("Attester duties");
        yield return new TestCaseData(HttpMethod.Get, "/eth/v2/validator/duties/proposer/5", null,
            (Action<IValidatorApis>)(api => api.GetProposerDuties(5, Arg.Any<CancellationToken>())
                .Returns(new ValueTask<DutiesResult<ProposerDuty>>(new DutiesResult<ProposerDuty>(Root, false, [new ProposerDuty(Key, 9, 160)])))),
            $$"""{"dependent_root":"{{Root}}","execution_optimistic":false,"data":[{"pubkey":"{{Key}}","validator_index":"9","slot":"160"}]}""")
            .SetName("Proposer duties");
        foreach (string indices in new[] { """["1"]""", "[1]" })
        {
            yield return new TestCaseData(HttpMethod.Post, "/eth/v1/validator/duties/sync/256", indices,
                (Action<IValidatorApis>)(api => api.GetSyncDuties(256, Arg.Is<IReadOnlyList<ulong>>(values => values.SequenceEqual(new ulong[] { 1 })), Arg.Any<CancellationToken>())
                    .Returns(new ValueTask<DutiesResult<SyncDuty>>(new DutiesResult<SyncDuty>(null, false, [new SyncDuty(Key, 1, [0, 511])])))),
                $$"""{"execution_optimistic":false,"data":[{"pubkey":"{{Key}}","validator_index":"1","validator_sync_committee_indices":["0","511"]}]}""")
                .SetName($"Sync duties carry no dependent root ({indices})");
        }
        yield return new TestCaseData(HttpMethod.Get, "/eth/v1/validator/attestation_data?slot=7&committee_index=3", null,
            (Action<IValidatorApis>)(api => api.ProduceAttestationData(7, 3, Arg.Any<CancellationToken>()).Returns(new ValueTask<AttestationData>(Data()))),
            $$$$"""{"data":{"slot":"7","index":"0","beacon_block_root":"{{{{Root}}}}","source":{"epoch":"1","root":"{{{{Root}}}}"},"target":{"epoch":"2","root":"{{{{OtherRoot}}}}"}}}""")
            .SetName("Attestation data");
        yield return new TestCaseData(HttpMethod.Get, $"/eth/v2/validator/aggregate_attestation?attestation_data_root={OtherRoot}&slot={FuluSlot}&committee_index=2", null,
            (Action<IValidatorApis>)(api => api.GetAggregateAttestation(FuluSlot, OtherRoot, 2, Arg.Any<CancellationToken>()).Returns(new ValueTask<Attestation>(Aggregate()))),
            $$$$"""{"version":"fulu","data":{"aggregation_bits":"0x0d","data":{"slot":"7","index":"0","beacon_block_root":"{{{{Root}}}}","source":{"epoch":"1","root":"{{{{Root}}}}"},"target":{"epoch":"2","root":"{{{{OtherRoot}}}}"}},"signature":"{{{{Signature}}}}","committee_bits":"0x0400000000000000"}}""")
            .SetName("Aggregate attestation, versioned by the fork of its slot");
        yield return new TestCaseData(HttpMethod.Get, $"/eth/v1/validator/sync_committee_contribution?slot=7&subcommittee_index=1&beacon_block_root={Root}", null,
            (Action<IValidatorApis>)(api => api.ProduceSyncCommitteeContribution(7, 1, Root, Arg.Any<CancellationToken>()).Returns(new ValueTask<SyncCommitteeContribution>(Contribution()))),
            $$$$"""{"data":{"slot":"7","beacon_block_root":"{{{{Root}}}}","subcommittee_index":"1","aggregation_bits":"0x05000000000000000000000000000000","signature":"{{{{Signature}}}}"}}""")
            .SetName("Sync committee contribution");
        yield return new TestCaseData(HttpMethod.Post, "/eth/v1/validator/duties/ptc/5", """["1","2"]""",
            (Action<IValidatorApis>)(api => api.GetPtcDuties(5, Arg.Is<IReadOnlyList<ulong>>(indices => indices.SequenceEqual(new ulong[] { 1, 2 })), Arg.Any<CancellationToken>())
                .Returns(new ValueTask<DutiesResult<PtcDuty>>(new DutiesResult<PtcDuty>(Root, false, [new PtcDuty(Key, 2, 160)])))),
            $$"""{"dependent_root":"{{Root}}","execution_optimistic":false,"data":[{"pubkey":"{{Key}}","validator_index":"2","slot":"160"}]}""")
            .SetName("PTC duties");
        yield return new TestCaseData(HttpMethod.Get, "/eth/v1/validator/payload_attestation_data?slot=7", null,
            (Action<IValidatorApis>)(api => api.ProducePayloadAttestationData(7, Arg.Any<CancellationToken>()).Returns(new ValueTask<PayloadAttestationData?>(PayloadVote()))),
            $$$$"""{"version":"gloas","data":{"beacon_block_root":"{{{{Root}}}}","slot":"7","payload_present":true,"blob_data_available":false}}""")
            .SetName("Payload attestation data");
    }

    [TestCaseSource(nameof(ServedRoutes))]
    public async Task Served_routes_decode_the_request_and_encode_the_api_result(HttpMethod method, string path, string? body, Action<IValidatorApis> arrange, string expected)
    {
        arrange(_api);

        using HttpResponseMessage response = await Send(method, path, body, consensusVersion: null);

        Assert.That(await ReadSuccessfulBodyAsync(response), Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> Submissions()
    {
        const string data = """{"slot":"7","index":"0","beacon_block_root":"0xcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd","source":{"epoch":"1","root":"0xcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd"},"target":{"epoch":"2","root":"0xcececececececececececececececececececececececececececececececece"}}""";
        foreach (bool refused in new[] { false, true })
        {
            foreach (bool ssz in new[] { false, true })
            {
                yield return new TestCaseData("/eth/v1/beacon/pool/payload_attestations", $$"""{"validator_index":"9","data":{"beacon_block_root":"{{Root}}","slot":"7","payload_present":true,"blob_data_available":false},"signature":"{{Signature}}"}""",
                    (Func<IValidatorApis, IReadOnlyList<SubmissionFailure>, Func<byte[][]>>)((api, failures) =>
                    {
                        byte[][] submitted = [];
                        api.SubmitPayloadAttestations(Arg.Do<IReadOnlyList<PayloadAttestationMessage>>(votes => submitted = [.. votes.Select(PayloadAttestationMessage.Encode)]), Arg.Any<CancellationToken>())
                            .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>(failures));
                        return () => submitted;
                    }),
                    PayloadAttestationMessage.Encode(new PayloadAttestationMessage { ValidatorIndex = 9, Data = PayloadVote(), Signature = Signature }), "Some payload attestations were not published.", refused, ssz)
                    .SetName($"Pool payload attestations as {(ssz ? "SSZ" : "JSON")}, {(refused ? "one refused" : "all published")}");
                yield return new TestCaseData("/eth/v2/beacon/pool/attestations", $$"""{"committee_index":"3","attester_index":"9","data":{{data}},"signature":"{{Signature}}"}""",
                    (Func<IValidatorApis, IReadOnlyList<SubmissionFailure>, Func<byte[][]>>)((api, failures) =>
                    {
                        byte[][] submitted = [];
                        api.SubmitAttestations(Arg.Do<IReadOnlyList<SingleAttestation>>(attestations => submitted = [.. attestations.Select(SingleAttestation.Encode)]), Arg.Any<CancellationToken>())
                            .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>(failures));
                        return () => submitted;
                    }),
                    SingleAttestation.Encode(new SingleAttestation { CommitteeIndex = 3, AttesterIndex = 9, Data = Data(), Signature = Signature }), "Some attestations were not published.", refused, ssz)
                    .SetName($"Pool attestations as {(ssz ? "SSZ" : "JSON")}, {(refused ? "one refused" : "all published")}");
            }
            yield return new TestCaseData("/eth/v2/validator/aggregate_and_proofs",
                $$"""{"message":{"aggregator_index":"9","aggregate":{"aggregation_bits":"0x0d","data":{{data}},"signature":"{{Signature}}","committee_bits":"0x0400000000000000"},"selection_proof":"{{OtherSignature}}"},"signature":"{{Signature}}"}""",
                (Func<IValidatorApis, IReadOnlyList<SubmissionFailure>, Func<byte[][]>>)((api, failures) =>
                {
                    byte[][] submitted = [];
                    api.SubmitAggregateAndProofs(Arg.Do<IReadOnlyList<SignedAggregateAndProof>>(aggregates => submitted = [.. aggregates.Select(SignedAggregateAndProof.Encode)]), Arg.Any<CancellationToken>())
                        .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>(failures));
                    return () => submitted;
                }),
                SignedAggregateAndProof.Encode(new SignedAggregateAndProof
                {
                    Message = new AggregateAndProof { AggregatorIndex = 9, Aggregate = Aggregate(), SelectionProof = OtherSignature },
                    Signature = Signature,
                }), "Some aggregates were not published.", refused, false)
                .SetName($"Aggregate and proofs, {(refused ? "one refused" : "all published")}");
            yield return new TestCaseData("/eth/v1/beacon/pool/sync_committees", $$"""{"slot":"7","beacon_block_root":"{{Root}}","validator_index":"9","signature":"{{Signature}}"}""",
                (Func<IValidatorApis, IReadOnlyList<SubmissionFailure>, Func<byte[][]>>)((api, failures) =>
                {
                    byte[][] submitted = [];
                    api.SubmitSyncCommitteeMessages(Arg.Do<IReadOnlyList<SyncCommitteeMessage>>(messages => submitted = [.. messages.Select(SyncCommitteeMessage.Encode)]), Arg.Any<CancellationToken>())
                        .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>(failures));
                    return () => submitted;
                }),
                SyncCommitteeMessage.Encode(new SyncCommitteeMessage { Slot = 7, BeaconBlockRoot = Root, ValidatorIndex = 9, Signature = Signature }), "Some sync committee messages were not published.", refused, false)
                .SetName($"Pool sync committee messages, {(refused ? "one refused" : "all published")}");
            yield return new TestCaseData("/eth/v1/validator/contribution_and_proofs",
                $$$"""{"message":{"aggregator_index":"9","selection_proof":"{{{OtherSignature}}}","contribution":{"slot":"7","beacon_block_root":"{{{Root}}}","subcommittee_index":"1","aggregation_bits":"0x05000000000000000000000000000000","signature":"{{{Signature}}}"}},"signature":"{{{Signature}}}"}""",
                (Func<IValidatorApis, IReadOnlyList<SubmissionFailure>, Func<byte[][]>>)((api, failures) =>
                {
                    byte[][] submitted = [];
                    api.SubmitContributionAndProofs(Arg.Do<IReadOnlyList<SignedContributionAndProof>>(contributions => submitted = [.. contributions.Select(SignedContributionAndProof.Encode)]), Arg.Any<CancellationToken>())
                        .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>(failures));
                    return () => submitted;
                }),
                SignedContributionAndProof.Encode(new SignedContributionAndProof
                {
                    Message = new ContributionAndProof { AggregatorIndex = 9, Contribution = Contribution(), SelectionProof = OtherSignature },
                    Signature = Signature,
                }), "Some contributions were not published.", refused, false)
                .SetName($"Contribution and proofs, {(refused ? "one refused" : "all published")}");
        }
    }

    [TestCaseSource(nameof(Submissions))]
    public async Task Submissions_are_decoded_and_the_refused_ones_reported_by_index(string path, string item, Func<IValidatorApis, IReadOnlyList<SubmissionFailure>, Func<byte[][]>> arrange,
        byte[] expected, string message, bool refused, bool ssz)
    {
        Func<byte[][]> submitted = arrange(_api, refused ? [new SubmissionFailure(1, "The signature is invalid.")] : []);

        using HttpResponseMessage response = ssz
            ? await Send(HttpMethod.Post, path, BytesContent([.. expected, .. expected], ContentNegotiation.OctetStream), consensusVersion: "gloas")
            : await Send(HttpMethod.Post, path, $"[{item},{item}]", consensusVersion: "gloas");

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((response.StatusCode, await response.Content.ReadAsStringAsync()), Is.EqualTo(refused
            ? (HttpStatusCode.BadRequest, $$"""{"code":400,"message":"{{message}}","failures":[{"index":1,"message":"The signature is invalid."}]}""")
            : (HttpStatusCode.OK, "")));
        Assert.That(submitted(), Is.EqualTo(new[] { expected, expected }));
    }

    [Test]
    public async Task Committee_subscriptions_are_decoded_and_passed_on()
    {
        IReadOnlyList<BeaconCommitteeSubscription> subscribed = [];
        IReadOnlyList<SyncCommitteeSubscription> syncSubscribed = [];
        _api.SubscribeToBeaconCommittees(Arg.Do<IReadOnlyList<BeaconCommitteeSubscription>>(subscriptions => subscribed = subscriptions), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        _api.SubscribeToSyncCommittees(Arg.Do<IReadOnlyList<SyncCommitteeSubscription>>(subscriptions => syncSubscribed = subscriptions), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        using HttpResponseMessage response = await Send(HttpMethod.Post, "/eth/v1/validator/beacon_committee_subscriptions",
            """[{"validator_index":"1","committee_index":"2","committees_at_slot":"3","slot":"4","is_aggregator":true},{"validator_index":"5","committee_index":"0","committees_at_slot":"1","slot":"6","is_aggregator":false}]""",
            consensusVersion: null);
        using HttpResponseMessage syncResponse = await Send(HttpMethod.Post, "/eth/v1/validator/sync_committee_subscriptions",
            """[{"validator_index":"1","sync_committee_indices":["0","130"],"until_epoch":"256"}]""", consensusVersion: null);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((response.StatusCode, syncResponse.StatusCode), Is.EqualTo((HttpStatusCode.OK, HttpStatusCode.OK)));
        Assert.That(subscribed, Is.EqualTo(new[] { new BeaconCommitteeSubscription(1, 2, 3, 4, IsAggregator: true), new BeaconCommitteeSubscription(5, 0, 1, 6, IsAggregator: false) }));
        Assert.That(syncSubscribed.Select(static subscription => (subscription.ValidatorIndex, subscription.SyncCommitteeIndices, subscription.UntilEpoch)),
            Is.EqualTo(new[] { (1UL, (IReadOnlyList<ulong>)[0UL, 130UL], 256UL) }));
    }

    [Test]
    public async Task Proposer_preparations_are_decoded_and_passed_on()
    {
        IReadOnlyList<ProposerPreparation> prepared = [];
        _api.PrepareBeaconProposers(Arg.Do<IReadOnlyList<ProposerPreparation>>(preparations => prepared = preparations), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        using HttpResponseMessage response = await Send(HttpMethod.Post, "/eth/v1/validator/prepare_beacon_proposer",
            """[{"validator_index":"1","fee_recipient":"0x00000000000000000000000000000000000000fe"},{"validator_index":"7","fee_recipient":"0xabababababababababababababababababababab"}]""", consensusVersion: null);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(prepared, Is.EqualTo(new[]
        {
            new ProposerPreparation(1, new Address(Bytes.FromHexString("0x00000000000000000000000000000000000000fe"))),
            new ProposerPreparation(7, new Address(Bytes.FromHexString("0xabababababababababababababababababababab"))),
        }));
    }

    /// <remarks>The produced block is published back as the validator client would sign it, so the JSON writer and reader and both SSZ containers must agree.</remarks>
    [Test]
    public async Task A_produced_block_round_trips_through_publication_in_either_encoding([Values] bool ssz, [Values] bool integrated)
    {
        BeaconBlock block = RichBlock(FuluSlot, Root).Message!;
        byte[][] blobs = [Enumerable.Repeat((byte)0x0b, Ckzg.BytesPerBlob).ToArray()];
        byte[][] proofs = [.. Enumerable.Range(0, Ckzg.CellsPerExtBlob).Select(static cell => Enumerable.Repeat((byte)cell, Ckzg.BytesPerProof).ToArray())];
        _api.ProduceBlock(FuluSlot, Signature, OtherRoot, Arg.Any<CancellationToken>()).Returns(new ValueTask<ProducedBlock>(new ProducedBlock(block, blobs, proofs, 7, 8)));
        SignedBlockContents? published = null;
        _api.PublishBlock(Arg.Do<SignedBlockContents>(contents => published = contents), Arg.Any<CancellationToken>()).Returns(new ValueTask<bool>(integrated));

        using HttpRequestMessage produce = new(HttpMethod.Get, $"/eth/v3/validator/blocks/{FuluSlot}?randao_reveal={Signature}&graffiti={OtherRoot}&builder_boost_factor=100");
        produce.Headers.Accept.ParseAdd(ssz ? "application/octet-stream" : "application/json");
        using HttpResponseMessage produced = await _host.Client.SendAsync(produce);
        byte[] producedBody = await produced.Content.ReadAsByteArrayAsync();
        (string, string, string, string) envelope = ssz ? ("fulu", "false", "7", "8") : JsonEnvelope(producedBody);
        using HttpRequestMessage publish = new(HttpMethod.Post, "/eth/v2/beacon/blocks") { Content = ssz ? SignedSsz(producedBody) : SignedJson(producedBody) };
        publish.Headers.Add("Eth-Consensus-Version", "fulu");
        using HttpResponseMessage publication = await _host.Client.SendAsync(publish);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((produced.StatusCode, publication.StatusCode), Is.EqualTo((HttpStatusCode.OK, integrated ? HttpStatusCode.OK : HttpStatusCode.Accepted)), "202 for a broadcast block that failed its import");
        Assert.That(new[] { "Eth-Consensus-Version", "Eth-Execution-Payload-Blinded", "Eth-Execution-Payload-Value", "Eth-Consensus-Block-Value" }.Select(name => produced.Headers.GetValues(name).Single()),
            Is.EqualTo(new[] { "fulu", "false", "7", "8" }));
        Assert.That(envelope, Is.EqualTo(("fulu", "false", "7", "8")));
        Assert.That(SignedBeaconBlock.Encode(published!.SignedBlock), Is.EqualTo(SignedBeaconBlock.Encode(new SignedBeaconBlock { Message = block, Signature = OtherSignature })));
        Assert.That((published.Blobs, published.KzgProofs), Is.EqualTo((blobs, proofs)));

        static (string, string, string, string) JsonEnvelope(byte[] body)
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement root = document.RootElement;
            return (root.GetProperty("version").GetString()!, root.GetProperty("execution_payload_blinded").GetBoolean() ? "true" : "false",
                root.GetProperty("execution_payload_value").GetString()!, root.GetProperty("consensus_block_value").GetString()!);
        }

        static HttpContent SignedJson(byte[] body)
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement data = document.RootElement.GetProperty("data");
            return new StringContent($$"""{"signed_block":{"message":{{data.GetProperty("block").GetRawText()}},"signature":"{{OtherSignature}}"},"kzg_proofs":{{data.GetProperty("kzg_proofs").GetRawText()}},"blobs":{{data.GetProperty("blobs").GetRawText()}}}""",
                Encoding.UTF8, "application/json");
        }

        static HttpContent SignedSsz(byte[] body)
        {
            BlockContentsWire.Decode(body, out BlockContentsWire contents);
            ByteArrayContent content = new(SignedBlockContentsWire.Encode(new SignedBlockContentsWire
            {
                SignedBlock = new SignedBeaconBlock { Message = contents.Block, Signature = OtherSignature },
                KzgProofs = contents.KzgProofs,
                Blobs = contents.Blobs,
            }));
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            return content;
        }
    }

    /// <remarks>As for the Fulu block above; with the payload left out, its envelope is fetched on its own and published without its blobs.</remarks>
    [Test]
    public async Task A_produced_gloas_block_and_envelope_round_trip_through_publication_in_either_encoding([Values] bool ssz, [Values] bool payloadIncluded)
    {
        BeaconBlockGloas block = BeaconApiGloasBlockTests.RichGloasBlock(GloasSlot, Root).Message!;
        Hash256 blockRoot = SszRoots.HashTreeRoot(block);
        ExecutionPayloadEnvelope envelope = BeaconApiGloasBlockTests.RichEnvelope(blockRoot, Root, GloasSlot).Message!;
        byte[][] blobs = [Enumerable.Repeat((byte)0x0b, Ckzg.BytesPerBlob).ToArray()];
        byte[][] proofs = [.. Enumerable.Range(0, Ckzg.CellsPerExtBlob).Select(static cell => Enumerable.Repeat((byte)cell, Ckzg.BytesPerProof).ToArray())];
        ProducedGloasBlock produced = new(block, envelope, blobs, proofs, 7, 8);
        _api.ProduceGloasBlock(GloasSlot, Signature, OtherRoot, Arg.Any<CancellationToken>()).Returns(new ValueTask<ProducedGloasBlock>(produced));
        _api.GetProducedBlock(blockRoot).Returns(produced);
        SignedBeaconBlockGloas? publishedBlock = null;
        SignedExecutionPayloadEnvelope? publishedEnvelope = null;
        IReadOnlyList<byte[]>? publishedBlobs = null, publishedProofs = null;
        _api.PublishGloasBlock(Arg.Do<SignedBeaconBlockGloas>(signed => publishedBlock = signed), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);
        _api.PublishExecutionPayloadEnvelope(Arg.Do<SignedExecutionPayloadEnvelope>(signed => publishedEnvelope = signed), Arg.Do<IReadOnlyList<byte[]>>(sent => publishedBlobs = sent),
            Arg.Do<IReadOnlyList<byte[]>>(sent => publishedProofs = sent), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        HttpContent builderConfig = ssz ? BytesContent([.. new byte[16], 20, 0, 0, 0], ContentNegotiation.OctetStream) : Json(BuilderConfig);
        using HttpResponseMessage production = await SendGloas(HttpMethod.Post, $"/eth/v4/validator/blocks/{GloasSlot}?randao_reveal={Signature}&graffiti={OtherRoot}&include_payload={(payloadIncluded ? "true" : "false")}", builderConfig);
        byte[] body = await production.Content.ReadAsByteArrayAsync();
        using HttpResponseMessage envelopeResponse = await SendGloas(HttpMethod.Get, $"/eth/v1/validator/execution_payload_envelopes/{GloasSlot}/{blockRoot}", null);
        byte[] envelopeBody = await envelopeResponse.Content.ReadAsByteArrayAsync();
        (HttpContent signedBlock, HttpContent signedEnvelope) = ssz ? SignSsz() : SignJson();
        using HttpResponseMessage blockPublication = await SendGloas(HttpMethod.Post, "/eth/v2/beacon/blocks", signedBlock);
        using HttpResponseMessage envelopePublication = await SendGloas(HttpMethod.Post, "/eth/v1/beacon/execution_payload_envelopes", signedEnvelope);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(new[] { production, envelopeResponse, blockPublication, envelopePublication }.Select(static response => response.StatusCode), Is.All.EqualTo(HttpStatusCode.OK));
        Assert.That(new[] { "Eth-Consensus-Version", "Eth-Execution-Payload-Included", "Eth-Execution-Payload-Value", "Eth-Consensus-Block-Value" }.Select(name => production.Headers.GetValues(name).Single()),
            Is.EqualTo(new[] { "gloas", payloadIncluded ? "true" : "false", "7", "8" }));
        Assert.That(SignedBeaconBlockGloas.Encode(publishedBlock!), Is.EqualTo(SignedBeaconBlockGloas.Encode(new SignedBeaconBlockGloas { Message = block, Signature = OtherSignature })));
        Assert.That(SignedExecutionPayloadEnvelope.Encode(publishedEnvelope!), Is.EqualTo(SignedExecutionPayloadEnvelope.Encode(new SignedExecutionPayloadEnvelope { Message = envelope, Signature = OtherSignature })));
        Assert.That((publishedBlobs, publishedProofs), Is.EqualTo((blobs, proofs)));

        async Task<HttpResponseMessage> SendGloas(HttpMethod method, string path, HttpContent? content)
        {
            using HttpRequestMessage request = new(method, path) { Content = content };
            request.Headers.Accept.ParseAdd(ssz ? "application/octet-stream" : "application/json");
            request.Headers.Add("Eth-Consensus-Version", "gloas");
            request.Headers.Add("Eth-Blob-Data-Included", payloadIncluded ? "true" : "false");
            return await _host.Client.SendAsync(request);
        }

        (HttpContent Block, HttpContent Envelope) SignJson()
        {
            using JsonDocument document = JsonDocument.Parse(body);
            JsonElement data = document.RootElement.GetProperty("data");
            using JsonDocument envelopeDocument = JsonDocument.Parse(envelopeBody);
            string envelopeAlone = $$"""{"message":{{envelopeDocument.RootElement.GetProperty("data").GetRawText()}},"signature":"{{OtherSignature}}"}""";
            if (!payloadIncluded) return (Json($$"""{"message":{{data.GetRawText()}},"signature":"{{OtherSignature}}"}"""), Json(envelopeAlone));
            return (Json($$"""{"message":{{data.GetProperty("block").GetRawText()}},"signature":"{{OtherSignature}}"}"""),
                Json($$"""{"signed_execution_payload_envelope":{"message":{{data.GetProperty("execution_payload_envelope").GetRawText()}},"signature":"{{OtherSignature}}"},"kzg_proofs":{{data.GetProperty("kzg_proofs").GetRawText()}},"blobs":{{data.GetProperty("blobs").GetRawText()}}}"""));
        }

        (HttpContent Block, HttpContent Envelope) SignSsz()
        {
            if (!payloadIncluded)
            {
                BeaconBlockGloas.Decode(body, out BeaconBlockGloas blockAlone);
                ExecutionPayloadEnvelope.Decode(envelopeBody, out ExecutionPayloadEnvelope envelopeAlone);
                return (SignedBlock(blockAlone), BytesContent(SignedExecutionPayloadEnvelope.Encode(Signed(envelopeAlone)), ContentNegotiation.OctetStream));
            }

            GloasBlockContentsWire.Decode(body, out GloasBlockContentsWire contents);
            return (SignedBlock(contents.Block!), BytesContent(SignedExecutionPayloadEnvelopeContentsWire.Encode(new SignedExecutionPayloadEnvelopeContentsWire
            {
                SignedExecutionPayloadEnvelope = Signed(contents.ExecutionPayloadEnvelope!),
                KzgProofs = contents.KzgProofs,
                Blobs = contents.Blobs,
            }), ContentNegotiation.OctetStream));
        }

        static HttpContent Json(string json) => new StringContent(json, Encoding.UTF8, "application/json");
        static HttpContent SignedBlock(BeaconBlockGloas message) => BytesContent(SignedBeaconBlockGloas.Encode(new SignedBeaconBlockGloas { Message = message, Signature = OtherSignature }), ContentNegotiation.OctetStream);
        static SignedExecutionPayloadEnvelope Signed(ExecutionPayloadEnvelope message) => new() { Message = message, Signature = OtherSignature };
    }

    [Test]
    public async Task An_envelope_the_node_did_not_build_is_not_found()
    {
        using HttpResponseMessage response = await _host.Client.GetAsync($"/eth/v1/validator/execution_payload_envelopes/{GloasSlot}/{Root}");

        await AssertErrorAsync(response, HttpStatusCode.NotFound);
    }

    private const string BuilderConfig = """{"min_bid":"0","builder_boost_factor":"0","builders":[]}""";
    private const string ProduceGloasPath = "/eth/v4/validator/blocks/1?randao_reveal=0x" + SignatureDigits + "&include_payload=true";
    private const string SignatureDigits = "a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a0";

    [Test]
    public async Task Pool_attestations_submit_valid_items_and_report_original_failure_indices([Values] bool refused)
    {
        IReadOnlyList<SingleAttestation> submitted = [];
        _api.SubmitAttestations(Arg.Do<IReadOnlyList<SingleAttestation>>(attestations => submitted = attestations), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>(refused ? [new SubmissionFailure(1, "The signature is invalid.")] : []));
        string attestation = AttestationJson();

        using HttpResponseMessage response = await Send(HttpMethod.Post, "/eth/v2/beacon/pool/attestations", $"[null,{attestation},{{}},{AttestationJson(10)},{AttestationJson(11)}]", consensusVersion: "fulu");

        string submissionFailure = refused ? """,{"index":3,"message":"The signature is invalid."}""" : "";
        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That((response.StatusCode, await response.Content.ReadAsStringAsync()), Is.EqualTo((HttpStatusCode.BadRequest,
            $$"""{"code":400,"message":"Some attestations were not published.","failures":[{"index":0,"message":"Attestation 0 is malformed."},{"index":2,"message":"Attestation 2 is malformed."}{{submissionFailure}}]}""")));
        Assert.That(submitted.Select(item => (item.CommitteeIndex, item.AttesterIndex, item.Data!.Slot)), Is.EqualTo(new[] { (3UL, 9UL, 7UL), (3UL, 10UL, 7UL), (3UL, 11UL, 7UL) }));
    }

    [Test]
    public async Task Oversized_attestation_batches_are_rejected_before_parsing_or_submission()
    {
        string attestation = AttestationJson();
        string body = "[" + string.Join(",", Enumerable.Range(0, 129).Select(i => i % 2 == 0 ? "null" : attestation)) + "]";

        using HttpResponseMessage response = await Send(HttpMethod.Post, "/eth/v2/beacon/pool/attestations", body, consensusVersion: "fulu");

        await AssertErrorAsync(response, HttpStatusCode.BadRequest);
        Assert.That(_api.ReceivedCalls(), Is.Empty);
    }

    [Test]
    public async Task Attestation_batch_at_the_item_limit_is_submitted()
    {
        int submittedCount = 0;
        _api.SubmitAttestations(Arg.Do<IReadOnlyList<SingleAttestation>>(items => submittedCount = items.Count), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IReadOnlyList<SubmissionFailure>>([]));
        string body = "[" + string.Join(",", Enumerable.Repeat(AttestationJson(), 128)) + "]";

        using HttpResponseMessage response = await Send(HttpMethod.Post, "/eth/v2/beacon/pool/attestations", body, consensusVersion: "fulu");

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(submittedCount, Is.EqualTo(128));
    }

    private static IEnumerable<TestCaseData> SszRoutes()
    {
        byte[] data = new byte[128];
        data[0] = 7;
        data.AsSpan(16, 32).Fill(0xcd);
        data[48] = 1;
        data.AsSpan(56, 32).Fill(0xcd);
        data[88] = 2;
        data.AsSpan(96, 32).Fill(0xce);
        yield return new TestCaseData("/eth/v1/validator/attestation_data?slot=7",
            (Action<IValidatorApis>)(api => api.ProduceAttestationData(7, 0, Arg.Any<CancellationToken>()).Returns(new ValueTask<AttestationData>(Data()))), data, null)
            .SetName("Attestation data as SSZ");
        yield return new TestCaseData($"/eth/v2/validator/aggregate_attestation?attestation_data_root={OtherRoot}&slot={FuluSlot}&committee_index=2",
            (Action<IValidatorApis>)(api => api.GetAggregateAttestation(FuluSlot, OtherRoot, 2, Arg.Any<CancellationToken>()).Returns(new ValueTask<Attestation>(Aggregate()))),
            Attestation.Encode(Aggregate()), "fulu")
            .SetName("Aggregate attestation as SSZ, versioned by the fork of its slot");
        yield return new TestCaseData($"/eth/v2/validator/aggregate_attestation?attestation_data_root={OtherRoot}&slot={GloasSlot}&committee_index=2",
            (Action<IValidatorApis>)(api => api.GetAggregateAttestation(GloasSlot, OtherRoot, 2, Arg.Any<CancellationToken>()).Returns(new ValueTask<Attestation>(Aggregate()))),
            AttestationGloas.Encode(AttestationGloas.From(Aggregate())), "gloas")
            .SetName("Gloas aggregate attestation as SSZ, in the Gloas container");
        yield return new TestCaseData("/eth/v1/validator/payload_attestation_data?slot=7",
            (Action<IValidatorApis>)(api => api.ProducePayloadAttestationData(7, Arg.Any<CancellationToken>()).Returns(new ValueTask<PayloadAttestationData?>(PayloadVote()))),
            PayloadAttestationData.Encode(PayloadVote()), "gloas")
            .SetName("Payload attestation data as SSZ");
    }

    [TestCaseSource(nameof(SszRoutes))]
    public async Task Routes_serving_ssz_answer_a_request_for_it(string path, Action<IValidatorApis> arrange, byte[] expected, string? consensusVersion)
    {
        arrange(_api);
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        request.Headers.Accept.ParseAdd(ContentNegotiation.OctetStream);

        using HttpResponseMessage response = await _host.Client.SendAsync(request);

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo(ContentNegotiation.OctetStream));
        Assert.That(await response.Content.ReadAsByteArrayAsync(), Is.EqualTo(expected));
        Assert.That(response.Headers.TryGetValues(ResponseEnvelope.ConsensusVersionHeader, out IEnumerable<string>? version) ? version.Single() : null, Is.EqualTo(consensusVersion));
    }

    [Test]
    public async Task Payload_attestation_data_of_a_slot_without_a_block_is_answered_with_no_content()
    {
        _api.ProducePayloadAttestationData(7, Arg.Any<CancellationToken>()).Returns(new ValueTask<PayloadAttestationData?>((PayloadAttestationData?)null));

        using HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/validator/payload_attestation_data?slot=7");

        Assert.That((response.StatusCode, await response.Content.ReadAsStringAsync()), Is.EqualTo((HttpStatusCode.NoContent, "")));
    }

    [Test]
    public async Task Legacy_proposer_duties_are_not_aliased_to_the_v2_dependent_root()
    {
        using HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/validator/duties/proposer/5");

        await AssertErrorAsync(response, HttpStatusCode.NotImplemented);
        Assert.That(_api.ReceivedCalls(), Is.Empty);
    }

    [TestCase("POST", "/eth/v1/validator/duties/attester/5", "[]", null, TestName = "Attester duties without validator indices")]
    [TestCase("POST", "/eth/v1/validator/duties/sync/5", "[]", null, TestName = "Sync duties without validator indices")]
    [TestCase("POST", "/eth/v1/validator/duties/attester/x", """["1"]""", null, TestName = "An epoch that is not a uint64")]
    [TestCase("POST", "/eth/v1/validator/duties/attester/5", """["-1"]""", null, TestName = "A validator index that is not a uint64")]
    [TestCase("POST", "/eth/v1/validator/duties/attester/5", """["18446744073709551616"]""", null, TestName = "A validator index that overflows uint64")]
    [TestCase("POST", "/eth/v1/validator/duties/sync/5", """["0x1"]""", null, TestName = "A hexadecimal validator index")]
    [TestCase("GET", "/eth/v1/validator/attestation_data", null, null, TestName = "Attestation data without a slot")]
    [TestCase("GET", "/eth/v1/validator/attestation_data?slot=1&committee_index=x", null, null, TestName = "Attestation data with a committee index that is not a uint64")]
    [TestCase("POST", "/eth/v2/beacon/pool/attestations", "[]", null, TestName = "Attestations without a consensus version")]
    [TestCase("POST", "/eth/v2/beacon/pool/attestations", "[]", "deneb", TestName = "Attestations of a fork before SingleAttestation")]
    [TestCase("POST", "/eth/v2/beacon/pool/attestations", """[{"committee_index":"1"}]""", "fulu", TestName = "An attestation missing its fields")]
    [TestCase("POST", "/eth/v1/validator/beacon_committee_subscriptions", """[{"validator_index":"1","slot":"4"}]""", null, TestName = "A committee subscription missing its fields")]
    [TestCase("POST", "/eth/v1/validator/beacon_committee_subscriptions", """[{"validator_index":"1","committee_index":"2","committees_at_slot":"3","slot":"4"}]""", null, TestName = "A committee subscription missing is_aggregator")]
    [TestCase("GET", "/eth/v2/validator/aggregate_attestation?slot=1&committee_index=0", null, null, TestName = "An aggregate attestation without a data root")]
    [TestCase("GET", "/eth/v2/validator/aggregate_attestation?attestation_data_root=0xcd&slot=1&committee_index=0", null, null, TestName = "An aggregate attestation with a short data root")]
    [TestCase("POST", "/eth/v2/validator/aggregate_and_proofs", "[]", null, TestName = "Aggregates without a consensus version")]
    [TestCase("POST", "/eth/v2/validator/aggregate_and_proofs", """[{"message":{"aggregator_index":"1"},"signature":"0x00"}]""", "fulu", TestName = "An aggregate missing its fields")]
    [TestCase("POST", "/eth/v1/validator/sync_committee_subscriptions", """[{"validator_index":"1","sync_committee_indices":["x"],"until_epoch":"1"}]""", null, TestName = "A sync committee subscription with an index that is not a uint64")]
    [TestCase("POST", "/eth/v1/beacon/pool/sync_committees", """[{"slot":"1"}]""", null, TestName = "A sync committee message missing its fields")]
    [TestCase("GET", "/eth/v1/validator/sync_committee_contribution?slot=1&subcommittee_index=0", null, null, TestName = "A sync committee contribution without a block root")]
    [TestCase("POST", "/eth/v1/validator/contribution_and_proofs", """[{"message":{"aggregator_index":"1","selection_proof":"0x00","contribution":{"slot":"1"}},"signature":"0x00"}]""", null, TestName = "A contribution missing its fields")]
    [TestCase("POST", "/eth/v1/validator/prepare_beacon_proposer", """[{"validator_index":"1","fee_recipient":"0x00fe"}]""", null, TestName = "A preparation with a short fee recipient")]
    [TestCase("POST", "/eth/v1/validator/prepare_beacon_proposer", """[{"validator_index":"1","fee_recipient":"0x00000000000000000000000000000000000000f"}]""", null, TestName = "A preparation with a fee recipient one hex digit short")]
    [TestCase("POST", "/eth/v1/validator/duties/ptc/5", "[]", null, TestName = "PTC duties without validator indices")]
    [TestCase("GET", "/eth/v1/validator/payload_attestation_data", null, null, TestName = "Payload attestation data without a slot")]
    [TestCase("POST", "/eth/v1/beacon/pool/payload_attestations", "[]", "fulu", TestName = "Payload attestations of a fork before Gloas")]
    [TestCase("POST", "/eth/v1/beacon/pool/payload_attestations", """[{"validator_index":"9","data":{"beacon_block_root":"0xcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcdcd","slot":"7","payload_present":true},"signature":"0x00"}]""", "gloas", TestName = "A payload attestation missing blob_data_available")]
    [TestCase("GET", "/eth/v3/validator/blocks/1", null, null, TestName = "A block without a randao reveal")]
    [TestCase("GET", "/eth/v3/validator/blocks/x?randao_reveal=0x00", null, null, TestName = "A block of a slot that is not a uint64")]
    [TestCase("POST", "/eth/v2/beacon/blocks", "{}", null, TestName = "A published block without a consensus version")]
    [TestCase("POST", "/eth/v2/beacon/blocks", "{}", "electra", TestName = "A published block of a fork before Fulu")]
    [TestCase("POST", "/eth/v2/beacon/blocks?broadcast_validation=consensus", "{}", "fulu", TestName = "A published block asking for consensus broadcast validation")]
    [TestCase("POST", "/eth/v2/beacon/blocks", """{"signed_block":{"message":{"slot":"1"}},"kzg_proofs":[],"blobs":[]}""", "fulu", TestName = "A published block missing its fields")]
    [TestCase("POST", "/eth/v2/beacon/blocks", """{"message":{"slot":"1"},"signature":"0x00"}""", "gloas", TestName = "A published Gloas block missing its fields")]
    [TestCase("POST", ProduceGloasPath, BuilderConfig, "fulu", TestName = "A v4 block of a fork before Gloas")]
    [TestCase("POST", ProduceGloasPath, "{}", "gloas", TestName = "A v4 block with a builder config missing its fields")]
    [TestCase("POST", "/eth/v4/validator/blocks/1?include_payload=true", BuilderConfig, "gloas", TestName = "A v4 block without a randao reveal")]
    [TestCase("POST", "/eth/v4/validator/blocks/1?randao_reveal=0x" + SignatureDigits, BuilderConfig, "gloas", TestName = "A v4 block without include_payload")]
    [TestCase("GET", "/eth/v1/validator/execution_payload_envelopes/1/0xcd", null, null, TestName = "An envelope of a short block root")]
    [TestCase("POST", "/eth/v1/beacon/execution_payload_envelopes", "{}", "gloas", TestName = "A published envelope not saying whether it has its blobs")]
    public async Task Malformed_requests_are_refused_before_the_api_is_called(string method, string path, string? body, string? consensusVersion)
    {
        using HttpResponseMessage response = await Send(new HttpMethod(method), path, body, consensusVersion);

        await AssertErrorAsync(response, HttpStatusCode.BadRequest);
        Assert.That(_api.ReceivedCalls(), Is.Empty);
    }

    [TestCase("/eth/v2/beacon/pool/attestations", ContentNegotiation.OctetStream, 0, HttpStatusCode.OK, TestName = "An empty SSZ list of attestations")]
    [TestCase("/eth/v2/beacon/pool/attestations", ContentNegotiation.OctetStream, 239, HttpStatusCode.BadRequest, TestName = "SSZ that is not a whole number of attestations")]
    [TestCase("/eth/v2/beacon/pool/attestations", ContentNegotiation.OctetStream, 129 * 240, HttpStatusCode.BadRequest, TestName = "More SSZ attestations than a request may carry")]
    [TestCase("/eth/v2/beacon/pool/attestations", "text/plain", 240, HttpStatusCode.UnsupportedMediaType, TestName = "Attestations neither as JSON nor as SSZ")]
    [TestCase("/eth/v1/validator/duties/attester/5", ContentNegotiation.OctetStream, 8, HttpStatusCode.UnsupportedMediaType, TestName = "SSZ to a route whose body is JSON only")]
    public async Task Request_bodies_with_nothing_to_submit_are_answered_without_calling_the_api(string path, string contentType, int length, HttpStatusCode expected)
    {
        using HttpResponseMessage response = await Send(HttpMethod.Post, path, BytesContent(new byte[length], contentType), consensusVersion: "fulu");

        using IDisposable scope = Assert.EnterMultipleScope();
        Assert.That(response.StatusCode, Is.EqualTo(expected));
        Assert.That(_api.ReceivedCalls(), Is.Empty);
    }

    [TestCase(BeaconNodeApiError.InvalidRequest, HttpStatusCode.BadRequest)]
    [TestCase(BeaconNodeApiError.NotFound, HttpStatusCode.NotFound)]
    [TestCase(BeaconNodeApiError.NotSupported, HttpStatusCode.NotImplemented)]
    [TestCase(BeaconNodeApiError.NotReady, HttpStatusCode.ServiceUnavailable)]
    public async Task Api_refusals_answer_with_their_status_and_message(BeaconNodeApiError error, HttpStatusCode expected)
    {
        _api.GetProposerDuties(5, Arg.Any<CancellationToken>()).Throws(new BeaconNodeApiException(error, "refused for the test"));

        using HttpResponseMessage response = await _host.Client.GetAsync("/eth/v2/validator/duties/proposer/5");

        Assert.That((response.StatusCode, await response.Content.ReadAsStringAsync()), Is.EqualTo((expected, $$"""{"code":{{(int)expected}},"message":"refused for the test"}""")));
    }

    private static readonly ulong FuluSlot = BeaconChainSpec.Mainnet.FuluForkEpoch * BeaconChainSpec.Mainnet.SlotsPerEpoch;
    private static readonly ulong GloasSlot = FuluSlot + 10 * BeaconChainSpec.Mainnet.SlotsPerEpoch;
    private static readonly BlsSignature OtherSignature = FilledSignature(0xf0);

    /// <summary>An aggregate of committee 2, whose members 0 and 2 of 3 attested.</summary>
    private static Attestation Aggregate() => new()
    {
        AggregationBits = new BitArray(3) { [0] = true, [2] = true },
        Data = Data(),
        Signature = Signature,
        CommitteeBits = new BitArray(64) { [2] = true },
    };

    /// <summary>A contribution of subcommittee 1, whose members 0 and 2 signed.</summary>
    private static PayloadAttestationData PayloadVote() => new() { BeaconBlockRoot = Root, Slot = 7, PayloadPresent = true, BlobDataAvailable = false };

    private static SyncCommitteeContribution Contribution() => new()
    {
        Slot = 7,
        BeaconBlockRoot = Root,
        SubcommitteeIndex = 1,
        AggregationBits = new BitArray(SyncCommitteeContribution.SubcommitteeSize) { [0] = true, [2] = true },
        Signature = Signature,
    };

    private static string AttestationJson(ulong attesterIndex = 9) =>
        $$$"""{"committee_index":"3","attester_index":"{{{attesterIndex}}}","data":{"slot":"7","index":"0","beacon_block_root":"{{{Root}}}","source":{"epoch":"1","root":"{{{Root}}}"},"target":{"epoch":"2","root":"{{{OtherRoot}}}"}},"signature":"{{{Signature}}}"}""";

    private static AttestationData Data() => new()
    {
        Slot = 7,
        BeaconBlockRoot = Root,
        Source = new Checkpoint { Epoch = 1, Root = Root },
        Target = new Checkpoint { Epoch = 2, Root = OtherRoot },
    };

    private static ByteArrayContent BytesContent(byte[] body, string contentType) => new(body) { Headers = { ContentType = new MediaTypeHeaderValue(contentType) } };

    private Task<HttpResponseMessage> Send(HttpMethod method, string path, string? body, string? consensusVersion) =>
        Send(method, path, body is null ? null : new StringContent(body, Encoding.UTF8, "application/json"), consensusVersion);

    private async Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? content, string? consensusVersion)
    {
        using HttpRequestMessage request = new(method, path) { Content = content };
        if (consensusVersion is not null) request.Headers.Add("Eth-Consensus-Version", consensusVersion);
        return await _host.Client.SendAsync(request);
    }
}
