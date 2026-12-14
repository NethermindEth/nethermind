// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Blocks;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Tracing;
using Nethermind.Config;
using Nethermind.Consensus.Processing;
using Nethermind.Consensus.Receipts;
using Nethermind.Core;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.JsonRpc;
using Nethermind.JsonRpc.Data;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Db;
using Nethermind.Evm.Tracing;
using Nethermind.Logging;
using Nethermind.Merge.Plugin;
using Nethermind.Specs;
using Nethermind.Specs.ChainSpecStyle;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.State.Flat;
using System.Threading;
using Nethermind.State.Flat.History;
using Nethermind.State.OverridableEnv;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Consensus.Test.Receipts;

[TestFixture]
public class ReceiptsRegenerationTests
{
    // Runtime returned by the creation init-codes is empty; only the constructor differs.
    // LOG0 over an empty payload, then RETURN nothing — a successful create that emits one log.
    private static readonly byte[] LogEmittingInitCode = [0x60, 0x00, 0x60, 0x00, 0xa0, 0x60, 0x00, 0x60, 0x00, 0xf3];
    // REVERT immediately — a create that fails, so its receipt carries status 0 and no contract address.
    private static readonly byte[] RevertingInitCode = [0x60, 0x00, 0x60, 0x00, 0xfd];
    // PREVRANDAO, MSTORE at 0, LOG0 the 32 bytes, RETURN nothing — the receipts root commits to the opcode's value.
    private static readonly byte[] PrevRandaoLoggingInitCode = [0x44, 0x60, 0x00, 0x52, 0x60, 0x20, 0x60, 0x00, 0xa0, 0x60, 0x00, 0x60, 0x00, 0xf3];

    public enum Scenario
    {
        LegacyTransfer,
        MultipleTransfers,
        ContractCreationWithLog,
        RevertingCreation,
        AccessListTx
    }

    private BasicTestBlockchain _chain = null!;
    private IShareableOverridableEnvSource<ReceiptsRegenerationEnv> _envSource = null!;
    private ReceiptsRegenerator _regenerator = null!;

    [OneTimeSetUp]
    public async Task Setup()
    {
        // Berlin: EIP-658 (receipt status) and EIP-2718 (typed receipts) are active, but there is no base fee, so
        // simple transactions produce without gas-price juggling. The default mainnet provider would return
        // pre-Byzantium rules at these low block numbers, which the regenerator refuses.
        _chain = await BasicTestBlockchain.Create(builder =>
            builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Berlin.Instance)));

        RegeneratingReceiptsEnvSourceFactory factory = new(
            _chain.Container.Resolve<IOverridableEnvFactory>(),
            _chain.Container.Resolve<ILifetimeScope>(),
            [.. _chain.Container.Resolve<IEnumerable<IBlockValidationModule>>()]);
        _envSource = factory.Create(maxConcurrent: 2);
        _regenerator = new ReceiptsRegenerator(_envSource, _chain.SpecProvider, _chain.EthereumEcdsa, _chain.PoSSwitcher, LimboLogs.Instance);
    }

    [OneTimeTearDown]
    public void TearDown()
    {
        _envSource?.Dispose();
        _chain?.Dispose();
    }

    [TestCase(Scenario.LegacyTransfer)]
    [TestCase(Scenario.MultipleTransfers)]
    [TestCase(Scenario.ContractCreationWithLog)]
    [TestCase(Scenario.RevertingCreation)]
    [TestCase(Scenario.AccessListTx)]
    public async Task Regenerated_receipts_match_the_stored_ones(Scenario scenario)
    {
        Block block = await AddBlock(BuildTransactions(scenario));
        TxReceipt[] stored = _chain.ReceiptStorage.Get(block);
#pragma warning disable NUnit2045 // The successful prerequisite is required before accessing its result.
        Assert.That(stored, Is.Not.Empty, "the scenario must produce at least one receipt");
#pragma warning restore NUnit2045

        Assert.That(_regenerator.TryRegenerate(block, out TxReceipt[] regenerated), Is.True);
        AssertReceiptsMatch(stored, regenerated, block);
    }

    // Storage does not persist the post-merge flag, so a queried block re-executes with it cleared; the regenerator
    // must restore it from the switcher or PREVRANDAO evaluates to the difficulty field instead of the mix hash,
    // and any transaction reading it regenerates receipts that fail the root check.
    [Test]
    public void Regenerates_a_post_merge_block_whose_stored_header_lost_the_flag() =>
        AssertRegeneratesPostMergeBlock(_chain, _envSource, Regenerator(AlwaysPoS.Instance));

    // The production failure arrived as a mainnet-shaped header with TotalDifficulty unset; this pins the real
    // switcher's TD-null derivation end to end, not only the honour-the-switcher contract AlwaysPoS covers.
    [Test]
    public void Regenerates_a_post_merge_block_through_the_real_switcher() =>
        AssertRegeneratesPostMergeBlock(_chain, _envSource, Regenerator(RealSwitcher(Substitute.For<IBlockTree>())));

    // The direct-injection cases above would keep passing if a composition change left the container-resolved
    // regenerator on the NoPoS default; this resolves it from a graph whose switcher registration is overridden
    // the way a merge-enabled node overrides it.
    [Test]
    public async Task Container_resolved_regenerator_uses_the_registered_switcher()
    {
        using RecoverReceiptsBlockchain chain = await RecoverReceiptsBlockchain.Create(builder =>
            builder.AddSingleton<IPoSSwitcher>(ctx => RealSwitcher(ctx.Resolve<IBlockTree>())));

        AssertRegeneratesPostMergeBlock(chain,
            chain.Container.Resolve<IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>(),
            chain.Container.Resolve<ReceiptsRegenerator>());
    }

    [Test]
    public async Task Regenerates_sequentially_when_parallel_execution_asks_for_it()
    {
        List<ProcessingOptions> regenerationRuns = [];
        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<ISpecProvider>(new TestSpecProvider(Berlin.Instance))
            .AddDecorator<IBlockProcessor>((_, inner) => new SequentialRetryRequestingBlockProcessor(inner, regenerationRuns)));
        using IShareableOverridableEnvSource<ReceiptsRegenerationEnv> envSource = new RegeneratingReceiptsEnvSourceFactory(
            chain.Container.Resolve<IOverridableEnvFactory>(),
            chain.Container.Resolve<ILifetimeScope>(),
            [.. chain.Container.Resolve<IEnumerable<IBlockValidationModule>>()]).Create(maxConcurrent: 1);
        ReceiptsRegenerator regenerator = new(envSource, chain.SpecProvider, chain.EthereumEcdsa, chain.PoSSwitcher, LimboLogs.Instance);

        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.PrivateKeyA.Address);
        Block block = await chain.AddBlock(Transfer(nonce));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(regenerator.TryRegenerate(block, out TxReceipt[] regenerated), Is.True);
            Assert.That(regenerated, Has.Length.EqualTo(1));
            Assert.That(regenerationRuns, Is.EqualTo(new[] { RegenerationOptions, RegenerationOptions | ProcessingOptions.ForceSequentialBlockAccessList }));
        }
    }

    private const ProcessingOptions RegenerationOptions = ProcessingOptions.ReadOnlyChain | ProcessingOptions.NoValidation;

    private sealed class SequentialRetryRequestingBlockProcessor(IBlockProcessor inner, List<ProcessingOptions> regenerationRuns) : IBlockProcessor
    {
        public event Action<Block> TransactionsExecuted
        {
            add => inner.TransactionsExecuted += value;
            remove => inner.TransactionsExecuted -= value;
        }

        public (Block Block, TxReceipt[] Receipts) ProcessOne(Block suggestedBlock, ProcessingOptions options,
            IBlockTracer blockTracer, IReleaseSpec spec, CancellationToken token = default)
        {
            if ((options & ~ProcessingOptions.ForceSequentialBlockAccessList) != RegenerationOptions)
            {
                return inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
            }

            regenerationRuns.Add(options);
            if (!options.ContainsFlag(ProcessingOptions.ForceSequentialBlockAccessList))
            {
                throw new BlockProcessor.BlockAccessListSequentialRetryException(suggestedBlock.Header, "parallel execution read a storage-only account");
            }

            return inner.ProcessOne(suggestedBlock, options, blockTracer, spec, token);
        }
    }

    private ReceiptsRegenerator Regenerator(IPoSSwitcher poSSwitcher) => new(
        _envSource, _chain.SpecProvider, _chain.EthereumEcdsa, poSSwitcher, LimboLogs.Instance);

    private static PoSSwitcher RealSwitcher(IBlockTree blockTree) => new(
        new MergeConfig(),
        new SyncConfig(),
        new MemDb(),
        blockTree,
        new TestSpecProvider(Berlin.Instance) { TerminalTotalDifficulty = 1 },
        new ChainSpec(),
        LimboLogs.Instance);

    private static void AssertRegeneratesPostMergeBlock(
        BasicTestBlockchain chain,
        IShareableOverridableEnvSource<ReceiptsRegenerationEnv> envSource,
        ReceiptsRegenerator regenerator)
    {
        BlockHeader parent = chain.BlockTree.Head!.Header;
        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(parent, TestItem.PrivateKeyA.Address);
        Block postMerge = Build.A.Block
            .WithParent(parent)
            .WithDifficulty(0)
            .WithMixHash(TestItem.KeccakB)
            .WithPostMergeFlag(true)
            .WithTransactions(Create(nonce, PrevRandaoLoggingInitCode))
            .TestObject;

        // Ground truth mirroring live processing: execute with the flag intact and commit the resulting receipts
        // root, which captures the logged PREVRANDAO bytes.
        IReleaseSpec spec = chain.SpecProvider.GetSpec(postMerge.Header);
        using (Scope<ReceiptsRegenerationEnv> scope = envSource.BuildAndOverride(parent.Clone()))
        {
            (Block _, TxReceipt[] processed) = scope.Component.BlockProcessor.ProcessOne(
                postMerge, ProcessingOptions.ReadOnlyChain | ProcessingOptions.NoValidation, NullBlockTracer.Instance, spec, CancellationToken.None);
            postMerge.Header.ReceiptsRoot = ReceiptsRootCalculator.Instance.GetReceiptsRoot(processed, spec, postMerge.Header.ReceiptsRoot);
        }
        postMerge.DisposeAccountChanges();
        postMerge.Header.Hash = postMerge.Header.CalculateHash();

        Block reloaded = new(postMerge.Header.Clone(), postMerge.Body);
        reloaded.Header.IsPostMerge = false;
        reloaded.Header.TotalDifficulty = null;

#pragma warning disable NUnit2045 // Each state transition must succeed before the following operation or state check.
        Assert.That(regenerator.TryRegenerate(reloaded, out TxReceipt[] regenerated), Is.True,
            "re-execution must read PREVRANDAO from the mix hash, not the zeroed difficulty");
#pragma warning restore NUnit2045
        Assert.That(ReceiptsRootCalculator.Instance.GetReceiptsRoot(regenerated, spec, reloaded.Header.ReceiptsRoot),
            Is.EqualTo(reloaded.Header.ReceiptsRoot));
        Assert.That(regenerated[0].Logs[0].Data, Is.EqualTo(TestItem.KeccakB.BytesToArray()),
            "the logged PREVRANDAO bytes must be the mix hash itself");
    }

    [TestCase(true, Description = "receipts on disk are served as-is, without re-execution")]
    [TestCase(false, Description = "an empty store falls back to regeneration")]
    public async Task Decorator_prefers_stored_receipts_then_regenerates(bool storedOnDisk)
    {
        Block block = await AddBlock(BuildTransactions(Scenario.ContractCreationWithLog));
        TxReceipt[] stored = _chain.ReceiptStorage.Get(block);

        IReceiptFinder inner = Substitute.For<IReceiptFinder>();
        inner.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(storedOnDisk ? stored : []);
        RegeneratingReceiptFinder finder = new(inner, _chain.ReceiptStorage, _chain.BlockFinder, _regenerator);

        TxReceipt[] served = finder.Get(block);
        if (storedOnDisk)
            Assert.That(served, Is.SameAs(stored), "a populated store short-circuits before any re-execution");
        else
            AssertReceiptsMatch(stored, served, block);
    }

    [Test]
    public async Task Decorator_takes_the_transaction_index_from_stored_receipts_only()
    {
        Block block = await AddBlock(BuildTransactions(Scenario.ContractCreationWithLog));
        Hash256 txHash = block.Transactions[0].Hash!;
        IReceiptFinder inner = Substitute.For<IReceiptFinder>();
        inner.FindTransactionIndex(block, txHash).Returns(0);
        RegeneratingReceiptFinder finder = new(inner, _chain.ReceiptStorage, _chain.BlockFinder, _regenerator);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(finder.FindTransactionIndex(block, txHash), Is.EqualTo(0), "the stored receipts give the index");
            inner.DidNotReceive().Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>());
        }
    }

    [Test]
    public void Decorator_leaves_a_transactionless_block_alone()
    {
        Block genesis = _chain.BlockTree.FindBlock(0, BlockTreeLookupOptions.None)!;

        IReceiptFinder inner = Substitute.For<IReceiptFinder>();
        inner.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([]);
        RegeneratingReceiptFinder finder = new(inner, _chain.ReceiptStorage, _chain.BlockFinder, _regenerator);

        Assert.That(finder.Get(genesis), Is.Empty);
    }

    [Test]
    public void TryRegenerate_refuses_blocks_before_eip658()
    {
        // Pre-EIP-658 receipts carry a post-transaction state root a history-backed scope cannot reproduce, so the
        // guard must short-circuit before touching the env or block tree — hence the bare substitutes.
        ReceiptsRegenerator regenerator = new(
            Substitute.For<IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>(),
            new TestSpecProvider(Frontier.Instance),
            Substitute.For<IEthereumEcdsa>(),
            NoPoS.Instance,
            LimboLogs.Instance);

        Assert.That(regenerator.TryRegenerate(Build.A.Block.TestObject, out _), Is.False);
    }

    // Round-5 finding: a tx-bearing block whose receipts are neither stored nor reproducible must fail loudly -
    // an empty answer reads as "no logs here" to an indexer, which is silently wrong rather than unavailable.
    [Test]
    public async Task Unanswerable_block_throws_instead_of_answering_empty()
    {
        Block block = await AddBlock(BuildTransactions(Scenario.LegacyTransfer));

        // A regenerator that always refuses (pre-EIP-658 rules), paired with an inner finder that has nothing stored.
        ReceiptsRegenerator refusing = new(
            Substitute.For<IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>(),
            new TestSpecProvider(Frontier.Instance),
            Substitute.For<IEthereumEcdsa>(),
            NoPoS.Instance,
            LimboLogs.Instance);
        IReceiptFinder inner = Substitute.For<IReceiptFinder>();
        inner.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns([]);
        IReceiptStorage storage = Substitute.For<IReceiptStorage>();
        storage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(false);
        RegeneratingReceiptFinder finder = new(inner, storage, _chain.BlockFinder, refusing);

        Assert.Throws<ResourceNotFoundException>(() => finder.Get(block));
        Assert.Throws<ResourceNotFoundException>(() => finder.TryGetReceiptsIterator(block.Number, block.Hash!, out _));
    }

    [Test]
    public void Prefetch_forwards_to_inner_receipt_finder([Values(null, true, false)] bool? prefetchBodies)
    {
        PrefetchRecordingReceiptFinder inner = new();
        ReceiptsRegenerator regenerator = new(
            Substitute.For<IShareableOverridableEnvSource<ReceiptsRegenerationEnv>>(),
            new TestSpecProvider(Frontier.Instance),
            Substitute.For<IEthereumEcdsa>(),
            NoPoS.Instance,
            LimboLogs.Instance);
        RegeneratingReceiptFinder finder = new(inner, Substitute.For<IReceiptStorage>(), _chain.BlockFinder, regenerator);
        (ulong Number, ValueHash256 Hash)[] blocks = [(3UL, TestItem.KeccakA.ValueHash256), (5UL, TestItem.KeccakB.ValueHash256)];

        if (prefetchBodies is { } flag)
        {
            finder.Prefetch(blocks, flag);
        }
        else
        {
            finder.Prefetch(blocks);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inner.LastBlocks, Is.EqualTo(blocks));
            Assert.That(inner.LastPrefetchBodies, Is.EqualTo(prefetchBodies));
        }
    }

    private sealed class PrefetchRecordingReceiptFinder : IReceiptFinder
    {
        public (ulong Number, ValueHash256 Hash)[] LastBlocks { get; private set; }
        public bool? LastPrefetchBodies { get; private set; }

        public Hash256 FindBlockHash(Hash256 txHash) => null;
        public TxReceipt[] Get(Block block, bool recover = true, bool recoverSender = true) => [];
        public TxReceipt[] Get(Hash256 blockHash, bool recover = true) => [];
        public bool CanGetReceiptsByHash(ulong blockNumber) => true;
        public bool TryGetReceiptsIterator(ulong blockNumber, Hash256 blockHash, out ReceiptsIterator iterator)
        {
            iterator = default;
            return false;
        }

        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks)
        {
            LastBlocks = blocks.ToArray();
            LastPrefetchBodies = null;
        }

        public void Prefetch(ReadOnlySpan<(ulong Number, ValueHash256 Hash)> blocks, bool prefetchBodies)
        {
            LastBlocks = blocks.ToArray();
            LastPrefetchBodies = prefetchBodies;
        }
    }

    [Test]
    public async Task Wiring_decorates_the_receipt_finder_when_recovery_is_enabled()
    {
        using RecoverReceiptsBlockchain chain = await RecoverReceiptsBlockchain.Create();

        // Resolving the production graph with the flag on must yield the decorator, proving the module composes:
        // the env-source factory, the pooled source, the regenerator, and the IReceiptFinder decoration all resolve.
        Assert.That(chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey), Is.InstanceOf<RegeneratingReceiptFinder>());
    }

    // End to end through the production graph: the body is never persisted, yet a query still answers with the real
    // receipts, and the transaction index - which is what finds the block to regenerate from - survives.
    [Test]
    public async Task Deriving_from_state_serves_receipts_that_were_never_persisted()
    {
        using RecoverReceiptsBlockchain chain = await RecoverReceiptsBlockchain.Create();

        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.PrivateKeyA.Address);
        Transaction transfer = Build.A.Transaction
            .WithChainId(chain.SpecProvider.ChainId)
            .WithNonce(nonce)
            .WithTo(TestItem.AddressD)
            .WithValue(1)
            .WithGasPrice(1)
            .WithGasLimit(GasCostOf.Transaction)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).TestObject;

        Block block = await chain.AddBlock(transfer);

        IDb bodies = chain.Container.Resolve<IColumnsDb<ReceiptsColumns>>().GetColumnDb(ReceiptsColumns.Blocks);
        byte[] bodyKey = new byte[40];
        BinaryPrimitives.WriteUInt64BigEndian(bodyKey, block.Number);
        block.Hash!.Bytes.CopyTo(bodyKey.AsSpan(8));

        // The live storage caches every processed block, so reading through it would be served from memory and would
        // pass even with regeneration removed. A fresh instance over the same database has a cold cache.
        IReceiptFinder cold = ColdFinder(chain);
        TxReceipt[] served = cold.Get(block);
        bool gotIterator = cold.TryGetReceiptsIterator(block.Number, block.Hash!, out ReceiptsIterator iterator);
        int iterated = 0;
        using (iterator)
        {
            while (iterator.TryGetNext(out _)) iterated++;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bodies.KeyExists(bodyKey), Is.False, "the body must never be persisted");
            Assert.That(served, Has.Length.EqualTo(1));
            Assert.That(ReceiptsRootCalculator.Instance.GetReceiptsRoot(served, chain.SpecProvider.GetSpec(block.Header), block.Header.ReceiptsRoot),
                Is.EqualTo(block.Header.ReceiptsRoot));
            Assert.That(gotIterator, Is.True, "eth_getLogs reads receipts through the iterator");
            Assert.That(iterated, Is.EqualTo(1), "the iterator must yield the regenerated receipts, not an empty span");
            Assert.That(chain.ReceiptStorage.FindBlockHash(transfer.Hash!), Is.EqualTo(block.Hash));
        }
    }

    // Consumers reach receipts through whatever the container hands them, and IReceiptStorage also satisfies
    // IReceiptFinder - so a consumer asking for the storage silently bypasses regeneration and the compiler cannot
    // catch it. Building the decorator by hand (ColdFinder) cannot detect that; this resolves the graph instead.
    [Test]
    public async Task Deriving_from_state_serves_receipts_through_the_resolved_eth_module()
    {
        using RecoverReceiptsBlockchain chain = await RecoverReceiptsBlockchain.Create();

        ulong nonce = chain.WorldStateManager.GlobalStateReader.GetNonce(chain.BlockTree.Head!.Header, TestItem.PrivateKeyA.Address);
        Transaction transfer = Build.A.Transaction
            .WithChainId(chain.SpecProvider.ChainId)
            .WithNonce(nonce)
            .WithTo(TestItem.AddressD)
            .WithValue(1)
            .WithGasPrice(1)
            .WithGasLimit(GasCostOf.Transaction)
            .SignedAndResolved(chain.EthereumEcdsa, TestItem.PrivateKeyA).TestObject;

        Block block = await chain.AddBlock(transfer);
        // The live storage caches every processed block, so without a cold cache the read would be served from
        // memory and would pass even with regeneration bypassed - which is exactly the bug this pins.
        ((PersistentReceiptStorage)chain.Container.Resolve<IReceiptStorage>()).ClearCache();

        using ResultWrapper<IEnumerable<ReceiptForRpc>> receipts = chain.Container.Resolve<EthModuleFactory>().Create()
            .eth_getBlockReceipts(new BlockParameter(block.Number));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts.Result.ResultType, Is.EqualTo(ResultType.Success));
            Assert.That(receipts.Data, Has.Exactly(1).Items, "eth_getBlockReceipts must not report a derived block as receipt-less");
            Assert.That(receipts.Data.First().TransactionHash, Is.EqualTo(transfer.Hash));
        }
    }

    private static IReceiptFinder ColdFinder(RecoverReceiptsBlockchain chain)
    {
        IReceiptsRecovery recovery = chain.Container.Resolve<IReceiptsRecovery>();
        PersistentReceiptStorage storage = new(
            chain.Container.Resolve<IColumnsDb<ReceiptsColumns>>(),
            chain.SpecProvider,
            recovery,
            chain.BlockTree,
            chain.Container.Resolve<IBlockStore>(),
            chain.Container.Resolve<IReceiptConfig>());

        return new RegeneratingReceiptFinder(
            new FullInfoReceiptFinder(storage, recovery, chain.BlockFinder),
            storage,
            chain.BlockFinder,
            chain.Container.Resolve<ReceiptsRegenerator>());
    }

    private Task<Block> AddBlock(Transaction[] transactions) => _chain.AddBlock(transactions);

    private Transaction[] BuildTransactions(Scenario scenario)
    {
        ulong nonce = _chain.WorldStateManager.GlobalStateReader.GetNonce(_chain.BlockTree.Head!.Header, TestItem.PrivateKeyA.Address);
        return scenario switch
        {
            Scenario.LegacyTransfer => [Transfer(nonce)],
            Scenario.MultipleTransfers => [Transfer(nonce), Transfer(nonce + 1)],
            Scenario.ContractCreationWithLog => [Create(nonce, LogEmittingInitCode)],
            Scenario.RevertingCreation => [Create(nonce, RevertingInitCode)],
            Scenario.AccessListTx =>
            [
                Build.A.Transaction
                    .WithType(TxType.AccessList)
                    .WithChainId(_chain.SpecProvider.ChainId)
                    .WithNonce(nonce)
                    .WithTo(TestItem.AddressD)
                    .WithValue(1)
                    .WithGasPrice(1)
                    .WithGasLimit(GasCostOf.Transaction)
                    .WithAccessList(AccessList.Empty)
                    .SignedAndResolved(_chain.EthereumEcdsa, TestItem.PrivateKeyA).TestObject
            ],
            _ => throw new System.ArgumentOutOfRangeException(nameof(scenario))
        };
    }

    private static Transaction Transfer(ulong nonce) => Build.A.Transaction
        .WithNonce(nonce)
        .WithTo(TestItem.AddressD)
        .WithValue(1)
        .WithGasLimit(GasCostOf.Transaction)
        .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

    private static Transaction Create(ulong nonce, byte[] initCode) => Build.A.Transaction
        .WithNonce(nonce)
        .WithCode(initCode)
        .WithGasLimit(1_000_000)
        .SignedAndResolved(TestItem.PrivateKeyA).TestObject;

    private void AssertReceiptsMatch(TxReceipt[] expected, TxReceipt[] actual, Block block)
    {
        IReceiptSpec spec = _chain.SpecProvider.GetSpec(block.Header);
        Hash256 expectedRoot = ReceiptsRootCalculator.Instance.GetReceiptsRoot(expected, spec, block.Header.ReceiptsRoot);
        Hash256 actualRoot = ReceiptsRootCalculator.Instance.GetReceiptsRoot(actual, spec, block.Header.ReceiptsRoot);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Has.Length.EqualTo(expected.Length), "receipt count");
            Assert.That(actualRoot, Is.EqualTo(block.Header.ReceiptsRoot), "regenerated root matches the header");
            Assert.That(actualRoot, Is.EqualTo(expectedRoot), "regenerated root matches the stored one");
            for (int i = 0; i < expected.Length; i++)
            {
                Assert.That(actual[i].TxType, Is.EqualTo(expected[i].TxType), $"tx type [{i}]");
                Assert.That(actual[i].StatusCode, Is.EqualTo(expected[i].StatusCode), $"status [{i}]");
                Assert.That(actual[i].GasUsedTotal, Is.EqualTo(expected[i].GasUsedTotal), $"cumulative gas [{i}]");
                Assert.That(actual[i].GasUsed, Is.EqualTo(expected[i].GasUsed), $"gas used [{i}]");
                Assert.That(actual[i].Bloom, Is.EqualTo(expected[i].Bloom), $"bloom [{i}]");
                Assert.That(actual[i].ContractAddress, Is.EqualTo(expected[i].ContractAddress), $"contract address [{i}]");
                Assert.That(actual[i].Logs?.Length ?? 0, Is.EqualTo(expected[i].Logs?.Length ?? 0), $"log count [{i}]");
            }
        }
    }

    private sealed class RecoverReceiptsBlockchain : BasicTestBlockchain
    {
        public static new async Task<RecoverReceiptsBlockchain> Create(Action<ContainerBuilder> configure = null)
        {
            RecoverReceiptsBlockchain chain = new();
            await chain.Build(builder =>
            {
                builder.AddSingleton<ISpecProvider>(new TestSpecProvider(Berlin.Instance));
                configure?.Invoke(builder);
            });

            // TestBlockchain runs no init steps or persist cycles: establish the genesis floor and prove capture
            // through its already-covered completion path (the walk itself is covered by HistoryWriterTests).
            HistoryWriter historyWriter = chain.Container.Resolve<HistoryWriter>();
            historyWriter.SeedGenesis([], chain.BlockTree.Genesis!.StateRoot!);
            historyWriter.CaptureUpTo(
                new StateId(0, chain.BlockTree.Genesis!.StateRoot!),
                chain.Container.Resolve<ISnapshotRepository>(),
                CancellationToken.None);
            return chain;
        }

        protected override IEnumerable<IConfig> CreateConfigs() =>
            [.. base.CreateConfigs(), new ReceiptConfig { DeriveFromState = true }, new FlatDbConfig { Enabled = true, HistoryEnabled = true }];
    }
}
