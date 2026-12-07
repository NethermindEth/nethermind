// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Autofac;
using Nethermind.BeaconChain.Crypto;
using Nethermind.BeaconChain.Engine;
using Nethermind.BeaconChain.P2P;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.StateTransition;
using Nethermind.BeaconChain.Storage;
using Nethermind.BeaconChain.Sync;
using Nethermind.BeaconChain.Test.ForkChoice;
using Nethermind.BeaconChain.Test.P2P;
using Nethermind.BeaconChain.Test.Sync;
using Nethermind.BeaconChain.Types;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Network;
using NSubstitute;

namespace Nethermind.BeaconChain.Test;

[HardTimeout(60_000)]
public class BeaconChainServiceGloasAnchorTests
{
    [Test]
    public async Task Start_hands_a_gloas_anchor_to_the_orchestrator_both_fresh_and_resumed()
    {
        ForkCrossingChain.ChainBlock first = ForkCrossingChain.Instance.First;
        using GloasCheckpointFiles files = GloasCheckpointFiles.Write(first.PostState, new ForkedSignedBeaconBlock.OfGloas(first.Block));
        BeaconChainConfig config = new() { CheckpointStateFile = files.StateFile, CheckpointSyncUrl = "http://invalid.localhost:1", P2PPort = 0 };
        BeaconChainStore store = new(new MemColumnsDb<BeaconChainDbColumns>(), GloasCheckpointFiles.Spec);

        (_, TestErrorLogManager.Error[] fresh, _, bool freshReached) = await StartAsync(config, store);
        bool anchored = store.TryGetAnchor(out Hash256? anchorRoot, out _);
        (_, TestErrorLogManager.Error[] resumed, _, bool resumedReached) = await StartAsync(config, store);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(anchored, Is.True, "the fresh start checkpoint-synced the Gloas anchor, so the second start resumes");
        Assert.That(anchorRoot, Is.EqualTo(first.Root));
        foreach ((TestErrorLogManager.Error[] errors, bool reached, string start) in new[] { (fresh, freshReached, "fresh"), (resumed, resumedReached, "resumed") })
        {
            Assert.That(errors, Is.Empty, start);
            Assert.That(reached, Is.True, $"{start}: the orchestrator was reached");
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Start_runs_a_gloas_anchor_through_the_importer_factory_to_the_p2p_start()
    {
        ForkCrossingChain chain = ForkCrossingChain.Instance;
        ForkCrossingChain.ChainBlock first = chain.First;
        ForkCrossingChain.ChainBlock child = chain.Voting[0];
        using GloasCheckpointFiles files = GloasCheckpointFiles.Write(first.PostState, new ForkedSignedBeaconBlock.OfGloas(first.Block));
        BeaconChainSpec spec = GloasCheckpointFiles.Spec;
        TestErrorLogManager logManager = new();
        IEngineDriver engine = Substitute.For<IEngineDriver>();
        engine.ForkchoiceUpdated(Arg.Any<Hash256>(), Arg.Any<Hash256>(), Arg.Any<Hash256>()).Returns(new PayloadStatusV1 { Status = PayloadStatus.Syncing });
        BeaconChainService? service = null;
        IIPResolver ipResolver = Substitute.For<IIPResolver>();
        ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            service!.Stop();
            return ValueTask.FromCanceled<IIPResolver.NethermindIp>(new CancellationToken(canceled: true));
        });
        ManualTimestamper timestamper = new(DateTime.UnixEpoch.AddSeconds(spec.GenesisTime + (child.Block.Message!.Slot + 65) * spec.SecondsPerSlot));
        await using IContainer container = BeaconChainTestContainer.Builder(logManager: logManager, config: new BeaconChainConfig { CheckpointStateFile = files.StateFile, CheckpointSyncUrl = "http://invalid.localhost:1", P2PPort = 0 })
            .AddSingleton(spec)
            .AddSingleton<ITimestamper>(timestamper)
            .AddSingleton(engine)
            .AddSingleton(ipResolver)
            .Build();
        BeaconChainStore store = container.Resolve<BeaconChainStore>();
        store.EnsureSchemaVersion();
        store.PutForkedBlock(child.Root, new ForkedSignedBeaconBlock.OfGloas(child.Block));
        store.SetCanonicalRoot(child.Block.Message.Slot, child.Root);
        service = container.Resolve<BeaconChainService>();

        await service.Start();

        Hash256 anchorExecutionHash = first.Block.Message!.Body!.SignedExecutionPayloadBid!.Message!.ParentBlockHash!;
        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(logManager.Errors, Is.Empty);
        Assert.That(container.Resolve<PubkeyCache>().Count, Is.EqualTo(first.PostState.Validators!.Length));
        object[] anchorUpdate = [anchorExecutionHash, anchorExecutionHash, anchorExecutionHash];
        Assert.That(engine.ReceivedCalls().Select(static c => c.GetArguments()), Is.EqualTo(new[] { anchorUpdate }),
            "the anchor kick; the head update after the replay imported the child, which builds on the anchor's empty payload, is the same state");
        Assert.That(container.Resolve<BeaconP2P>().LocalPeerId, Is.Not.Null, "the P2P host started");
        await ipResolver.Received(1).Resolve(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Start_refuses_a_resumed_anchor_whose_state_and_block_are_of_different_forks([Values] bool gloasBlock)
    {
        ForkCrossingChain chain = ForkCrossingChain.Instance;
        BeaconChainStore store = new(new MemColumnsDb<BeaconChainDbColumns>(), GloasCheckpointFiles.Spec);
        ulong blockSlot = gloasBlock ? chain.First.Block.Message!.Slot : chain.AnchorBlock.Slot;
        ulong stateSlot = gloasBlock ? chain.AnchorState.Slot : chain.First.PostState.Slot;
        store.EnsureSchemaVersion();
        store.PutState(chain.AnchorRoot, gloasBlock ? BeaconStateFulu.Encode(chain.AnchorState) : BeaconStateGloas.Encode(chain.First.PostState));
        store.PutForkedBlock(chain.AnchorRoot, gloasBlock
            ? new ForkedSignedBeaconBlock.OfGloas(chain.First.Block)
            : new ForkedSignedBeaconBlock.OfFulu(new SignedBeaconBlock { Message = chain.AnchorBlock, Signature = default }));
        store.SetAnchor(chain.AnchorRoot, blockSlot);

        (Exception? refusal, TestErrorLogManager.Error[] errors, int pubkeys, _) = await StartAsync(new BeaconChainConfig { CheckpointSyncUrl = "http://invalid.localhost:1" }, store);

        using IDisposable assertionScope = Assert.EnterMultipleScope();
        Assert.That(blockSlot, Is.Not.EqualTo(stateSlot), "fixture: the block slot must be told apart from the state slot");
        Assert.That(refusal, Is.TypeOf<InvalidDataException>().And.Message.Contains($"at slot {blockSlot} is a {(gloasBlock ? BeaconFork.Gloas : BeaconFork.Fulu)} block"));
        Assert.That(errors, Is.Empty, "the background run never started");
        Assert.That(pubkeys, Is.Zero, "refused before the pubkey cache is built");
    }

    /// <returns>Whether the run reached discovery start, where the service is stopped.</returns>
    private static async Task<(Exception? Refusal, TestErrorLogManager.Error[] Errors, int PubkeyCount, bool ReachedP2P)> StartAsync(BeaconChainConfig config, BeaconChainStore store)
    {
        BeaconChainSpec spec = GloasCheckpointFiles.Spec;
        TestErrorLogManager logManager = new();
        PubkeyCache pubkeyCache = new();
        SlotClock clock = new(spec, Timestamper.Default);
        IBeaconSyncPeerPool pool = Substitute.For<IBeaconSyncPeerPool>();
        IEngineDriver engine = Substitute.For<IEngineDriver>();
        bool reached = false;
        BeaconChainService? service = null;
        IIPResolver ipResolver = Substitute.For<IIPResolver>();
        ipResolver.Resolve(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            reached = true;
            service!.Stop();
            return ValueTask.FromCanceled<IIPResolver.NethermindIp>(new CancellationToken(canceled: true));
        });
        BeaconSyncOrchestrator orchestrator = BeaconTestServices.CreateBeaconSyncOrchestrator(
            config,
            spec,
            store,
            BeaconTestServices.CreateBlockImporterFactory(spec, store, pubkeyCache, engine, config, logManager, BeaconTestServices.CreateDataColumnSidecarPool(), clock, BeaconTestServices.CreateCommitteeCacheLru()),
            engine,
            pool,
            BeaconTestServices.CreateRangeSync(pool, logManager, BeaconTestServices.CreateDataColumnSidecarPool(), spec, RangeSyncTests.ClockAtGenesis(spec)),
            clock,
            BeaconTestServices.CreateGossipRouter(spec, clock, logManager),
            new BeaconChainStatusHolder(spec, Timestamper.Default),
            logManager,
            discovery: BeaconTestServices.CreateBeaconDiscovery(config, spec, store, ipResolver, Timestamper.Default, logManager));
        using CheckpointSync checkpointSync = new(config, spec, store, logManager);
        service = BeaconTestServices.CreateBeaconChainService(config, spec, store, pubkeyCache, checkpointSync, orchestrator, new ExternalClDetector(config, new Lazy<IEngineRpcModule>(() => Substitute.For<IEngineRpcModule>()), logManager), logManager);
        Task run;
        try
        {
            run = service.Start();
        }
        catch (InvalidDataException e)
        {
            service.Dispose();
            return (e, [.. logManager.Errors], pubkeyCache.Count, reached);
        }

        await run;
        service.Dispose();
        return (null, [.. logManager.Errors], pubkeyCache.Count, reached);
    }
}
