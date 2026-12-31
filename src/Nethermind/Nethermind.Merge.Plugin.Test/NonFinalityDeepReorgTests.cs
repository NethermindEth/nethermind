// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Specs;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Trie.PruningTrieStore;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

/// <summary>
/// A patricia node without finality persists every state up to the pruning boundary. A branch it never executed,
/// forking below the last persisted block, must still be followed through the engine API.
/// </summary>
[TestFixture]
[NonParallelizable]
public class NonFinalityDeepReorgTests : BaseEngineModuleTests
{
    private const int WithdrawalsPerBlock = 256;
    private const int AccountCount = 65536;

    private sealed class PatriciaChain : MergeTestBlockchain
    {
        public PatriciaChain()
        {
            TestTimeout = 600_000;
            UseFlatDb = false;
        }
    }

    // Snap serving raises the pruning boundary to 128, so after 200 blocks the last persisted block is 40 to 72,
    // and after 330 blocks it is 170 to 202. A fork at 20 is below it in both, and beyond its boundary in the second.
    // A branch to 400 passes the old head by more than the boundary and the 32-block snapshot trigger.
    [TestCase(200UL, 20UL, 100UL, TestName = "Follows_branch_forked_below_last_persisted_block")]
    [TestCase(330UL, 20UL, 100UL, TestName = "Follows_branch_forked_beyond_pruning_boundary_of_last_persisted_block")]
    [TestCase(200UL, 20UL, 400UL, TestName = "Follows_branch_forked_below_last_persisted_block_past_old_head_and_restart")]
    public async Task Follows_branch_never_executed_after_non_finality_persist(ulong canonicalTip, ulong forkPoint, ulong branchTip)
    {
        using MergeTestBlockchain producerA = await CreateNode(null);
        using MergeTestBlockchain producerB = await CreateNode(null);
        SharedMemDbFactory dbFactory = new();
        MergeTestBlockchain node = await CreateNode(ConfigureNode, dbFactory);
        Hash256 genesis = node.BlockTree.Genesis!.Hash!;

        List<ExecutionPayloadV3> chainA = [];
        List<ExecutionPayloadV3> chainB = [];
        for (ulong n = 1; n <= forkPoint; n++)
        {
            ExecutionPayloadV3 payload = await Produce(producerA, 'P', 0);
            await Import(producerB, payload, payload.BlockHash);
            chainA.Add(payload);
        }

        for (ulong n = forkPoint + 1; n <= canonicalTip; n++) chainA.Add(await Produce(producerA, 'A', 0));
        for (ulong n = forkPoint + 1; n <= branchTip; n++) chainB.Add(await Produce(producerB, 'B', 6));

        // No finality: the finalized hash stays at genesis.
        try
        {
            foreach (ExecutionPayloadV3 payload in chainA) await Import(node, payload, genesis);
            await node.WaitForCommitted(chainA[^1].BlockHash);
            TrieStore trieStore = (TrieStore)node.Container.Resolve<MainPruningTrieStoreFactory>().PruningTrieStore;
            ulong lastPersisted = await WaitForPersistence(trieStore, canonicalTip);

            Assert.That(forkPoint, Is.LessThan(lastPersisted));

            foreach (ExecutionPayloadV3 payload in chainB)
            {
                await Import(node, payload, genesis);
                await node.WaitForCommitted(payload.BlockHash);
                // Let the prune scheduled by this commit run before the next block.
                await Task.Delay(20);
            }

            // Beyond the old head, only the branch can have been persisted.
            if (branchTip > canonicalTip) Assert.That(await WaitForPersistence(trieStore, branchTip), Is.GreaterThan(canonicalTip));

            // Without finality nothing is deleted, so every branch state stays complete, persisted or not.
            for (int i = 9; i < chainB.Count; i += 10)
            {
                Assert.That(CountMissingNodes(node, chainB[i]), Is.Zero, $"Missing nodes at branch block {chainB[i].BlockNumber}");
            }

            Assert.That(CountMissingNodes(node, chainB[^1]), Is.Zero);
            if (branchTip <= canonicalTip) return;

            // Restart: a new container on the same databases resumes from the branch state that shutdown persisted.
            node.Dispose();
            ulong persistedOnShutdown = trieStore.LastPersistedBlockNumber;
            Assert.That(persistedOnShutdown, Is.GreaterThan(canonicalTip));
            node = await CreateNode(ConfigureNode, dbFactory, restart: true);
            Assert.That(CountMissingNodes(node, chainB[(int)(persistedOnShutdown - forkPoint - 1)]), Is.Zero);
        }
        finally
        {
            node.Dispose();
        }
    }

    private static void ConfigureNode(IPruningConfig config)
    {
        // Snapshot after 32 blocks beyond the boundary instead of 300; same trigger, fewer blocks.
        config.MaxUnpersistedBlockCount = 32;
        // Room for 1 MB of persisted nodes instead of 256 MB, so the branch's reads fill it as on mainnet.
        config.DirtyCacheMb = 1536;
        config.CacheMb = 1537;
    }

    private static async Task<ulong> WaitForPersistence(TrieStore trieStore, ulong head)
    {
        ulong lastPersisted;
        do
        {
            lastPersisted = trieStore.LastPersistedBlockNumber;
            await Task.Delay(500);
        } while (lastPersisted != trieStore.LastPersistedBlockNumber || trieStore.LatestCommittedBlockNumber < head);

        return lastPersisted;
    }

    private static long CountMissingNodes(MergeTestBlockchain node, ExecutionPayloadV3 payload)
    {
        // A missing header would make the walk visit the empty trie and find nothing missing.
        BlockHeader? header = node.BlockTree.FindHeader(payload.BlockHash);
        Assert.That(header, Is.Not.Null, $"No header for block {payload.BlockNumber}");
        Assert.That(header!.StateRoot, Is.EqualTo(payload.StateRoot));
        return node.StateReader.CollectStats(header, node.DbProvider.CodeDb, LimboLogs.Instance).MissingNodes;
    }

    private static async Task<MergeTestBlockchain> CreateNode(Action<IPruningConfig>? configure, IDbFactory? dbFactory = null, bool restart = false)
    {
        PatriciaChain chain = new();
        await chain.BuildMergeTestBlockchain(builder =>
        {
            builder.AddSingleton<ISpecProvider>(new TestSingleReleaseSpecProvider(Cancun.Instance));
            if (dbFactory is not null) builder.AddSingleton(dbFactory);
            // The genesis is already in the databases after a restart.
            if (restart) builder.ConfigureTestConfiguration(conf => conf.SuggestGenesisOnStart = false);
            if (configure is not null)
            {
                builder.AddDecorator<IPruningConfig>((_, config) =>
                {
                    configure(config);
                    return config;
                });
            }
        });
        return chain;
    }

    private static async Task<ExecutionPayloadV3> Produce(MergeTestBlockchain producer, char branch, ulong timestampOffset)
    {
        BlockHeader head = producer.BlockTree.Head!.Header;
        ulong number = head.Number + 1;
        Withdrawal[] withdrawals = new Withdrawal[WithdrawalsPerBlock];
        for (int i = 0; i < withdrawals.Length; i++)
        {
            ulong index = number * WithdrawalsPerBlock + (ulong)i;
            withdrawals[i] = new Withdrawal
            {
                Index = index,
                ValidatorIndex = index,
                Address = new Address(Keccak.Compute($"{branch}-{index % AccountCount}").Bytes[..20]),
                AmountInGwei = 1
            };
        }

        PayloadAttributes attributes = new()
        {
            Timestamp = 1 + 12 * number + timestampOffset,
            PrevRandao = Keccak.Compute($"randao-{branch}-{number}"),
            SuggestedFeeRecipient = TestItem.AddressF,
            Withdrawals = withdrawals,
            // The beacon roots contract writes storage in every block.
            ParentBeaconBlockRoot = Keccak.Compute($"beacon-{branch}-{number}")
        };

        Task improved = producer.WaitForImprovedBlock(head.Hash);
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoice = await producer.EngineRpcModule.engine_forkchoiceUpdatedV3(new(head.Hash!, head.Hash!, head.Hash!), attributes);
        await improved;
        ExecutionPayloadV3 payload = (await producer.EngineRpcModule.engine_getPayloadV3(Bytes.FromHexString(forkchoice.Data.PayloadId!))).Data!.ExecutionPayload;
        await Import(producer, payload, payload.BlockHash);
        return payload;
    }

    // Hands every container the same in-memory databases, as a restart reopens the same directory.
    private sealed class SharedMemDbFactory : IDbFactory
    {
        private readonly MemDbFactory _memDbFactory = new();
        private readonly ConcurrentDictionary<string, object> _dbs = new();

        public IDb CreateDb(DbSettings dbSettings) => (IDb)_dbs.GetOrAdd(dbSettings.DbName, _ => _memDbFactory.CreateDb(dbSettings));

        public IColumnsDb<T> CreateColumnsDb<T>(DbSettings dbSettings) where T : struct, Enum =>
            (IColumnsDb<T>)_dbs.GetOrAdd(dbSettings.DbName, _ => _memDbFactory.CreateColumnsDb<T>(dbSettings));
    }

    private static async Task Import(MergeTestBlockchain chain, ExecutionPayloadV3 payload, Hash256 finalized)
    {
        ResultWrapper<PayloadStatusV1> status = await chain.EngineRpcModule.engine_newPayloadV3(payload, [], payload.ParentBeaconBlockRoot);
        Assert.That(status.Data?.Status, Is.EqualTo(PayloadStatus.Valid), $"newPayload of block {payload.BlockNumber}: {status.Result.Error}");
        ResultWrapper<ForkchoiceUpdatedV1Result> forkchoice = await chain.EngineRpcModule.engine_forkchoiceUpdatedV3(new(payload.BlockHash, finalized, finalized), null);
        Assert.That(forkchoice.Data?.PayloadStatus.Status, Is.EqualTo(PayloadStatus.Valid), $"forkchoiceUpdated to block {payload.BlockNumber}: {forkchoice.Result.Error}");
    }
}
