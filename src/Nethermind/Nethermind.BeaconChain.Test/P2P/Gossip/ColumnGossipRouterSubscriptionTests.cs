// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.BeaconChain.DataAvailability;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Snappier;
using static Nethermind.BeaconChain.Test.P2P.Gossip.GossipDigestWindowTests;

namespace Nethermind.BeaconChain.Test.P2P.Gossip;

public class ColumnGossipRouterSubscriptionTests
{
    // The first slot of the mainnet BPO2 epoch, inside the window where the BPO1 digest is still subscribed.
    private const ulong Bpo2Slot = 13_410_304;
    private const ulong Bpo1Epoch = 412_672;
    private const ulong Bpo2Epoch = 419_072;

    private static readonly BeaconChainSpec Spec = BeaconChainSpec.Mainnet;
    private static readonly byte[] Bpo1Digest = ForkDigest.Compute(Spec, Bpo1Epoch);
    private static readonly byte[] Bpo2Digest = ForkDigest.Compute(Spec, Bpo2Epoch);

    [Test]
    public void Each_digest_subscribes_the_started_subnets_once_and_unsubscribes_only_its_own()
    {
        using IContainer container = BuildContainer();
        ColumnGossipRouter router = container.Resolve<ColumnGossipRouter>();
        Dictionary<string, RecordingTopic> topics = [];
        List<string> requested = [];
        ulong[] subnets = [3, 5, 9];

        Assert.That(() => router.SubscribeDigest(Bpo2Digest), Throws.InvalidOperationException, "subscribing requires Start");

        router.Start(id => { requested.Add(id); return topics[id] = new RecordingTopic(); }, Bpo1Digest, subnets);
        router.SubscribeDigest(Bpo2Digest);
        router.SubscribeDigest([.. Bpo2Digest]);
        router.UnsubscribeDigest([.. Bpo1Digest]);
        router.UnsubscribeDigest(Bpo1Digest);

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(requested, Is.EquivalentTo(subnets.SelectMany(s => new[] { SubnetTopic(Bpo1Digest, s), SubnetTopic(Bpo2Digest, s) })),
            "every digest subscribes exactly the started subnets, each once");
        Assert.That(subnets.Select(s => topics[SubnetTopic(Bpo1Digest, s)].IsSubscribed), Is.All.False, "the unsubscribed digest drops all its subnets");
        Assert.That(subnets.Select(s => topics[SubnetTopic(Bpo2Digest, s)].IsSubscribed), Is.All.True, "the other digest keeps its subnets");
    }

    [Test]
    public void Digest_must_be_four_bytes([Values(0, 3, 5)] int length)
    {
        using IContainer container = BuildContainer();
        ColumnGossipRouter router = container.Resolve<ColumnGossipRouter>();
        router.Start(_ => new RecordingTopic(), Bpo1Digest, [0]);
        byte[] invalid = new byte[length];

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(() => router.SubscribeDigest(invalid), Throws.ArgumentException);
        Assert.That(() => router.UnsubscribeDigest(invalid), Throws.ArgumentException);
    }

    [Test]
    public void Publish_digest_cache_invalidates_across_bpo_epoch_boundary()
    {
        ulong bpo1Slot = Bpo1Epoch * Spec.SlotsPerEpoch;
        using IContainer container = BuildContainer();
        ColumnGossipRouter router = container.Resolve<ColumnGossipRouter>();
        Dictionary<string, RecordingTopic> topics = [];
        List<string> crossSeeded = [];
        router.Start(id => topics[id] = new RecordingTopic(), Bpo1Digest, [0], (id, _) => crossSeeded.Add(id));
        router.SubscribeDigest(Bpo2Digest);

        DataColumnSidecar bpo1Col0 = DataColumnSidecarTestFixture.BuildValidSidecar(0, bpo1Slot);
        DataColumnSidecar bpo1Col1 = DataColumnSidecarTestFixture.BuildValidSidecar(1, bpo1Slot);
        DataColumnSidecar bpo1NextSlotCol0 = DataColumnSidecarTestFixture.BuildValidSidecar(0, bpo1Slot + 1);
        DataColumnSidecar bpo2Col0 = DataColumnSidecarTestFixture.BuildValidSidecar(0, Bpo2Slot);
        DataColumnSidecar bpo2Col1 = DataColumnSidecarTestFixture.BuildValidSidecar(1, Bpo2Slot);

        router.PublishLocalColumns(SszRoots.HashTreeRoot(bpo1Col0.SignedBlockHeader!.Message!), [bpo1Col0, bpo1Col1]);
        router.PublishLocalColumns(SszRoots.HashTreeRoot(bpo1NextSlotCol0.SignedBlockHeader!.Message!), [bpo1NextSlotCol0]);
        router.PublishLocalColumns(SszRoots.HashTreeRoot(bpo2Col0.SignedBlockHeader!.Message!), [bpo2Col0, bpo2Col1]);

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(topics[SubnetTopic(Bpo1Digest, 0)].Published, Has.Count.EqualTo(2), "same-epoch publishes reuse the BPO1 digest");
        Assert.That(topics[SubnetTopic(Bpo2Digest, 0)].Published, Has.Count.EqualTo(1), "a BPO2 slot invalidates the cached BPO1 digest");
        Assert.That(crossSeeded, Is.EqualTo(new[] { SubnetTopic(Bpo1Digest, 1), SubnetTopic(Bpo2Digest, 1) }),
            "unsubscribed fanout topics also switch from the BPO1 digest to the BPO2 digest");
    }

    [Test]
    public async Task Reconstructed_column_is_published_only_on_its_active_digest([Values] bool retired)
    {
        const int required = Eip7594DasConstants.RequiredColumnsForReconstruction;
        using IContainer container = BuildContainer();
        ColumnGossipRouter router = container.Resolve<ColumnGossipRouter>();
        Dictionary<string, RecordingTopic> topics = [];
        List<string> crossSeeded = [];
        router.Start(id => topics[id] = new RecordingTopic(), Bpo1Digest, [.. Enumerable.Range(0, required + 1).Select(static i => (ulong)i)], (id, _) => crossSeeded.Add(id));
        router.SubscribeDigest(Bpo2Digest);
        if (retired) router.UnsubscribeDigest(Bpo2Digest);

        // An imported block's header on a branch from the finalized checkpoint needs no key cache or lookahead, so its columns pass every check.
        BeaconBlockHeader header = DataColumnSidecarTestFixture.BuildValidSidecar(0, Bpo2Slot).SignedBlockHeader!.Message!;
        Hash256 blockRoot = SszRoots.HashTreeRoot(header);
        DataColumnSidecarTestFixture.StoreAsImported(container.Resolve<BeaconChainStore>(), DataColumnSidecarTestFixture.BuildValidSidecar(0, Bpo2Slot));
        CheckpointRef finalized = new(Bpo1Epoch, header.ParentRoot!);
        container.Resolve<ForkChoiceSnapshotHolder>().Current = new ForkChoiceSnapshot(finalized, finalized, Hash256.Zero,
        [
            new ForkChoiceSnapshotNode(Bpo1Epoch * Spec.SlotsPerEpoch, header.ParentRoot!, null, Bpo1Epoch, Bpo1Epoch, 0, ExecutionStatus.Valid, Hash256.Zero),
            new ForkChoiceSnapshotNode(Bpo2Slot, blockRoot, header.ParentRoot, Bpo1Epoch, Bpo1Epoch, 0, ExecutionStatus.Valid, Hash256.Zero),
        ]);

        for (ulong column = 0; column < required; column++)
        {
            router.Handle(column, gloasTopic: false, Snappy.CompressToArray(DataColumnSidecar.Encode(DataColumnSidecarTestFixture.BuildValidSidecar(column, Bpo2Slot))));
        }

        await router.WhenReconstructed().WaitAsync(TimeSpan.FromSeconds(30));

        using System.IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(container.Resolve<DataColumnSidecarPool>().TryGet(blockRoot, required, out _), Is.True, "the missing column was reconstructed");
        Assert.That(topics[SubnetTopic(Bpo2Digest, required)].Published, Is.EqualTo(retired ? [] : new[] { Snappy.CompressToArray(DataColumnSidecar.Encode(DataColumnSidecarTestFixture.BuildValidSidecar(required, Bpo2Slot))) }),
            "fulu/das-core.md: a reconstructed column of a subscribed subnet goes to its topic of the sidecar's fork digest");
        Assert.That(topics[SubnetTopic(Bpo1Digest, required)].Published, Is.Empty, "never re-broadcast on the other fork's topic");
        Assert.That(crossSeeded, Is.EquivalentTo(retired ? [] : Enumerable.Range(required + 1, required - 1).Select(column => SubnetTopic(Bpo2Digest, (ulong)column))));
    }

    private static string SubnetTopic(byte[] digest, ulong subnet) => GossipTopics.Topic(digest, GossipTopics.DataColumnSidecarTopicName(subnet));

    private static IContainer BuildContainer() =>
        BeaconChainTestContainer.Builder()
            .AddSingleton<ITimestamper>(new ManualTimestamper(EpochStart(Spec, Bpo2Epoch).AddSeconds(6)))
            .Build();
}
