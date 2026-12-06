// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Eez.Config;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Follower;
using Nethermind.Eez.Follower.RollupX;
using Nethermind.Merge.Plugin;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Eez.Test.RollupX;

/// <summary>
/// Four native RollupX batches captured from the live CI devnet, replayed through the production follower from their
/// recorded L1 blocks, logs, posting transactions and beacon blobs: every L2 block it derives must have the hash the
/// devnet has. The window holds L1 history imports and, in two batches, cross-chain system transactions.
/// </summary>
[NonParallelizable]
public class NativeReplayTests
{
    private NativeReplay _replay = null!;
    private IContainer _container = null!;
    private HttpClient _l1Headers = null!;

    [SetUp]
    public async Task SetUp()
    {
        await KzgPolynomialCommitments.InitializeAsync();
        _replay = new NativeReplay();
        string genesisPath = StatelessFixtures.PathOf(NativeReplay.Fixture, "l2-genesis.json");
        EezChainRules rules = EezChainRules.FromGenesisFile(genesisPath);
        ChainSpec chainSpec;
        using (FileStream file = File.OpenRead(genesisPath))
            chainSpec = new GethGenesisLoader(new EthereumJsonSerializer()).Load(file);
        EezConfig config = new()
        {
            Enabled = true,
            FollowerEnabled = true,
            L1RpcUrl = "http://l1.test/",
            L1BeaconUrl = "http://beacon.test/",
            L1ChainId = NativeReplay.L1ChainId,
            L1ChainConfigPath = StatelessFixtures.PathOf(NativeReplay.Fixture, "l1-genesis.json"),
            RegistryAddress = NativeReplay.Registry.ToString(),
            RegistryDeployBlock = 1,
            RollupId = NativeReplay.RollupId,
            L1LogScanBlocks = 1_000_000,
        };
        _l1Headers = new HttpClient(new NativeReplay.Headers(_replay)) { BaseAddress = new Uri(config.L1RpcUrl) };
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new TestNethermindModule(new ConfigProvider(
                new FlatDbConfig { Enabled = TestStateBackend.UseFlatDb },
                new PruningConfig { Mode = PruningMode.None }), chainSpec, useTestSpecProvider: false))
            .AddSingleton<IEezConfig>(config)
            .AddSingleton(Substitute.For<IEngineRpcModule>())
            .AddModule(EezTestProfiles.CreateModule(config, rules))
            .AddSingleton<IEezL1Api>(new NativeReplay.L1(_replay))
            .AddSingleton<IL1BlobSource>(new NativeReplay.Blobs(_replay))
            .AddSingleton<IEezL2Engine, IBlockTree, IMainProcessingContext>(static (chain, processing) =>
                new ProcessingEngine(chain, processing.BlockProcessingQueue));
        builder.RegisterInstance(_l1Headers).Keyed<HttpClient>(RollupXModule.NativeL1ClientKey).ExternallyOwned();
        _container = builder.Build();
        IMainProcessingContext processing = _container.Resolve<IMainProcessingContext>();
        processing.BlockProcessingQueue.Start();
        processing.GenesisLoader.Load();
    }

    [TearDown]
    public async Task TearDown()
    {
        await _container.Resolve<IMainProcessingContext>().BlockProcessingQueue.StopAsync();
        _container.Dispose();
        _l1Headers.Dispose();
        _replay.Dispose();
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task Poll_CapturedNativeBatches_DerivesEveryDevnetBlockHash(CancellationToken cancellationToken)
    {
        IBlockTree chain = _container.Resolve<IBlockTree>();
        Hash256[] expected = _replay.L2Hashes;
        Assert.That(chain.Genesis!.Hash, Is.EqualTo(expected[0]), "precondition: the genesis is the devnet's");

        EezFollower follower = _container.Resolve<EezFollower>();
        await follower.Boot(cancellationToken);
        int polls = 0;
        while (await follower.Poll(cancellationToken) == FollowerProgress.Behind)
            Assert.That(++polls, Is.LessThan(expected.Length), "every poll behind the L1 head settles at least one L2 block");

        Hash256?[] derived = [.. Enumerable.Range(0, expected.Length).Select(n => chain.FindHeader((ulong)n, BlockTreeLookupOptions.RequireCanonical)?.Hash)];
        int firstMismatch = Array.FindIndex(derived, n => n is null);
        for (int i = 0; i < derived.Length && firstMismatch < 0; i++)
            if (derived[i] != expected[i]) firstMismatch = i;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstMismatch, Is.EqualTo(-1), firstMismatch < 0 ? "" : $"block {firstMismatch} is {derived[firstMismatch]}, not {expected[firstMismatch]}");
            Assert.That(follower.Heads.Safe.Number, Is.EqualTo((ulong)expected.Length - 1), "the last batch's endpoint is safe");
        }
    }

    /// <summary>The node's engine: a block it is given is processed by the main processor and becomes the head.</summary>
    internal sealed class ProcessingEngine(IBlockTree chain, IBlockProcessingQueue queue) : IEezL2Engine
    {
        public async Task Insert(Block block)
        {
            TaskCompletionSource processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnHead(object? sender, BlockEventArgs args)
            {
                if (args.Block.Hash == block.Hash) processed.TrySetResult();
            }

            void OnInvalid(object? sender, IBlockProcessingQueue.InvalidBlockEventArgs args)
            {
                if (args.InvalidBlock.Hash == block.Hash) processed.TrySetException(new EezFollowerException($"The node finds block {block.Number} invalid."));
            }

            chain.NewHeadBlock += OnHead;
            queue.InvalidBlock += OnInvalid;
            try
            {
                chain.SuggestBlock(block, BlockTreeSuggestOptions.ShouldProcess);
                await processed.Task.WaitAsync(TimeSpan.FromSeconds(30));
            }
            finally
            {
                chain.NewHeadBlock -= OnHead;
                queue.InvalidBlock -= OnInvalid;
            }
        }

        public Task UpdateForkchoice(Hash256 head, Hash256 safe, Hash256 finalized)
        {
            chain.ForkChoiceUpdated(finalized, safe);
            return Task.CompletedTask;
        }

        public Task<bool> SyncTo(Hash256 head, Hash256 finalized) => throw new NotSupportedException();

        public void EnsureSoleDriver() { }
    }
}
