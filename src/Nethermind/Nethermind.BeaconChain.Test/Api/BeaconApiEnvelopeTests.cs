// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nethermind.BeaconChain.Api;
using Nethermind.BeaconChain.Api.Common;
using Nethermind.BeaconChain.Api.Endpoints;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition.Shuffling;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using NSubstitute;

using static Nethermind.BeaconChain.Test.Api.BeaconApiTestHost;

namespace Nethermind.BeaconChain.Test.Api;

public class BeaconApiEnvelopeTests : BeaconApiFixture
{
    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;

    [OneTimeSetUp]
    public async Task StartHost()
    {
        _host = await BeaconApiTestHost.StartAsync(Spec, forkAwareStore: false);
        // Bounds every request in this fixture: an events-endpoint validation bug that fell through
        // to the infinite SSE loop must fail fast here, not hang the run.
        _host.Client.Timeout = TimeSpan.FromSeconds(5);
    }

    [Test]
    public void Request_scopes_capture_independent_heads_and_share_caches([Values] bool publishedHead)
    {
        BeaconChainStatusHolder status = new(Spec, _host.Timestamper);
        StatusMessageV2 first = new() { ForkDigest = [], HeadRoot = TestRoot(90), FinalizedRoot = Hash256.Zero };
        StatusMessageV2 second = new() { ForkDigest = [], HeadRoot = TestRoot(91), FinalizedRoot = Hash256.Zero };
        status.CurrentStatus = first;
        HeadSnapshotHolder? heads = publishedHead ? new() { Current = new(first, first.HeadRoot, Hash256.Zero, false) } : null;
        ServiceCollection services = new();
        CommitteeCacheLru committees = new();
        BeaconApiEndpoints.AddServices(services, Spec, ConfigSpecOverrides.ForBuiltIn(Spec), status, _host.Clock, _host.Store,
            new LocalMetadataSource(), new NoOpEngineDriver(), LimboLogs.Instance, Substitute.For<IAttesterApi>(), Substitute.For<IAggregatorApi>(), Substitute.For<IProposerApi>(), Substitute.For<IGloasProposerApi>(), Substitute.For<ISyncCommitteeApi>(), Substitute.For<IPtcApi>(), committees, headSnapshots: heads);
        using ServiceProvider provider = services.BuildServiceProvider(validateScopes: true);
        using IServiceScope firstScope = provider.CreateScope();
        BeaconApiHead firstView = firstScope.ServiceProvider.GetRequiredService<BeaconApiHead>();
        status.CurrentStatus = second;
        if (heads is not null) heads.Current = new(second, second.HeadRoot, Hash256.Zero, true);
        using IServiceScope secondScope = provider.CreateScope();
        BeaconApiHead secondView = secondScope.ServiceProvider.GetRequiredService<BeaconApiHead>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstView.StatusSource.CurrentStatus.HeadRoot, Is.EqualTo(first.HeadRoot));
            Assert.That(secondView.StatusSource.CurrentStatus.HeadRoot, Is.EqualTo(second.HeadRoot));
            Assert.That(firstScope.ServiceProvider.GetRequiredService<BeaconApiHead>(), Is.SameAs(firstView));
            Assert.That(secondView, Is.Not.SameAs(firstView));
            Assert.That(firstScope.ServiceProvider.GetRequiredService<ValidatorIndexCache>(),
                Is.SameAs(secondScope.ServiceProvider.GetRequiredService<ValidatorIndexCache>()));
            Assert.That(firstScope.ServiceProvider.GetRequiredService<CommitteeCacheLru>(), Is.SameAs(committees));
            Assert.That(secondScope.ServiceProvider.GetRequiredService<CommitteeCacheLru>(), Is.SameAs(committees));
            Assert.That(firstScope.ServiceProvider.GetRequiredService<StateCommitteeCache>(),
                Is.SameAs(secondScope.ServiceProvider.GetRequiredService<StateCommitteeCache>()));
            Assert.That(firstScope.ServiceProvider.GetRequiredService<System.Threading.RateLimiting.ConcurrencyLimiter>(),
                Is.SameAs(secondScope.ServiceProvider.GetRequiredService<System.Threading.RateLimiting.ConcurrencyLimiter>()));
        }
    }

    [TestCase(true, TestName = "Header_reports_finalized_true_when_the_blocks_epoch_is_at_or_before_the_finalized_checkpoint")]
    [TestCase(false, TestName = "Header_reports_finalized_false_for_a_non_canonical_block_at_a_finalized_epoch")]
    public async Task Header_finalization_depends_on_canonical_membership(bool canonical)
    {
        const ulong slot = 13_200_000;
        Hash256 root = TestRoot(canonical ? (byte)7 : (byte)9);
        Hash256 canonicalRoot = canonical ? root : TestRoot(10);
        _host.Store.PutBlock(root, BeaconApiTestHost.MinimalBlock(slot));
        _host.Store.SetCanonicalRoot(slot, canonicalRoot);
        _host.StatusHolder.CurrentStatus = new StatusMessageV2
        {
            ForkDigest = [],
            FinalizedRoot = canonicalRoot,
            HeadRoot = canonicalRoot,
            FinalizedEpoch = 500_000,
        };

        using HttpResponseMessage response = await _host.Client.GetAsync($"/eth/v1/beacon/headers/{root}");
        string raw = await response.Content.ReadAsStringAsync();
        using JsonDocument body = JsonDocument.Parse(raw);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((int)response.StatusCode, Is.EqualTo(200), $"unexpected status; body: {raw}");
        Assert.That(body.RootElement.GetProperty("finalized").GetBoolean(), Is.EqualTo(canonical),
            canonical ? null : "a block that lost to a rival at its slot is what finalization discarded, whatever its epoch");
        if (canonical)
            Assert.That(body.RootElement.GetProperty("execution_optimistic").GetBoolean(), Is.True);
        else
            Assert.That(body.RootElement.GetProperty("data").GetProperty("canonical").GetBoolean(), Is.False);
    }

    [Test]
    public async Task Referenced_object_controls_optimism(
        [Values("headers/{0}", "blocks/{0}/root", "states/{1}/root", "states/{1}/fork", "headers?parent_root={2}")] string path,
        [Values] bool optimistic, [Values] bool withSnapshot)
    {
        const ulong slot = 13_200_001;
        Hash256 root = TestRoot(8);
        Hash256 parent = TestRoot(11);
        Hash256 stateRoot = TestRoot(14);
        ForkChoiceSnapshotHolder holder = new()
        {
            Current = new ForkChoiceSnapshot(new CheckpointRef(0, parent), new CheckpointRef(0, parent), Hash256.Zero,
                [new ForkChoiceSnapshotNode(slot, root, parent, 0, 0, 0,
                    optimistic ? ExecutionStatus.Optimistic : ExecutionStatus.Valid, root),
                 new ForkChoiceSnapshotNode(slot + 1, TestRoot(9), parent, 0, 0, 0, ExecutionStatus.Valid, root)]),
        };
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, withSnapshot ? holder : null);
        SignedBeaconBlock block = BeaconApiTestHost.MinimalBlock(slot);
        block.Message!.ParentRoot = parent;
        block.Message.StateRoot = stateRoot;
        host.Store.PutBlock(root, block);
        SignedBeaconBlock sibling = BeaconApiTestHost.MinimalBlock(slot + 1);
        sibling.Message!.ParentRoot = parent;
        host.Store.PutBlock(TestRoot(9), sibling);
        host.Store.SetCanonicalRoot(slot, optimistic ? parent : root);
        host.Store.PutState(root, BeaconStateFulu.Encode(BeaconApiTestHost.RichState(Spec, slot)));
        host.StatusHolder.ExecutionInSync = optimistic;
        host.SetStatus(parent, Hash256.Zero, 0);

        using HttpResponseMessage response = await host.Client.GetAsync("/eth/v1/beacon/" + string.Format(path, root, stateRoot, parent));
        using JsonDocument body = await BeaconApiTestHost.ReadJsonAsync(response);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((int)response.StatusCode, Is.EqualTo(200));
        Assert.That(body.RootElement.GetProperty("execution_optimistic").GetBoolean(), Is.EqualTo(optimistic || !withSnapshot));
    }

    [Test]
    public async Task Pruned_history_requires_a_verified_checkpoint(
        [Values] bool withSnapshot, [Values] bool checkpointVerified, [Values] bool newerStatus, [Values] bool rootOnly)
    {
        const ulong start = 13_200_000;
        Hash256 root = TestRoot(40);
        Hash256 checkpointRoot = TestRoot(41);
        Hash256 newerCheckpointRoot = TestRoot(42);
        ulong slot = newerStatus ? start + 1 : start - 1;
        CheckpointRef checkpoint = new(start / Spec.SlotsPerEpoch, checkpointRoot);
        ForkChoiceSnapshotHolder snapshots = new()
        {
            Current = new ForkChoiceSnapshot(checkpoint, checkpoint, Hash256.Zero,
                [new ForkChoiceSnapshotNode(start, checkpointRoot, null, 0, 0, 0,
                    checkpointVerified ? ExecutionStatus.Valid : ExecutionStatus.Optimistic, checkpointRoot)]),
        };
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, withSnapshot ? snapshots : null);
        host.Store.PutBlock(root, BeaconApiTestHost.MinimalBlock(slot));
        host.Store.SetCanonicalRoot(slot, root);
        host.Store.PutBlock(checkpointRoot, BeaconApiTestHost.MinimalBlock(start));
        host.Store.SetCanonicalRoot(start, checkpointRoot);
        host.Store.PutBlock(newerCheckpointRoot, BeaconApiTestHost.MinimalBlock(start + Spec.SlotsPerEpoch));
        host.Store.SetCanonicalRoot(start + Spec.SlotsPerEpoch, newerCheckpointRoot);
        host.StatusHolder.ExecutionInSync = true;
        host.SetStatus(newerCheckpointRoot, newerStatus ? newerCheckpointRoot : checkpointRoot,
            checkpoint.Epoch + (newerStatus ? 1UL : 0UL));

        MemDb blocks = (MemDb)host.Db.GetColumnDb(BeaconChainDbColumns.Blocks);
        long reads = blocks.ReadsCount;
        using HttpResponseMessage response = await host.Client.GetAsync(rootOnly ? $"/eth/v1/beacon/blocks/{root}/root" : $"/eth/v1/beacon/headers/{root}");
        using JsonDocument body = await BeaconApiTestHost.ReadJsonAsync(response);
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That((int)response.StatusCode, Is.EqualTo(200));
        Assert.That(body.RootElement.GetProperty("finalized").GetBoolean(), Is.True);
        Assert.That(blocks.ReadsCount, Is.EqualTo(reads), "indexed roots and headers include the slot used for the response flags");
        Assert.That(body.RootElement.GetProperty("execution_optimistic").GetBoolean(),
            Is.EqualTo(!withSnapshot || !checkpointVerified || newerStatus));
    }

    [Test]
    public async Task Canonical_descendant_in_the_finalized_epoch_is_not_finalized([Values(0, 5, 31)] int offset)
    {
        const ulong start = 13_200_000;
        Hash256 root = TestRoot(12);
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec);
        host.Store.PutBlock(root, BeaconApiTestHost.MinimalBlock(start + (ulong)offset));
        host.Store.SetCanonicalRoot(start + (ulong)offset, root);
        if (offset != 0)
        {
            host.Store.PutBlock(TestRoot(13), BeaconApiTestHost.MinimalBlock(start));
            host.Store.SetCanonicalRoot(start, TestRoot(13));
        }
        host.SetStatus(root, offset == 0 ? root : TestRoot(13), start / Spec.SlotsPerEpoch);

        using HttpResponseMessage response = await host.Client.GetAsync($"/eth/v1/beacon/headers/{root}");
        using JsonDocument body = await BeaconApiTestHost.ReadJsonAsync(response);
        Assert.That(body.RootElement.GetProperty("finalized").GetBoolean(), Is.EqualTo(offset == 0));
    }

    [TestCase(null, TestName = "Events_without_a_topics_query_parameter_is_400")]
    [TestCase("chain_reorg", TestName = "Events_with_an_unsupported_topic_is_400_naming_the_supported_set")]
    [TestCase("head&topics=chain_reorg", TestName = "Events_with_an_unsupported_topic_in_repeated_query_values_is_400")]
    public async Task Events_rejects_missing_or_unsupported_topics(string? topic)
    {
        using HttpResponseMessage response = await _host.Client.GetAsync(topic is null ? "/eth/v1/events" : $"/eth/v1/events?topics={topic}");
        string raw = await response.Content.ReadAsStringAsync();
        using JsonDocument? body = topic is null ? null : JsonDocument.Parse(raw);

        Assert.That((int)response.StatusCode, Is.EqualTo(400), $"body: {raw}");
        if (body is not null)
            Assert.That(body.RootElement.GetProperty("message").GetString(), Does.Contain("chain_reorg"));
    }

    [Test]
    public async Task Hex_state_id_uses_the_state_commitment(
        [Values("root", "fork", "ssz")] string endpoint)
    {
        const ulong slot = 13_200_000;
        Hash256 blockRoot = TestRoot(20);
        Hash256 stateRoot = TestRoot(21);
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec);
        SignedBeaconBlock block = BeaconApiTestHost.MinimalBlock(slot);
        block.Message!.StateRoot = stateRoot;
        host.Store.PutBlock(blockRoot, block);
        host.Store.PutState(blockRoot, BeaconStateFulu.Encode(BeaconApiTestHost.RichState(Spec, slot)));

        string Path(Hash256 id) => endpoint == "ssz" ? $"/eth/v2/debug/beacon/states/{id}" : $"/eth/v1/beacon/states/{id}/{endpoint}";
        string accept = endpoint == "ssz" ? ContentNegotiation.OctetStream : ContentNegotiation.Json;
        using HttpResponseMessage found = await host.GetAsync(Path(stateRoot), accept);
        using HttpResponseMessage wrong = await host.GetAsync(Path(blockRoot), accept);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)found.StatusCode, Is.EqualTo(200));
            Assert.That((int)wrong.StatusCode, Is.EqualTo(404));
        }
        host.Store.DeleteBlock(blockRoot);
        byte[] indexKey = new byte[1 + Hash256.Size];
        indexKey[0] = 4;
        stateRoot.Bytes.CopyTo(indexKey.AsSpan(1));
        Assert.That(host.Db.GetColumnDb(BeaconChainDbColumns.BlockIndex).KeyExists(indexKey), Is.False);
        using HttpResponseMessage pruned = await host.GetAsync(Path(stateRoot), accept);
        Assert.That((int)pruned.StatusCode, Is.EqualTo(404));
    }

    [Test]
    public async Task Event_payloads_include_state_dependent_roots_and_optimism([Values(0, 5)] int offset, [Values] bool optimistic)
    {
        const ulong start = 13_200_000;
        Hash256 previous = TestRoot(31);
        Hash256 current = TestRoot(32);
        Hash256 headRoot = TestRoot(33);
        ForkChoiceSnapshotHolder snapshots = new()
        {
            Current = new ForkChoiceSnapshot(new CheckpointRef(0, current), new CheckpointRef(0, current), Hash256.Zero,
                [new ForkChoiceSnapshotNode(start + (ulong)offset, headRoot, current, 0, 0, 0,
                    optimistic ? ExecutionStatus.Optimistic : ExecutionStatus.Valid, headRoot)]),
        };
        await using BeaconApiTestHost host = await BeaconApiTestHost.StartAsync(Spec, snapshots);
        host.StatusHolder.ExecutionInSync = optimistic;
        SignedBeaconBlock older = BeaconApiTestHost.MinimalBlock(start - Spec.SlotsPerEpoch - 2);
        SignedBeaconBlock parent = BeaconApiTestHost.MinimalBlock(start - 2);
        parent.Message!.ParentRoot = previous;
        SignedBeaconBlock head = BeaconApiTestHost.MinimalBlock(start + (ulong)offset);
        head.Message!.ParentRoot = current;
        head.Message.StateRoot = TestRoot(34);
        host.Store.PutBlock(headRoot, head);
        ManualTimestamper time = new(DateTimeOffset.FromUnixTimeSeconds((long)Spec.GenesisTime).UtcDateTime);
        SlotClock clock = new(Spec, time);
        BeaconApiHead view = BeaconApiHead.Capture(host.StatusHolder, forkChoice: snapshots);
        EventsEndpoint.EventCache cache = new();
        Assert.That(cache.Head(Spec, host.Store, view, clock, headRoot, start - 1), Is.Null);
        host.Store.PutBlock(previous, older);
        host.Store.PutBlock(current, parent);
        time.Add(TimeSpan.FromSeconds(Spec.SecondsPerSlot));
        Assert.That(cache.Head(Spec, host.Store, view, clock, headRoot, start - 1), Is.Not.Null, "a missing ancestor is retried in the next slot after backfill");
        EventsEndpoint.HeadEventDto? payload = EventsEndpoint.CreateHeadEvent(Spec, host.Store, view, headRoot, start - 1);
        Assert.That(payload, Is.Not.Null);
        using JsonDocument body = JsonDocument.Parse(JsonSerializer.Serialize(payload));
        using JsonDocument finalized = JsonDocument.Parse(JsonSerializer.Serialize(
            EventsEndpoint.CreateFinalizedEvent(Spec, host.Store, view, start / Spec.SlotsPerEpoch, new ResolvedBlock(headRoot, new Nethermind.BeaconChain.StateTransition.ForkedSignedBeaconBlock.OfFulu(head)))));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(body.RootElement.GetProperty("state").GetString(), Is.EqualTo(head.Message.StateRoot.ToString()));
            Assert.That(body.RootElement.GetProperty("epoch_transition").GetBoolean(), Is.True);
            Assert.That(body.RootElement.GetProperty("previous_duty_dependent_root").GetString(), Is.EqualTo(previous.ToString()));
            Assert.That(body.RootElement.GetProperty("current_duty_dependent_root").GetString(), Is.EqualTo(current.ToString()));
            Assert.That(body.RootElement.GetProperty("execution_optimistic").GetBoolean(), Is.EqualTo(optimistic));
            Assert.That(finalized.RootElement.GetProperty("state").GetString(), Is.EqualTo(head.Message.StateRoot.ToString()));
            Assert.That(finalized.RootElement.GetProperty("execution_optimistic").GetBoolean(), Is.EqualTo(optimistic));
        }
        Assert.That(EventsEndpoint.CreateHeadEvent(Spec, host.Store, view, headRoot, start)?.EpochTransition, Is.False);
        EventsEndpoint.HeadEventDto? cached = cache.Head(Spec, host.Store, view, clock, headRoot, start - 1);
        host.Store.DeleteBlock(previous);
        host.Store.DeleteBlock(current);
        Assert.That(cache.Head(Spec, host.Store, view, clock, headRoot, start - 1), Is.EqualTo(cached), "another subscriber reuses the computed dependent roots");
    }

    /// <summary>RFC 9110 section 12.5.1 assigns quality using the most specific matching range.</summary>
    [Test]
    public void Accept_quality_uses_the_most_specific_range(
        [Values("application/json;q=0.1, */*;q=1", "application/json;q=0, application/*;q=1", ContentNegotiation.OctetStream + ";q=0.5, application/*;q=0.1, */*;q=1")] string accept)
    {
        Microsoft.AspNetCore.Http.DefaultHttpContext context = new();
        context.Request.Headers.Accept = accept;
        Assert.That(ContentNegotiation.Negotiate(context, sszSupported: true), Is.EqualTo(ContentNegotiation.ResponseFormat.Ssz));
    }
}
