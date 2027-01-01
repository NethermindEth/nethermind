// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Autofac;
using Nethermind.BeaconChain.Attestations;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.ForkChoice;
using Nethermind.BeaconChain.P2P.SyncCommittee;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.P2P.Discovery;
using Nethermind.BeaconChain.P2P.Gossip;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.ValidatorApi;
using Nethermind.BeaconChain.ValidatorApi.AggregatorDuties;
using Nethermind.BeaconChain.ValidatorApi.AttesterDuties;
using Nethermind.BeaconChain.ValidatorApi.ProposerDuties;
using Nethermind.BeaconChain.ValidatorApi.PtcDuties;
using Nethermind.BeaconChain.ValidatorApi.SyncCommitteeDuties;
using Nethermind.BeaconChain.Test.P2P.Gossip;
using Nethermind.Core;
using Nethermind.Libp2p.Core;
using Nethermind.Libp2p.Protocols.Pubsub;

namespace Nethermind.BeaconChain.Test.ValidatorApi;

/// <summary>The validator API as the container wires it, on a wall clock at <paramref name="millisecondsIntoSlot"/> into <paramref name="wallSlot"/>, recording what it publishes.</summary>
public sealed class ValidatorNode : IDisposable, IBeaconP2P
{
    private readonly IContainer _container;

    public ValidatorNode(ulong gloasForkEpoch, ulong wallSlot, long millisecondsIntoSlot, ISignatureVerifier? signatureVerifier = null)
    {
        BeaconChainSpec mainnet = BeaconChainSpec.Mainnet;
        BeaconChainSpec spec = mainnet with
        {
            GloasForkEpoch = gloasForkEpoch,
            Forks = gloasForkEpoch == Presets.FarFutureEpoch ? mainnet.Forks : [.. mainnet.Forks, new ForkScheduleEntry(mainnet.GloasForkVersion, gloasForkEpoch)],
            SignatureVerifier = signatureVerifier ?? BlsSignatureVerifier.Instance,
        };
        Clock = new(DateTimeOffset.FromUnixTimeMilliseconds((long)(spec.GenesisTime + wallSlot * spec.SecondsPerSlot) * 1000 + millisecondsIntoSlot).UtcDateTime);
        _container = BeaconChainTestContainer.Builder()
            .AddSingleton(spec)
            .AddSingleton<ITimestamper>(Clock)
            .AddSingleton<IBeaconP2P>(this)
            .AddSingleton<IGossipConsumer>(GossipConsumer)
            .Build();
    }

    public IBeaconNodeValidatorApi Api => _container.Resolve<IBeaconNodeValidatorApi>();
    public IAttesterApi Attester => _container.Resolve<IAttesterApi>();
    public IAggregatorApi Aggregator => _container.Resolve<IAggregatorApi>();
    public IProposerApi Proposer => _container.Resolve<IProposerApi>();
    public IGloasProposerApi GloasProposer => _container.Resolve<IGloasProposerApi>();
    public ISyncCommitteeApi SyncCommittee => _container.Resolve<ISyncCommitteeApi>();
    public IPtcApi Ptc => _container.Resolve<IPtcApi>();
    public ManualTimestamper Clock { get; }
    public List<(string Topic, byte[] Message)> Published { get; } = [];
    /// <summary>Whether a publication fails as one with no peers on its topic does.</summary>
    public bool PublishFails { get; set; }
    /// <summary>Run once by the next publication before it is made, as a call overlapping it would.</summary>
    public Action? BeforeNextPublish { get; set; }
    /// <summary>The topic string whose topic cannot be got, if any.</summary>
    public string? FailingTopic { get; set; }
    /// <summary>The gossip topics asked for so far, by topic string.</summary>
    internal Dictionary<string, GossipDigestWindowTests.RecordingTopic> Topics { get; } = [];
    public BeaconChainSpec Spec => _container.Resolve<BeaconChainSpec>();
    public HeadSnapshotHolder Heads => _container.Resolve<HeadSnapshotHolder>();
    public BeaconSyncOrchestrator Orchestrator => _container.Resolve<BeaconSyncOrchestrator>();
    public GossipRouter Gossip => _container.Resolve<GossipRouter>();
    public ExecutionPayloadArrivals PayloadArrivals => _container.Resolve<ExecutionPayloadArrivals>();
    public IGossipMessageHandler<GossipAttestation> AttestationHandler => _container.Resolve<IGossipMessageHandler<GossipAttestation>>();
    public GossipSeen GossipSeen => _container.Resolve<GossipSeen>();
    /// <summary>Takes what <see cref="Gossip"/> passes; the orchestrator only once a test makes it the target.</summary>
    public GossipConsumerStub GossipConsumer { get; } = new();
    public AttestationPool Pool => _container.Resolve<AttestationPool>();
    public AttestationSubnets Subnets => _container.Resolve<AttestationSubnets>();
    public SyncCommitteePool SyncPool => _container.Resolve<SyncCommitteePool>();
    public SyncCommitteeSubnets SyncSubnets => _container.Resolve<SyncCommitteeSubnets>();
    public LocalMetadataSource Metadata => _container.Resolve<LocalMetadataSource>();
    public BeaconDiscovery Discovery => _container.Resolve<BeaconDiscovery>();
    public BeaconChainStore Store => _container.Resolve<BeaconChainStore>();
    public FailedBlockRoots FailedBlocks => _container.Resolve<FailedBlockRoots>();

    PeerId? IBeaconP2P.LocalPeerId => null;

    Task IBeaconP2P.StartAsync(CancellationToken token) => Task.CompletedTask;

    void IBeaconP2P.Publish(string topicId, byte[] data)
    {
        Action? beforePublish = BeforeNextPublish;
        BeforeNextPublish = null;
        beforePublish?.Invoke();
        if (PublishFails) throw new InvalidOperationException("no peers on the topic");
        Published.Add((topicId, data));
    }

    ITopic IBeaconP2P.GetTopic(string topicId)
    {
        if (topicId == FailingTopic) throw new InvalidOperationException("the topic cannot be got");
        return Topics.TryGetValue(topicId, out GossipDigestWindowTests.RecordingTopic? topic) ? topic : Topics[topicId] = new GossipDigestWindowTests.RecordingTopic();
    }

    public void Dispose() => _container.Dispose();
}
