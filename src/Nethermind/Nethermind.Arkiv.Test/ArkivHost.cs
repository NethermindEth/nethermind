// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Api;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Producers;
using Nethermind.Consensus.Transactions;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Modules;
using Nethermind.Crypto;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.JsonRpc;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Synchronization;
using Nethermind.Serialization.Json;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.Synchronization;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Arkiv.Test;

/// <summary>
/// An Arkiv node for tests: Nethermind's modules, the Merge plugin's and <see cref="ArkivPlugin"/>'s, configured as the
/// Rabdi preset is. It composes the production Arkiv validator, processor, producer and Merge Engine module within a
/// test runner; the test substitutes synchronization services and can prepend a private source of candidates. It runs
/// Arkiv's dev genesis (chain 1337), the chain arkiv-reth v1.0.0 and Nethermind ran side by side. Blocks are built by
/// the registered producer and imported through <c>engine_newPayloadV4</c>. Nethermind's databases are in memory and
/// the native Arkiv store is in a temporary directory, with no peers and nothing to sync.
/// </summary>
internal sealed class ArkivHost : IAsyncDisposable
{
    public const ulong ChainId = 1337;

    /// <summary>Block 0 of the dev genesis as both clients reported it.</summary>
    public static readonly Hash256 GenesisHash = new("0x72727bc333ceeb135a1a900971b5c08c97f13c007605435757bf3a271c065500");

    public static readonly Hash256 GenesisRoot = new("0x76df1e17273b963235561a9ca5032ec694c6a41d79e4c0f39c2d7dea25e5f876");

    /// <summary>The dev genesis carries no base fee, so it gets London's initial one, which Arkiv keeps as the floor.</summary>
    public static readonly UInt256 GenesisBaseFee = Unit.GWei;

    /// <summary>Hardhat's published development keys (not #5, the protocol purge's); the dev genesis funds their accounts.</summary>
    public static readonly PrivateKey[] Keys =
    [
        new("ac0974bec39a17e36ba4a6b4d238ff944bacb478cbed5efcae784d7bf4f2ff80"),
        new("59c6995e998f97a5a0044966f0945389dc9e86dae88c7a8412f4603b6b78690d"),
        new("5de4111afa1a4b94908f83103eb1f1706367c2e68ca870fc3fb9a804cdab365a"),
        new("7c852118294e51e653712a81e05800f419141751be58f605c371e15141b007a6"),
        new("47e179ec197488593b187f80a00eb0da91f1b9d0b13f8733639f19c30a34926a"),
        new("92db14e403b83dfe3df233f83dfa3a0d7096f21ca9b0d6d6b8d88b2b4ec1564e"),
        new("4bbbf85ce3377467afe5d46f804f221813b2bb87f24d81f60f1fcdbf7cbf4356"),
        new("dbda1821b80551c9d65939329250298aa3472ba22feea921c0cf5d620ea67b97"),
        new("2a871d0798f97d79848a013d4936a73bf4cc922c825d33c1cf7073dff6d409c6"),
    ];

    public static readonly Address FeeRecipient = new("0x000000000000000000000000000000000000fee1");

    /// <summary>The dev genesis the node runs, for a chain a test opens over the node's store and database.</summary>
    public static string GenesisFile => Path.Combine(AppContext.BaseDirectory, "TestData", "arkiv-dev-genesis.json");

    private readonly string _directory;
    private readonly PseudoNethermindRunner _runner;
    private readonly CandidateSource _candidates;

    private ArkivHost(string directory, IContainer container, PseudoNethermindRunner runner, CandidateSource candidates)
    {
        _directory = directory;
        Container = container;
        _runner = runner;
        _candidates = candidates;
    }

    public IContainer Container { get; }

    public IEngineRpcModule Engine => Container.Resolve<IEngineRpcModule>();

    /// <summary>The testing namespace: <c>testing_buildBlockV1</c> and <c>testing_commitBlockV1</c>.</summary>
    public ITestingRpcModule Testing => Container.Resolve<ITestingRpcModule>();

    public IBlockTree BlockTree => Container.Resolve<IBlockTree>();

    public ArkivChain Chain => Container.Resolve<ArkivChain>();

    public static IEthereumEcdsa Ecdsa { get; } = new EthereumEcdsa(ChainId);

    /// <summary>Starts a node with the default Arkiv settings: the signature this fixture had before it took them.</summary>
    public static Task<ArkivHost> Start(Action<BlocksConfig>? configure) => Start(configure, null);

    /// <summary>
    /// Starts a node on the dev genesis. <paramref name="configure"/> may change the block settings and
    /// <paramref name="configureArkiv"/> the Arkiv ones; the native library must be built (see <see cref="RabdiFixture.OpenChain"/>).
    /// </summary>
    public static Task<ArkivHost> Start(Action<BlocksConfig>? configure = null, Action<ArkivConfig>? configureArkiv = null) =>
        StartOver(configure, configureArkiv, arkivDb: null);

    /// <summary>
    /// <see cref="Start(Action{BlocksConfig}, Action{ArkivConfig})"/> with <paramref name="arkivDb"/> as the Arkiv
    /// plugin's managed database, which the test can read, or make fail, directly.
    /// </summary>
    public static Task<ArkivHost> Start(Action<BlocksConfig>? configure, Action<ArkivConfig>? configureArkiv, IDb arkivDb) =>
        StartOver(configure, configureArkiv, arkivDb);

    private static async Task<ArkivHost> StartOver(Action<BlocksConfig>? configure, Action<ArkivConfig>? configureArkiv, IDb? arkivDb)
    {
        if (!File.Exists(Path.Combine(AppContext.BaseDirectory, "libarkiv_ffi.so")))
        {
            const string Missing = "libarkiv_ffi.so was not built: build with -p:BuildArkivNative=true to run the Arkiv tests";
            if (Environment.GetEnvironmentVariable("ARKIV_REQUIRE_NATIVE") is not null) Assert.Fail(Missing);
            Assert.Ignore(Missing);
        }

        string directory = Path.Combine(Path.GetTempPath(), $"arkiv-host-{Guid.NewGuid():N}");
        ChainSpec chainSpec = new ChainSpecFileLoader(new EthereumJsonSerializer(), LimboLogs.Instance).LoadEmbeddedOrFromFile(GenesisFile);
        ArkivConfig arkiv = new() { Enabled = true, GenesisFile = GenesisFile, StoreDirectory = Path.Combine(directory, "store") };
        configureArkiv?.Invoke(arkiv);
        // The Rabdi preset's settings (Runner/configs/rabdi.json) and a pruning mode Arkiv supports.
        BlocksConfig blocks = new() { MinGasPrice = 0, TargetBlockGasLimit = 200_000_000, SecondsPerSlot = 2, PreWarming = PreWarmMode.None };
        configure?.Invoke(blocks);
        ConfigProvider configProvider = new(
            arkiv,
            new InitConfig { BaseDbPath = directory },
            new FlatDbConfig { Enabled = false },
            new PruningConfig { Mode = PruningMode.Memory },
            blocks,
            new MergeConfig { Enabled = true, TerminalTotalDifficulty = "0", NewPayloadBlockProcessingTimeout = 60_000 },
            new SyncConfig { FastSync = false, SnapSync = false });

        CandidateSource candidates = new();
        ContainerBuilder builder = new ContainerBuilder()
            .AddModule(new PseudoNethermindModule(chainSpec, configProvider, LimboLogs.Instance))
            .AddModule(new TestEnvironmentModule(TestItem.PrivateKeyA, directory))
            .AddModule(new TestMergeModule())
            .AddModule(new ArkivPlugin(arkiv, chainSpec).Module)
            // The test environment turns pre-warming on; the Rabdi preset has it off.
            .AddDecorator<IBlocksConfig>((_, config) =>
            {
                config.PreWarming = blocks.PreWarming;
                return config;
            })
            // No peers and nothing to sync, as in the Merge plugin's own engine tests.
            .AddSingleton(Substitute.For<ISyncPeerPool>())
            .AddSingleton(Substitute.For<ISyncPointers>())
            .AddSingleton(Substitute.For<ISyncProgressResolver>())
            .AddSingleton<ISyncModeSelector>(new StaticSelector(SyncMode.All))
            .AddSingleton(Substitute.For<IPeerRefresher>())
            // Candidates a test names go to the producer ahead of the pool's.
            .AddDecorator<IBlockProducerTxSourceFactory>((_, inner) => new CandidateSourceFactory(inner, candidates));
        if (arkivDb is not null) builder.AddKeyedSingleton<IDb>(ArkivModule.DbName, arkivDb);
        IContainer container = builder.Build();

        PseudoNethermindRunner runner = container.Resolve<PseudoNethermindRunner>();
        await runner.StartBlockProcessing(default);
        return new ArkivHost(directory, container, runner, candidates);
    }

    /// <summary>
    /// Builds the block after the head with the registered producer (the purge, then <paramref name="candidates"/>, then
    /// the pool), as a payload build does; the block is not imported.
    /// </summary>
    public async Task<Block> Produce(params Transaction[] candidates)
    {
        BlockHeader parent = BlockTree.Head!.Header;
        _candidates.Next = candidates;
        Block? block = await Container.Resolve<IBlockProducer>().BuildBlock(parent, payloadAttributes: NextAttributes(parent));
        return block ?? throw new InvalidOperationException($"no block was built on {parent.ToString(BlockHeader.Format.Short)}");
    }

    /// <summary>The payload attributes of the block after <paramref name="parent"/>, as <see cref="Produce"/> builds it.</summary>
    public static PayloadAttributes NextAttributes(BlockHeader parent) => new()
    {
        Timestamp = parent.Timestamp + 2,
        PrevRandao = Keccak.Compute(parent.Hash!.Bytes),
        SuggestedFeeRecipient = FeeRecipient,
        Withdrawals = [],
        ParentBeaconBlockRoot = Keccak.Zero,
    };

    /// <summary>
    /// <c>engine_newPayloadV4</c> for <paramref name="block"/>; on <c>VALID</c> it also waits for the block to leave the
    /// processing queue, so its receipts and state can be read.
    /// </summary>
    public async Task<PayloadStatusV1> NewPayload(Block block)
    {
        Hash256?[] blobHashes = [.. block.Transactions.SelectMany(static tx => tx.BlobVersionedHashes ?? []).Select(static h => new Hash256(h!))];
        ResultWrapper<PayloadStatusV1> result = await Engine.engine_newPayloadV4(ExecutionPayloadV3.Create(block), blobHashes, block.ParentBeaconBlockRoot, block.ExecutionRequests ?? []);
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        if (result.Data.Status == PayloadStatus.Valid)
        {
            await Container.Resolve<IMainProcessingContext>().BlockProcessingQueue.WaitUntilRemovedAsync(block.Hash!);
        }
        return result.Data;
    }

    /// <summary>Makes <paramref name="block"/> the head (<c>engine_forkchoiceUpdatedV3</c>); its status.</summary>
    public async Task<string> ForkChoice(Block block)
    {
        ResultWrapper<ForkchoiceUpdatedV1Result> result = await Engine.engine_forkchoiceUpdatedV3(new ForkchoiceStateV1(block.Hash!, Keccak.Zero, Keccak.Zero));
        Assert.That(result.Result.ResultType, Is.EqualTo(ResultType.Success), result.Result.Error);
        return result.Data.PayloadStatus.Status;
    }

    /// <summary>Imports <paramref name="block"/> and makes it the head; fails unless both are <c>VALID</c>.</summary>
    public async Task Import(Block block)
    {
        PayloadStatusV1 status = await NewPayload(block);
        Assert.That(status.Status, Is.EqualTo(PayloadStatus.Valid), status.ValidationError);
        string head = await ForkChoice(block);
        Assert.That(head, Is.EqualTo(PayloadStatus.Valid));
    }

    /// <summary>Builds the next block with <paramref name="candidates"/> and imports it.</summary>
    public async Task<Block> ProduceAndImport(params Transaction[] candidates)
    {
        Block block = await Produce(candidates);
        await Import(block);
        return block;
    }

    /// <summary>
    /// <paramref name="template"/> carrying <paramref name="transactions"/> instead, with its transactions root and hash
    /// recomputed; the rest of its header is kept unless a value is given.
    /// </summary>
    public static Block Craft(Block template, Transaction[] transactions, Hash256? stateRoot = null, ulong? gasUsed = null, Hash256? receiptsRoot = null, Bloom? bloom = null)
    {
        BlockHeader header = template.Header.Clone();
        header.TxRoot = TxTrie.CalculateRoot(transactions);
        if (stateRoot is not null) header.StateRoot = stateRoot;
        if (gasUsed is not null) header.GasUsed = gasUsed.Value;
        if (receiptsRoot is not null) header.ReceiptsRoot = receiptsRoot;
        if (bloom is not null) header.Bloom = bloom;
        header.Hash = header.CalculateHash();
        return new Block(header, template.Body.WithChangedTransactions(transactions));
    }

    /// <summary>The rules <paramref name="block"/> is under.</summary>
    public IReleaseSpec Spec(Block block) => Container.Resolve<ISpecProvider>().GetSpec(block.Header);

    /// <summary>The receipts the node stored for <paramref name="block"/>.</summary>
    public TxReceipt[] Receipts(Block block) => Container.Resolve<IReceiptStorage>().Get(block);

    /// <summary>An account in the node's account trie at <paramref name="header"/> (the trie the node keeps beside GolemDB).</summary>
    public (bool Exists, UInt256 Balance, ulong Nonce) TrieAccount(BlockHeader header, Address address) =>
        Container.Resolve<IStateReader>().TryGetAccount(header, address, out AccountStruct account)
            ? (true, account.Balance, (ulong)account.Nonce)
            : (false, UInt256.Zero, 0);

    public async ValueTask DisposeAsync()
    {
        await _runner.DisposeAsync();
        await Container.DisposeAsync();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    /// <summary>What the producer's transaction source yields: the next block's named candidates, then the pool's.</summary>
    private sealed class CandidateSource
    {
        public IReadOnlyList<Transaction> Next { get; set; } = [];
    }

    private sealed class CandidateSourceFactory(IBlockProducerTxSourceFactory inner, CandidateSource candidates) : IBlockProducerTxSourceFactory
    {
        public ITxSource Create() => new Source(inner.Create(), candidates);

        private sealed class Source(ITxSource pool, CandidateSource candidates) : ITxSource
        {
            public bool SupportsBlobs => pool.SupportsBlobs;

            public IEnumerable<MempoolTransaction> GetTransactions(BlockHeader parent, BlockHeader targetBlock, ulong gasLimit, PayloadAttributes? payloadAttributes = null, bool filterSource = false)
            {
                IReadOnlyList<Transaction> named = candidates.Next;
                candidates.Next = [];
                return named.Select(static tx => (MempoolTransaction)tx).Concat(pool.GetTransactions(parent, targetBlock, gasLimit, payloadAttributes, filterSource));
            }
        }
    }
}
