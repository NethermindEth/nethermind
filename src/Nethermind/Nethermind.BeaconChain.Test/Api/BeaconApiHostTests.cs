// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Autofac;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.BeaconChain.Api;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Test.Engine;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Core.Crypto;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using static Nethermind.BeaconChain.Test.Api.BeaconApiTestHost;
using NSubstitute;

namespace Nethermind.BeaconChain.Test.Api;

public class BeaconApiHostTests : BeaconApiFixture
{
    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;

    private NoOpEngineDriver _engine = null!;

    private static readonly string[] Routes =
    [
        "GET /eth/v1/beacon/blobs/{blockId} ssz+json",
        "GET /eth/v1/beacon/blocks/{blockId}/root json",
        "GET /eth/v1/beacon/execution_payload_envelopes/{blockId} ssz+json",
        "GET /eth/v1/beacon/genesis json",
        "GET /eth/v1/beacon/headers json",
        "GET /eth/v1/beacon/headers/{blockId} json",
        "GET /eth/v1/beacon/states/{stateId}/committees json",
        "GET /eth/v1/beacon/states/{stateId}/finality_checkpoints json",
        "GET /eth/v1/beacon/states/{stateId}/fork json",
        "GET /eth/v1/beacon/states/{stateId}/pending_consolidations ssz+json",
        "GET /eth/v1/beacon/states/{stateId}/pending_deposits ssz+json",
        "GET /eth/v1/beacon/states/{stateId}/pending_partial_withdrawals ssz+json",
        "GET /eth/v1/beacon/states/{stateId}/proposer_lookahead ssz+json",
        "GET /eth/v1/beacon/states/{stateId}/randao json",
        "GET /eth/v1/beacon/states/{stateId}/root json",
        "GET /eth/v1/beacon/states/{stateId}/sync_committees json",
        "GET /eth/v1/beacon/states/{stateId}/validator_balances json",
        "GET /eth/v1/beacon/states/{stateId}/validators json",
        "GET /eth/v1/beacon/states/{stateId}/validators/{validatorId} json",
        "GET /eth/v1/config/deposit_contract json",
        "GET /eth/v1/config/fork_schedule json",
        "GET /eth/v1/config/spec json",
        "GET /eth/v1/debug/beacon/fork_choice json",
        "GET /eth/v1/debug/fork_choice json",
        "GET /eth/v1/events none",
        "GET /eth/v1/node/health none",
        "GET /eth/v1/node/identity json",
        "GET /eth/v1/node/peer_count json",
        "GET /eth/v1/node/peers json",
        "GET /eth/v1/node/peers/{peerId} json",
        "GET /eth/v1/node/syncing json",
        "GET /eth/v1/node/version json",
        "GET /eth/v1/validator/attestation_data ssz+json",
        "GET /eth/v1/validator/execution_payload_envelopes/{slot}/{beacon_block_root} ssz+json",
        "GET /eth/v1/validator/payload_attestation_data ssz+json",
        "GET /eth/v1/validator/sync_committee_contribution json",
        "GET /eth/v1/validator/{**path} none",
        "GET /eth/v2/beacon/blocks/{blockId} ssz+json",
        "GET /eth/v2/beacon/blocks/{blockId}/attestations json",
        "GET /eth/v2/debug/beacon/states/{stateId} ssz+json",
        "GET /eth/v2/validator/aggregate_attestation ssz+json",
        "GET /eth/v2/validator/duties/proposer/{epoch} json",
        "GET /eth/v3/validator/blocks/{slot} ssz+json",
        "POST /eth/v1/beacon/execution_payload_envelopes none",
        "POST /eth/v1/beacon/pool/payload_attestations json body:*/* ssz-body",
        "POST /eth/v1/beacon/pool/sync_committees json body:*/*",
        "POST /eth/v1/beacon/states/{stateId}/validator_balances json body:*/*",
        "POST /eth/v1/beacon/states/{stateId}/validator_identities ssz+json body:*/*",
        "POST /eth/v1/beacon/states/{stateId}/validators json body:*/*",
        "POST /eth/v1/validator/beacon_committee_subscriptions json body:*/*",
        "POST /eth/v1/validator/contribution_and_proofs json body:*/*",
        "POST /eth/v1/validator/duties/attester/{epoch} json body:*/*",
        "POST /eth/v1/validator/duties/ptc/{epoch} json body:*/*",
        "POST /eth/v1/validator/duties/sync/{epoch} json body:*/*",
        "POST /eth/v1/validator/prepare_beacon_proposer json body:*/*",
        "POST /eth/v1/validator/sync_committee_subscriptions json body:*/*",
        "POST /eth/v1/validator/{**path} none",
        "POST /eth/v2/beacon/blocks none",
        "POST /eth/v2/beacon/pool/attestations json body:*/* ssz-body",
        "POST /eth/v2/validator/aggregate_and_proofs json body:*/*",
        "POST /eth/v4/validator/blocks/{slot} none",
    ];

    /// <summary>A handler that is not public, lacks its attribute or whose service is not mapped is otherwise only a 404.</summary>
    [Test]
    public async Task Every_handler_is_mapped_with_the_formats_and_body_it_declares()
    {
        WebApplicationBuilder builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.Services.AddRoutingCore();
        await using WebApplication app = builder.Build();
        BeaconApiHost.MapRoutes(app);

        IEnumerable<string> mapped =
            from endpoint in ((IEndpointRouteBuilder)app).DataSources.SelectMany(static source => source.Endpoints).Cast<RouteEndpoint>()
            let formats = endpoint.Metadata.GetMetadata<NegotiatedAttribute>() switch { null => "none", { Ssz: true } => "ssz+json", _ => "json" }
            let body = endpoint.Metadata.GetMetadata<IAcceptsMetadata>() is { } accepts ? $" body:{string.Join(',', accepts.ContentTypes)}" : ""
            let sszBody = endpoint.Metadata.GetMetadata<NegotiatedAttribute>() is { SszBody: true } ? " ssz-body" : ""
            from method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? []
            select $"{method} {endpoint.RoutePattern.RawText} {formats}{body}{sszBody}";
        Assert.That(mapped, Is.EquivalentTo(Routes));
    }

    [TestCase("Host", "attacker.example", HttpStatusCode.BadRequest)]
    [TestCase("Origin", "https://attacker.example", HttpStatusCode.Forbidden)]
    [TestCase("Origin", "null", HttpStatusCode.Forbidden)]
    [TestCase("Sec-Fetch-Site", "cross-site", HttpStatusCode.Forbidden)]
    [TestCase("Sec-Fetch-Site", "same-site", HttpStatusCode.Forbidden)]
    public async Task Loopback_rejects_rebinding_and_cross_origin_requests(string header, string value, HttpStatusCode expected)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/eth/v1/node/version");
        request.Headers.Add(header, value);
        using HttpResponseMessage response = await _host.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(expected));
    }

    [Test]
    public async Task Loopback_accepts_same_origin_requests([Values] bool localhost)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/eth/v1/node/version");
        Uri baseAddress = _host.Client.BaseAddress!;
        request.Headers.Host = $"{(localhost ? "localhost" : baseAddress.Host)}:{baseAddress.Port}";
        request.Headers.Add("Origin", $"http://{request.Headers.Host}");
        request.Headers.Add("Sec-Fetch-Site", "same-origin");
        using HttpResponseMessage response = await _host.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Stopping_the_driver_closes_live_event_streams(
        [Values("topics=head", "topics=head&topics=finalized_checkpoint")] string query)
    {
        using IContainer container = BeaconChainTestContainer.Builder().Build();
        BeaconChainService driver = container.Resolve<BeaconChainService>();
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, driver: driver);
        using HttpResponseMessage response = await host.Client.GetAsync($"/eth/v1/events?{query}", HttpCompletionOption.ResponseHeadersRead);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using System.IO.Stream events = await response.Content.ReadAsStreamAsync();

        driver.Stop();

        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(10));
        Assert.That(await events.ReadAsync(new byte[1], deadline.Token), Is.Zero);
    }

    [OneTimeSetUp]
    public async Task StartHost()
    {
        _engine = new NoOpEngineDriver();
        _host = await BeaconApiTestHost.StartAsync(Spec, engine: _engine, forkAwareStore: false);
        _host.Client.Timeout = TimeSpan.FromSeconds(100);
    }

    [SetUp]
    public void ResetSharedState()
    {
        _host.StatusHolder.CurrentStatus = new StatusMessageV2 { ForkDigest = [], FinalizedRoot = Hash256.Zero, HeadRoot = Hash256.Zero };
        _host.StatusHolder.JustifiedRoot = Hash256.Zero;
        _host.StatusHolder.ExecutionInSync = false;
        _engine.IsAvailable = true;
        _host.Timestamper.Set(DateTimeOffset.FromUnixTimeSeconds((long)Spec.GenesisTime).UtcDateTime);
    }

    [TestCase("/eth/v1/node/health", HttpStatusCode.ServiceUnavailable, TestName = "Health_reports_503_before_any_head_is_known")]
    [TestCase("/eth/v1/node/peers/QmT78zSuBmuS4z925WZfrqQ1EFh5GHW9V4FjHkSBu7Q5yJ", HttpStatusCode.NotFound, TestName = "PeerById_is_404_for_a_valid_id_when_no_peer_manager_is_registered")]
    public async Task Missing_node_services_report_the_published_status(string endpoint, HttpStatusCode expected)
    {
        HttpResponseMessage response = await _host.Client.GetAsync(endpoint);
        Assert.That(response.StatusCode, Is.EqualTo(expected));
    }

    [TestCase(0, false)]
    [TestCase(2, false)]
    [TestCase(32, false)]
    [TestCase(33, true)]
    [TestCase(100, true)]
    public async Task Health_and_syncing_count_a_head_within_an_epoch_of_the_wall_clock_as_caught_up(int distance, bool syncing)
    {
        Hash256 root = TestRoot(1);
        _host.StatusHolder.ExecutionInSync = true;
        _host.StatusHolder.CurrentStatus = new StatusMessageV2 { ForkDigest = [], FinalizedRoot = root, HeadRoot = root, HeadSlot = _host.Clock.CurrentSlot };
        _host.Timestamper.Add(TimeSpan.FromSeconds(Spec.SecondsPerSlot * (ulong)distance));

        using HttpResponseMessage health = await _host.Client.GetAsync("/eth/v1/node/health");
        using HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/node/syncing");
        using JsonDocument body = await ReadJsonAsync(response);
        JsonElement data = body.RootElement.GetProperty("data");
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(Spec.SlotsPerEpoch, Is.EqualTo(32));
        Assert.That(health.StatusCode, Is.EqualTo(syncing ? (HttpStatusCode)206 : HttpStatusCode.OK));
        Assert.That(data.GetProperty("sync_distance").GetString(), Is.EqualTo(distance.ToString()));
        Assert.That(data.GetProperty("is_syncing").GetBoolean(), Is.EqualTo(syncing));
    }

    [Test]
    public async Task Syncing_reports_syncing_before_any_head_is_known([Values(0, 5)] int wallSlot)
    {
        _host.Timestamper.Add(TimeSpan.FromSeconds(Spec.SecondsPerSlot * (ulong)wallSlot));
        using HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/node/syncing");
        using JsonDocument body = await ReadJsonAsync(response);
        Assert.That(body.RootElement.GetProperty("data").GetProperty("is_syncing").GetBoolean(), Is.True);
    }

    [Test]
    public async Task Version_reports_the_same_client_string_the_libp2p_identify_protocol_advertises()
    {
        HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/node/version");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        JsonDocument body = await ReadJsonAsync(response);
        string version = body.RootElement.GetProperty("data").GetProperty("version").GetString()!;
        Assert.That(version, Is.EqualTo(BeaconP2P.ClientAgentVersion), "must be the agent string libp2p identify advertises");
    }

    [Test]
    public async Task Syncing_reports_the_last_engine_call_availability([Values] bool available)
    {
        _engine.IsAvailable = available;
        using HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/node/syncing");
        using JsonDocument body = await ReadJsonAsync(response);
        Assert.That(body.RootElement.GetProperty("data").GetProperty("el_offline").GetBoolean(), Is.EqualTo(!available));
    }

    [Test]
    public async Task Syncing_is_optimistic_tracks_the_status_sources_el_in_sync_flag()
    {
        _host.StatusHolder.ExecutionInSync = false;
        HttpResponseMessage optimistic = await _host.Client.GetAsync("/eth/v1/node/syncing");
        JsonDocument optimisticBody = await ReadJsonAsync(optimistic);
        Assert.That(optimisticBody.RootElement.GetProperty("data").GetProperty("is_optimistic").GetBoolean(), Is.True, "EL not yet confirmed VALID");

        _host.StatusHolder.ExecutionInSync = true;
        HttpResponseMessage confirmed = await _host.Client.GetAsync("/eth/v1/node/syncing");
        JsonDocument confirmedBody = await ReadJsonAsync(confirmed);
        Assert.That(confirmedBody.RootElement.GetProperty("data").GetProperty("is_optimistic").GetBoolean(), Is.False, "EL confirmed VALID by the orchestrator");
    }

    [Test]
    public async Task Peer_count_is_zero_with_no_peer_manager_registered()
    {
        HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/node/peer_count");
        JsonDocument body = await ReadJsonAsync(response);
        Assert.That(body.RootElement.GetProperty("data").GetProperty("connected").GetString(), Is.EqualTo("0"));
    }

    [Test]
    public async Task Peers_listing_with_no_peer_manager_is_an_empty_list_not_an_error()
    {
        HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/node/peers");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        JsonDocument body = await ReadJsonAsync(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.RootElement.GetProperty("data").GetArrayLength(), Is.EqualTo(0));
            Assert.That(body.RootElement.GetProperty("meta").GetProperty("count").GetInt32(), Is.EqualTo(0));
        }
    }

    [Test]
    public async Task Peers_listing_reports_the_full_wire_shape_for_a_tracked_peer()
    {
        const string address = "/ip4/1.2.3.4/tcp/9000/p2p/16Uiu2HAmTestPeerShape";
        const string expectedEnr = "enr:-shape-test";
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, withPeerManager: true);
        host.PeerManager!.ReserveDialingForTest(address, expectedEnr);

        HttpResponseMessage response = await host.Client.GetAsync("/eth/v1/node/peers");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        JsonDocument body = await ReadJsonAsync(response);
        JsonElement peer = body.RootElement.GetProperty("data")[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(peer.GetProperty("peer_id").GetString(), Is.EqualTo("16Uiu2HAmTestPeerShape"));
            Assert.That(peer.GetProperty("enr").GetString(), Is.EqualTo(expectedEnr), "a peer this driver discovered itself must report its real ENR, not null");
            Assert.That(peer.GetProperty("last_seen_p2p_address").GetString(), Is.EqualTo(address));
            Assert.That(peer.GetProperty("state").GetString(), Is.EqualTo("connecting"));
            Assert.That(peer.GetProperty("direction").GetString(), Is.EqualTo("outbound"));
        }

        Assert.That(body.RootElement.GetProperty("meta").GetProperty("count").GetInt32(), Is.EqualTo(1));
    }

    [TestCase("state=connecting", 1)]
    [TestCase("state=connected", 0)]
    [TestCase("direction=outbound", 1)]
    [TestCase("direction=inbound", 0)]
    public async Task Peers_listing_narrows_by_state_and_direction_query_parameters(string query, int expectedCount)
    {
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, withPeerManager: true);
        host.PeerManager!.ReserveDialingForTest("/ip4/1.2.3.4/tcp/9000/p2p/16Uiu2HAmTestPeerFilter", "enr:-filter-test");

        HttpResponseMessage response = await host.Client.GetAsync($"/eth/v1/node/peers?{query}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        JsonDocument body = await ReadJsonAsync(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.RootElement.GetProperty("data").GetArrayLength(), Is.EqualTo(expectedCount));
            Assert.That(body.RootElement.GetProperty("meta").GetProperty("count").GetInt32(), Is.EqualTo(expectedCount));
        }
    }

    [Test]
    public async Task Peers_listing_is_400_for_an_unrecognized_state_value()
    {
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, withPeerManager: true);
        HttpResponseMessage response = await host.Client.GetAsync("/eth/v1/node/peers?state=bogus");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task PeerById_returns_the_matched_peer_and_404_for_an_unknown_one()
    {
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, withPeerManager: true);
        host.PeerManager!.ReserveDialingForTest("/ip4/1.2.3.4/tcp/9000/p2p/QmYwAPJzv5CZsnAzt8auVZRnG4QuDTMnU8XcFzQpzPeN7o", "enr:-lookup-test");

        HttpResponseMessage found = await host.Client.GetAsync("/eth/v1/node/peers/QmYwAPJzv5CZsnAzt8auVZRnG4QuDTMnU8XcFzQpzPeN7o");
        Assert.That(found.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        JsonDocument foundBody = await ReadJsonAsync(found);
        Assert.That(foundBody.RootElement.GetProperty("data").GetProperty("peer_id").GetString(), Is.EqualTo("QmYwAPJzv5CZsnAzt8auVZRnG4QuDTMnU8XcFzQpzPeN7o"));

        HttpResponseMessage missing = await host.Client.GetAsync("/eth/v1/node/peers/QmT78zSuBmuS4z925WZfrqQ1EFh5GHW9V4FjHkSBu7Q5yJ");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Validator_endpoints_are_501_regardless_of_the_path_under_them()
    {
        HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/validator/duties/proposer/12345");
        Assert.That(response.StatusCode, Is.EqualTo((HttpStatusCode)501));
        JsonDocument body = await ReadJsonAsync(response);
        Assert.That(body.RootElement.GetProperty("message").GetString(), Does.Contain("not served"));
    }

    [Test]
    public async Task Debug_state_ssz_is_404_before_any_state_is_persisted_and_serves_exact_bytes_once_it_is(
        [Values("head", "finalized", "13200000", "root")] string stateId, [Values] bool fulu)
    {
        const ulong canonicalSlot = 13_200_000;
        ulong stateSlot = (fulu ? Spec.FuluForkEpoch : Spec.ElectraForkEpoch) * Spec.SlotsPerEpoch;
        if (stateId is "head" or "finalized")
        {
            using HttpResponseMessage uninitialized = await _host.Client.GetAsync($"/eth/v2/debug/beacon/states/{stateId}");
            Assert.That(uninitialized.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        }

        Hash256 root = TestRoot(2);
        Hash256 stateRoot = TestRoot(20);
        _host.StatusHolder.CurrentStatus = new StatusMessageV2 { ForkDigest = [], FinalizedRoot = root, HeadRoot = root, HeadSlot = canonicalSlot };
        _host.Store.DeleteState(root);
        _host.Store.SetCanonicalRoot(canonicalSlot, root);
        if (stateId == "root")
        {
            SignedBeaconBlock block = BeaconApiTestHost.MinimalBlock(stateSlot);
            block.Message!.StateRoot = stateRoot;
            _host.Store.PutBlock(root, block);
        }

        string path = $"/eth/v2/debug/beacon/states/{(stateId == "root" ? stateRoot.ToString() : stateId)}";
        HttpRequestMessage missing = new(HttpMethod.Get, path);
        missing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ContentTypeOctet));
        HttpResponseMessage missingResponse = await _host.Client.SendAsync(missing);
        Assert.That(missingResponse.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "no state stored for that root yet");

        byte[] stateBytes = new byte[48];
        BinaryPrimitives.WriteUInt64LittleEndian(stateBytes, Spec.GenesisTime);
        BinaryPrimitives.WriteUInt64LittleEndian(stateBytes.AsSpan(40), stateSlot);
        _host.Store.PutState(root, stateBytes);

        HttpRequestMessage present = new(HttpMethod.Get, path);
        present.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ContentTypeOctet));
        HttpResponseMessage presentResponse = await _host.Client.SendAsync(present);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(presentResponse.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(presentResponse.Content.Headers.ContentType?.MediaType, Is.EqualTo(ContentTypeOctet));
        }
        byte[] received = await presentResponse.Content.ReadAsByteArrayAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(received, Is.EqualTo(stateBytes), "checkpoint-provider path must serve the exact stored bytes");
            Assert.That(presentResponse.Headers.GetValues("Eth-Consensus-Version"), Is.EqualTo(new[] { fulu ? "fulu" : "electra" }));
        }
    }

    [Test]
    public async Task Debug_state_for_undecodable_stored_bytes_is_an_error_not_a_best_effort_partial_body(
        [Values] bool ssz, [Values(1, 47)] int length)
    {
        Hash256 root = TestRoot(3);
        _host.StatusHolder.CurrentStatus = new StatusMessageV2 { ForkDigest = [], FinalizedRoot = root, HeadRoot = root, HeadSlot = 5 };
        _host.Store.PutState(root, new byte[length]);

        HttpRequestMessage request = new(HttpMethod.Get, "/eth/v2/debug/beacon/states/head");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(ssz ? ContentTypeOctet : "application/json"));
        HttpResponseMessage response = await _host.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.InternalServerError));
        JsonDocument body = await ReadJsonAsync(response);
        Assert.That(body.RootElement.GetProperty("message").GetString(), Does.Contain("not decodable"));
    }

    [Test]
    public async Task Genesis_reports_the_spec_values()
    {
        HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/beacon/genesis");
        JsonDocument body = await ReadJsonAsync(response);
        Assert.That(body.RootElement.GetProperty("data").GetProperty("genesis_time").GetString(), Is.EqualTo(Spec.GenesisTime.ToString()));
    }

    [Test]
    public async Task Headers_by_id_404s_for_an_unknown_root_and_200s_with_envelope_for_a_stored_canonical_block()
    {
        Hash256 unknownRoot = TestRoot(99);
        HttpResponseMessage missing = await _host.Client.GetAsync($"/eth/v1/beacon/headers/{unknownRoot}");
        Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

        const ulong slot = 13_200_000; // epoch 412,500 > FuluForkEpoch (411,392) on BeaconChainSpec.Mainnet
        SignedBeaconBlock block = BeaconApiTestHost.MinimalBlock(slot);
        Hash256 root = TestRoot(4);
        _host.Store.PutBlock(root, block);
        _host.Store.SetCanonicalRoot(slot, root);
        _host.StatusHolder.CurrentStatus = new StatusMessageV2 { ForkDigest = [], FinalizedRoot = Hash256.Zero, HeadRoot = Hash256.Zero, FinalizedEpoch = 0 };

        HttpResponseMessage found = await _host.Client.GetAsync($"/eth/v1/beacon/headers/{root}");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(found.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(found.Headers.TryGetValues("Eth-Consensus-Version", out System.Collections.Generic.IEnumerable<string>? versions)
                        && versions is not null && new System.Collections.Generic.List<string>(versions)[0] == "fulu",
                "Eth-Consensus-Version must name the fork live at the block's slot");
        }

        JsonDocument body = await ReadJsonAsync(found);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.RootElement.GetProperty("data").GetProperty("canonical").GetBoolean(), Is.True);
            Assert.That(body.RootElement.GetProperty("data").GetProperty("header").GetProperty("message").GetProperty("slot").GetString(), Is.EqualTo(slot.ToString()));
            Assert.That(body.RootElement.GetProperty("finalized").GetBoolean(), Is.False);
        }
    }

    [Test]
    public async Task Justified_id_is_503_until_the_driver_advertises_a_justified_root_and_then_resolves_to_it()
    {
        HttpResponseMessage unknown = await _host.Client.GetAsync("/eth/v1/beacon/headers/justified");
        string unknownRaw = await unknown.Content.ReadAsStringAsync();
        Assert.That(unknown.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable), unknownRaw);

        const ulong slot = 13_200_001; // epoch 412,500 > FuluForkEpoch (411,392) on BeaconChainSpec.Mainnet
        Hash256 root = TestRoot(5);
        _host.Store.PutBlock(root, BeaconApiTestHost.MinimalBlock(slot));
        _host.StatusHolder.JustifiedRoot = root;

        HttpResponseMessage justified = await _host.Client.GetAsync("/eth/v1/beacon/headers/justified");
        string raw = await BeaconApiTestHost.ReadSuccessfulBodyAsync(justified);
        Assert.That(JsonDocument.Parse(raw).RootElement.GetProperty("data").GetProperty("root").GetString(), Is.EqualTo(root.ToString()));
    }

    [Test]
    public async Task Unknown_route_is_404_with_the_beacon_api_error_shape()
    {
        HttpResponseMessage response = await _host.Client.GetAsync("/not/a/real/endpoint");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        JsonDocument body = await ReadJsonAsync(response);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.RootElement.GetProperty("code").GetInt32(), Is.EqualTo(404));
            Assert.That(body.RootElement.TryGetProperty("message", out _), Is.True);
        }
    }

    [Test]
    public async Task Accept_without_acceptable_json_is_406(
        [Values("application/octet-stream", "application/json;q=0", "application/json;q=0, */*", "application/json;q=0, application/*;q=1", "application/*;q=0, */*")] string accept)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, "/eth/v1/node/version");
        request.Headers.TryAddWithoutValidation("Accept", accept);
        using HttpResponseMessage response = await _host.Client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo((HttpStatusCode)406));
    }

    /// <summary>
    /// The exit registration holds the host as its callback state, so while it outlives Dispose the process-lifetime
    /// token keeps the disposed host reachable and a later exit re-enters it. A collected host proves the registration is gone.
    /// </summary>
    [Test]
    public async Task Dispose_removes_the_exit_token_registration_so_a_later_process_exit_never_reenters_the_host()
    {
        NoOpProcessExitSource exitSource = new();

        WeakReference disposedHost = await StartAndDisposeHostAsync(exitSource);

        // Kestrel's shutdown continuations hold the host until this test yields; only the registration holds it for good.
        for (int attempt = 0; attempt < 100 && IsAliveAfterCollection(disposedHost); attempt++)
        {
            await Task.Delay(50);
        }

        Assert.That(disposedHost.IsAlive, Is.False, "only the exit token's registration can still reach a disposed host");
        GC.KeepAlive(exitSource);
    }

    private static bool IsAliveAfterCollection(WeakReference reference)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        return reference.IsAlive;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task<WeakReference> StartAndDisposeHostAsync(NoOpProcessExitSource exitSource)
    {
        BeaconApiConfig apiConfig = new() { Enabled = true, Host = "127.0.0.1", Port = 0 };
        BeaconApiHost host = new(apiConfig, Spec, ConfigSpecOverrides.ForBuiltIn(Spec), _host.StatusHolder, _host.Clock, _host.Store,
            new LocalMetadataSource(), _engine, exitSource, LimboLogs.Instance, Substitute.For<IAttesterApi>(), Substitute.For<IAggregatorApi>(), Substitute.For<IProposerApi>(), Substitute.For<IGloasProposerApi>(), Substitute.For<ISyncCommitteeApi>(), Substitute.For<IPtcApi>(), new());

        await host.StartAsync(CancellationToken.None);
        await host.DisposeAsync();
        return new WeakReference(host);
    }

    private const string ContentTypeOctet = "application/octet-stream";

    [TestCase("", 206)]
    [TestCase("?syncing_status=299", 299)]
    [TestCase("?syncing_status=599", 599)]
    [TestCase("?syncing_status=99", 400)]
    [TestCase("?syncing_status=600", 400)]
    [TestCase("?syncing_status=abc", 400)]
    [TestCase("?syncing_status=206.0", 400)]
    [TestCase("?syncing_status=206&syncing_status=207", 400)]
    public async Task Health_checks_optimism_and_the_requested_syncing_status(string query, int expected)
    {
        Hash256 root = TestRoot(40);
        _host.StatusHolder.CurrentStatus = new StatusMessageV2 { ForkDigest = [], HeadRoot = root, HeadSlot = _host.Clock.CurrentSlot };
        using HttpResponseMessage response = await _host.Client.GetAsync("/eth/v1/node/health" + query);
        Assert.That((int)response.StatusCode, Is.EqualTo(expected));
    }

    [Test]
    public async Task Malformed_peer_id_is_bad_request([Values("localhost", "0invalid", "16Uiu2HAmNoSuchPeer", "11", "11111111111111111111111111111111111111111111111111111111111111111",
        "16Uiu2HAmPLe7Mzm8TsYUubgCAW1aJoeFScxrLj8ppIFivPo97bUZ",
        "16Uiu2HAmPLe7Mzm8TsYUubgCAW1aJoeFScxrLj8pp0FivPo97bUZ",
        "16Uiu2HAmPLe7Mzm8TsYUubgCAW1aJoeFScxrLj8ppOFivPo97bUZ",
        "16Uiu2HAmPLe7Mzm8TsYUubgCAW1aJoeFScxrLj8pplFivPo97bUZ")] string peerId)
    {
        using HttpResponseMessage response = await _host.Client.GetAsync($"/eth/v1/node/peers/{peerId}");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Most_recent_engine_call_controls_offline([Values(0, 1, 2)] int kind)
    {
        bool unavailable = false;
        IEngineRpcModule rpc = Substitute.For<IEngineRpcModule>();
        PayloadStatusV1 Answer() => unavailable
            ? throw new InvalidOperationException("engine offline") : new PayloadStatusV1 { Status = PayloadStatus.Syncing, LatestValidHash = TestRoot(42) };
        rpc.engine_forkchoiceUpdatedV3(default!).ReturnsForAnyArgs(_ => Task.FromResult(
            ResultWrapper<ForkchoiceUpdatedV1Result>.Success(new ForkchoiceUpdatedV1Result { PayloadStatus = Answer() })));
        rpc.engine_newPayloadV4(default!, default!, default, default).ReturnsForAnyArgs(_ =>
            Task.FromResult(ResultWrapper<PayloadStatusV1>.Success(Answer())));
        rpc.engine_newPayloadV5(default!, default!, default, default).ReturnsForAnyArgs(_ =>
            Task.FromResult(ResultWrapper<PayloadStatusV1>.Success(Answer())));
        ExternalClDetector detector = new(new BeaconChainConfig(), new Lazy<IEngineRpcModule>(rpc), LimboLogs.Instance);
        detector.SetInner(rpc);
        EngineDriver driver = TestEngineDriver.Create(detector);
        SignedBeaconBlock block = BeaconApiTestHost.MinimalBlock(1);
        driver.CurrentBlock = block;
        ContainerBuilder builder = new();
        builder.RegisterInstance(driver).As<IEngineDriver>();
        builder.RegisterModule<BeaconApiModule>();
        using IContainer container = builder.Build();
        IEngineDriver engine = container.Resolve<IEngineDriver>();
        Assert.That(engine, Is.SameAs(driver));
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, engine: engine);
        host.SetStatus(TestRoot(41), Hash256.Zero, 0);
        host.StatusHolder.ExecutionInSync = true;

        Task Call()
        {
            if (kind == 0) return engine.ForkchoiceUpdated(Hash256.Zero, Hash256.Zero, Hash256.Zero);
            if (kind == 1)
            {
                engine.NotifyNewPayload(block.Message!.Body!, out Hash256? latestValidHash);
                Assert.That(latestValidHash, Is.EqualTo(TestRoot(42)));
            }
            else engine.NotifyNewPayload(new ExecutionPayloadGloas(), [], Hash256.Zero, new ExecutionRequestsGloas());
            return Task.CompletedTask;
        }

        await Call();
        await AssertOffline(false);
        unavailable = true;
        await Assert.ThrowsAsync<EngineUnavailableException>(async () => await Call());
        await AssertOffline(true);
        unavailable = false;
        await Call();
        await AssertOffline(false);

        async Task AssertOffline(bool expected)
        {
            using HttpResponseMessage response = await host.Client.GetAsync("/eth/v1/node/syncing");
            using JsonDocument body = await ReadJsonAsync(response);
            using HttpResponseMessage health = await host.Client.GetAsync("/eth/v1/node/health");
            using IDisposable assertionScope = Assert.EnterMultipleScope();
            Assert.That(body.RootElement.GetProperty("data").GetProperty("el_offline").GetBoolean(), Is.EqualTo(expected));
            Assert.That((int)health.StatusCode, Is.EqualTo(expected ? 206 : 200));
        }
    }
}
