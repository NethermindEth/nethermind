// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Microsoft.Extensions.ObjectPool;
using Nethermind.Blockchain;
using Nethermind.Consensus.ExecutionRequests;
using Nethermind.Consensus.Processing;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Collections;
using Nethermind.Core.Container;
using Nethermind.Core.Crypto;
using Nethermind.Core.Eip2930;
using Nethermind.Core.Specs;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Crypto;
using Nethermind.Core.Test.Modules;
using Nethermind.Core.Threading;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State;
using Nethermind.Trie;
using NUnit.Framework;
using NSubstitute;

namespace Nethermind.Consensus.Test;

[TestFixture]
public class BlockCachePreWarmerTests
{
    private static readonly TimeSpan PendingProbe = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(30);
    private static readonly Address LongLoopContract = new("0x00000000000000000000000000000000000010ad");
    private static readonly StorageCell LongLoopEntered = new(LongLoopContract, 1);
    private static readonly StorageCell LongLoopFinished = new(LongLoopContract, 2);
    // Loops over PackedLoopSlots packed slots and halts unless each one's field above bit 72 is non-zero, as HEX's
    // stakeEnd does dividing by a day's share total.
    private static readonly Address PackedLoopContract = new("0x0000000000000000000000000000000000001007");
    private const int PackedLoopSlots = 32;
    // More copies of it than a block may hand to discovery, each reading cold slots of its own.
    private const int PackedLoopCopies = 20;
    private static Address PackedLoopCopy(int i) => new($"0x00000000000000000000000000000000000021{i:x2}");
    private static UInt256 PackedLoopValue(int slot) => (UInt256.One << 72) | (UInt256)(ulong)(slot + 1);

    private IContainer _container;
    private ILifetimeScope _processingScope;
    private Nethermind.Core.Crypto.Hash256 _genesisStateRoot;
    private readonly KnownParents _parents = new();

    [SetUp]
    public void Setup()
    {
        _container = new ContainerBuilder()
            .AddModule(new TestNethermindModule(Osaka.Instance))
            .AddSingleton<IStateHeaderProvider>(_parents)
            .Build();

        IMainProcessingModule[] mainModules = _container.Resolve<IMainProcessingModule[]>();
        IWorldStateManager wsm = _container.Resolve<IWorldStateManager>();
        IWorldStateScopeProvider scopeProvider = wsm.GlobalWorldState;

        _processingScope = _container.BeginLifetimeScope(b =>
        {
            b.RegisterInstance(scopeProvider).As<IWorldStateScopeProvider>().ExternallyOwned();
            b.RegisterInstance(wsm).As<IWorldStateManager>().ExternallyOwned();
            b.AddModule(mainModules);
        });

        // Seed genesis state for all sender accounts and storage, then capture the root.
        IWorldState worldState = _processingScope.Resolve<IWorldState>();
        using (worldState.BeginScope(IWorldState.PreGenesis))
        {
            worldState.CreateAccount(TestItem.AddressA, 1_000_000.Ether);
            worldState.CreateAccount(TestItem.AddressB, 1_000_000.Ether);
            // Seed storage for BAL-based prewarming tests
            worldState.Set(new StorageCell(TestItem.AddressA, 1), new UInt256(new byte[] { 0x42 }, isBigEndian: true));
            worldState.Set(new StorageCell(TestItem.AddressA, 2), new UInt256(new byte[] { 0x43 }, isBigEndian: true));
            worldState.Set(new StorageCell(TestItem.AddressB, 10), new UInt256(new byte[] { 0x99 }, isBigEndian: true));
            // Contract reading a slot whose index is the value of slot 0: PUSH0 SLOAD SLOAD POP STOP
            byte[] sloadChainCode = [0x5F, 0x54, 0x54, 0x50, 0x00];
            worldState.CreateAccount(TestItem.AddressE, 0);
            worldState.InsertCode(TestItem.AddressE, Keccak.Compute(sloadChainCode), sloadChainCode, Osaka.Instance);
            worldState.Set(new StorageCell(TestItem.AddressE, 0), (UInt256)5);
            worldState.Set(new StorageCell(TestItem.AddressE, 5), (UInt256)7);
            // Contract reading more distinct slots than the discovery cell budget allows
            byte[] sloadManyCode = BuildSloadManyCode(SloadManySlotCount);
            worldState.CreateAccount(TestItem.AddressF, 0);
            worldState.InsertCode(TestItem.AddressF, Keccak.Compute(sloadManyCode), sloadManyCode, Osaka.Instance);
            // Non-empty storage root, or reads short-circuit to defaults without touching the tree
            worldState.Set(new StorageCell(TestItem.AddressF, 0), (UInt256)1);
            byte[] longLoopCode = BuildLongLoopCode();
            byte[] packedLoopCode = BuildPackedLoopCode(PackedLoopSlots);
            worldState.CreateAccount(PackedLoopContract, 0);
            worldState.InsertCode(PackedLoopContract, Keccak.Compute(packedLoopCode), packedLoopCode, Osaka.Instance);
            for (int i = 0; i < PackedLoopSlots; i++) worldState.Set(new StorageCell(PackedLoopContract, (UInt256)(ulong)i), PackedLoopValue(i));
            for (int copy = 0; copy < PackedLoopCopies; copy++)
            {
                worldState.CreateAccount(PackedLoopCopy(copy), 0);
                worldState.InsertCode(PackedLoopCopy(copy), Keccak.Compute(packedLoopCode), packedLoopCode, Osaka.Instance);
                for (int i = 0; i < PackedLoopSlots; i++) worldState.Set(new StorageCell(PackedLoopCopy(copy), (UInt256)(ulong)i), PackedLoopValue(i));
            }
            worldState.CreateAccount(LongLoopContract, 0);
            worldState.InsertCode(LongLoopContract, Keccak.Compute(longLoopCode), longLoopCode, Osaka.Instance);
            worldState.Set(LongLoopEntered, (UInt256)1);
            worldState.Set(LongLoopFinished, (UInt256)1);
            // The EIP-4788 ring buffer: BeaconBlockRootHandler hints nothing unless the account exists, an empty one is
            // dropped on commit, and the cells are only read through the tree while the storage root is non-empty.
            byte[] beaconRootsCode = [0x00];
            worldState.CreateAccount(Eip4788Constants.BeaconRootsAddress, 0);
            worldState.InsertCode(Eip4788Constants.BeaconRootsAddress, Keccak.Compute(beaconRootsCode), beaconRootsCode, Osaka.Instance);
            worldState.Set(new StorageCell(Eip4788Constants.BeaconRootsAddress, 0), (UInt256)1);
            worldState.Commit(Osaka.Instance);
            worldState.CommitTree(0);
            _genesisStateRoot = worldState.StateRoot;
        }

        _parents.Add(BuildParentHeader());
    }

    [TearDown]
    public void TearDown()
    {
        _processingScope?.Dispose();
        _container?.Dispose();
    }

    /// <summary>
    /// Verifies that an env returned to a full pool is disposed immediately.
    /// </summary>
    [Test]
    public void EnvPool_ReturnedBeyondCapacity_IsDisposedImmediately()
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();

        ConcurrentBag<IPrewarmerEnv> created = [];
        ConcurrentBag<IPrewarmerEnv> disposed = [];
        DisposalTrackingPolicy trackingPolicy = new(envFactory, preBlockCaches, created, disposed);

        ObjectPool<IPrewarmerEnv> envPool = new DefaultObjectPoolProvider { MaximumRetained = 1 }.Create(trackingPolicy);

        IPrewarmerEnv first = envPool.Get();
        IPrewarmerEnv second = envPool.Get();
        Assert.That(created.Count, Is.EqualTo(2), "precondition: an empty pool must create one env per overlapping rental");

        envPool.Return(first);
        envPool.Return(second);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(disposed.Count, Is.EqualTo(1), "the env returned beyond pool capacity must be disposed on the spot");
            Assert.That(disposed, Does.Contain(second), "the first return fills the capacity-1 pool, so the second is the evicted one");
        }

        (envPool as IDisposable)?.Dispose();
    }

    /// <summary>
    /// Verifies that envs retained in the pool are disposed when the prewarmer itself is
    /// disposed, releasing their child LifetimeScopes at processing-scope shutdown rather
    /// than waiting for the parent scope to close.
    /// </summary>
    [Test]
    public async Task Dispose_WhenCalled_DisposesRetainedEnvsInPool()
    {
        (BlockCachePreWarmer preWarmer, ConcurrentBag<IPrewarmerEnv> created,
            ConcurrentBag<IPrewarmerEnv> disposed) = CreatePreWarmer(minPoolSize: 10);

        await RunPreWarmCaches(preWarmer, BuildReactiveWarmBlock(), BuildParentHeader(), Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(disposed.Count, Is.EqualTo(0), "no eviction should have occurred with a large pool");
            Assert.That(created.Count, Is.GreaterThanOrEqualTo(1), "at least one env must have been created");
        }

        preWarmer.Dispose();

        Assert.That(disposed.Count, Is.EqualTo(created.Count), "all retained envs must be disposed when the prewarmer is disposed");
    }

    [Test]
    public async Task PreWarmCaches_TinyBlock_SkipsReactiveWarming()
    {
        (BlockCachePreWarmer preWarmer, ConcurrentBag<IPrewarmerEnv> created, _) = CreatePreWarmer(minPoolSize: 10);
        using (preWarmer)
        {
            await RunPreWarmCaches(preWarmer, BuildTwoSenderBlock(), BuildParentHeader(), Osaka.Instance);
        }

        Assert.That(created, Is.Empty, "tiny blocks must not rent reactive warming environments");
    }

    [TestCase(false, "validation", "transactions")]
    [TestCase(true, "preparation", "new transactions")]
    public async Task PreWarmCaches_LogsPurposeAndTransactionCount(bool speculative, string purpose, string transactionDescription)
    {
        TestLogger logger = new();
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(
            parallelExecution: false,
            parallelExecutionBatchRead: false,
            new OneLoggerLogManager(new(logger)));
        Block block = BuildReactiveWarmBlock();

        if (speculative)
        {
            RunSpeculativePreWarm(preWarmer, BuildParentHeader(), Osaka.Instance, block);
        }
        else
        {
            await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(logger.LogList, Has.Some.EqualTo(
                $"Started pre-warming caches for {purpose} of block {block.Number} with {block.Transactions.Length} {transactionDescription}."));
            Assert.That(logger.LogList, Has.Some.EqualTo(
                $"Finished pre-warming caches for {purpose} of block {block.Number} with {block.Transactions.Length} {transactionDescription}."));
        }
    }

    /// <summary>
    /// Verifies that BAL-based prewarming populates the account state cache for all
    /// addresses listed in the BlockAccessList.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_WithBal_PopulatesStateCacheForBalAddresses([Values] bool inclusionListsEnabled)
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges.WithAddress(TestItem.AddressA).TestObject,
                Build.An.AccountChanges.WithAddress(TestItem.AddressB).TestObject)
            .TestObject;

        Block block = Build.A.Block.WithNumber(1)
            .WithGasLimit(30_000_000)
            .WithBlockAccessList(bal)
            .TestObject;

        block.InclusionListTransactions = [Build.A.Transaction.WithGasLimit(21_000).SignedAndResolved(TestItem.PrivateKeyC).TestObject];
        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), inclusionListsEnabled ? Bogota.Instance : Amsterdam.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressC, out _), Is.EqualTo(inclusionListsEnabled));
            Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressA, out _), Is.True, "AddressA is in the BAL and should be pre-warmed");
            Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressB, out _), Is.True, "AddressB is in the BAL and should be pre-warmed");
        }
    }

    /// <summary>
    /// The accounts that large calldata names as ABI address words are read at the start of the block, while the
    /// small integers in the same calldata (here an amount and an offset) are not taken for addresses.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_WarmsTheAccountsLargeCalldataNames()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        using (preWarmer)
        {
            Block block = BuildCalldataAddressBlock(out Address first, out Address second, out Address small);
            using (ArrayPoolList<Address>? collected = BlockCachePreWarmer.CollectCalldataAddresses(block))
            {
                Assert.That(collected, Is.EqualTo(new[] { first, second }), "a repeated word is collected once");
            }

            await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(preBlockCaches.StateCache.TryGetValue(first, out _), Is.True, "a recipient named in calldata is read");
                Assert.That(preBlockCaches.StateCache.TryGetValue(second, out _), Is.True, "a recipient named in calldata is read");
                Assert.That(preBlockCaches.StateCache.TryGetValue(small, out _), Is.False, "a small integer is not an address");
            }
        }
    }

    /// <summary>
    /// The speculative pass runs the address warmer inline ahead of the delta's transaction warming, so the calldata
    /// scan is left to the block, which repeats it with the full fan-out.
    /// </summary>
    [Test]
    public void StartSpeculativePreWarm_LeavesTheAccountsLargeCalldataNamesToTheBlock()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: false, parallelExecutionBatchRead: false);

        RunSpeculativePreWarm(preWarmer, BuildParentHeader(), Osaka.Instance, BuildCalldataAddressBlock(out Address first, out Address second, out _));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressD, out _), Is.True, "the pass still reads the recipients");
            Assert.That(preBlockCaches.StateCache.TryGetValue(first, out _), Is.False, "the calldata scan is left to the block");
            Assert.That(preBlockCaches.StateCache.TryGetValue(second, out _), Is.False, "the calldata scan is left to the block");
        }
    }

    [Test]
    public void SortUnique_KeepsEachSlotOnceWithEachAccountsSlotsAdjacent()
    {
        StorageCell[] slots =
        [
            new(TestItem.AddressB, 2), new(TestItem.AddressA, 7), new(TestItem.AddressB, 1),
            new(TestItem.AddressA, 7), new(TestItem.AddressB, 2), new(TestItem.AddressA, 3)
        ];

        Span<StorageCell> unique = slots.AsSpan().SortUnique(default(StorageCellComparer));

        Address first = TestItem.AddressA.CompareTo(TestItem.AddressB) < 0 ? TestItem.AddressA : TestItem.AddressB;
        Address second = first == TestItem.AddressA ? TestItem.AddressB : TestItem.AddressA;
        UInt256[] firstIndexes = first == TestItem.AddressA ? [3, 7] : [1, 2];
        UInt256[] secondIndexes = first == TestItem.AddressA ? [1, 2] : [3, 7];
        Assert.That(unique.ToArray(), Is.EqualTo(new StorageCell[]
        {
            new(first, firstIndexes[0]), new(first, firstIndexes[1]), new(second, secondIndexes[0]), new(second, secondIndexes[1])
        }));
    }

    [Test]
    public void SortUnique_KeepsEachAccountOnce([Values(0, 1, 5)] int repeats)
    {
        Address[] accounts = new Address[3 * (repeats + 1)];
        for (int i = 0; i < accounts.Length; i++) accounts[i] = (i % 3) switch { 0 => TestItem.AddressC, 1 => TestItem.AddressA, _ => TestItem.AddressB };

        Span<Address> unique = accounts.AsSpan().SortUnique(default(AddressComparer));

        Address[] expected = [TestItem.AddressA, TestItem.AddressB, TestItem.AddressC];
        Array.Sort(expected);
        Assert.That(unique.ToArray(), Is.EqualTo(expected));
    }

    /// <summary>Inclusion-list transactions are scanned after the block's own, as the sender and recipient pass covers them.</summary>
    [Test]
    public void CollectCalldataAddresses_ScansInclusionListTransactionsAfterTheBlocks()
    {
        Block block = BuildCalldataAddressBlock(out Address first, out Address second, out _);
        Address third = new("0x5a52e96bacdabb82fd05763e25335261b270efcb");
        byte[] data = new byte[4 + BlockCachePreWarmer.MinCalldataWordsForAddressWarm * 32];
        third.Bytes.CopyTo(data.AsSpan(4 + 12));
        block.InclusionListTransactions = [Build.A.Transaction.WithData(data).WithTo(TestItem.AddressE).SignedAndResolved(TestItem.PrivateKeyD).TestObject];

        using ArrayPoolList<Address>? collected = BlockCachePreWarmer.CollectCalldataAddresses(block);
        Assert.That(collected, Is.EqualTo(new[] { first, second, third }));
    }

    [Test]
    public void CollectCalldataAddresses_Cancelled_ScansNothing()
    {
        Block block = BuildCalldataAddressBlock(out _, out _, out _);
        using ArrayPoolList<Address>? collected = BlockCachePreWarmer.CollectCalldataAddresses(block, new CancellationToken(canceled: true));
        Assert.That(collected, Is.Null);
    }

    /// <summary>A range reads no further account once the session is cancelled during one of its reads.</summary>
    [Test]
    public void WarmCalldataRange_StopsAtTheFirstAccountAfterCancellation()
    {
        using CancellationTokenSource cancellation = new();
        using ArrayPoolList<Address> addresses = new(4) { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD };
        List<Address> read = [];

        BlockCachePreWarmer.WarmCalldataRange(addresses, 0, addresses.Count, cancellation, (source, address) =>
        {
            read.Add(address);
            source.Cancel();
        }, cancellation.Token);

        Assert.That(read, Is.EqualTo(new[] { TestItem.AddressA }));
    }

    [TestCase("0000000000000000000000000000000000000000000000000000000000000000", false, TestName = "IsAddressWord_Zero_IsNot")]
    [TestCase("00000000000000000000000095323debf3e1084237250e6b17a40b9299d7daf0", true, TestName = "IsAddressWord_LeftPaddedAddress_Is")]
    [TestCase("00000000000000000000000000000001f3e1084237250e6b17a40b9299d7daf0", true, TestName = "IsAddressWord_OnlyTheFourthAddressByteSet_Is")]
    [TestCase("00000000000000000000000000000000f3e1084237250e6b17a40b9299d7daf0", false, TestName = "IsAddressWord_FourLeadingZeroAddressBytes_IsNot")]
    [TestCase("00000000000000000000000001000000000000000000000000000000000000ff", true, TestName = "IsAddressWord_TopAddressByteSet_Is")]
    [TestCase("0000000000000000000000ff95323debf3e1084237250e6b17a40b9299d7daf0", false, TestName = "IsAddressWord_TwelfthPaddingByteSet_IsNot")]
    [TestCase("ff0000000000000000000000ffffffffffffffffffffffffffffffffffffffff", false, TestName = "IsAddressWord_FirstPaddingByteSet_IsNot")]
    public void IsAddressWord_MatchesOnlyLeftPaddedAddresses(string word, bool expected) =>
        Assert.That(BlockCachePreWarmer.IsAddressWord(Bytes.FromHexString(word)), Is.EqualTo(expected));

    /// <summary>
    /// A block whose first transaction's calldata names two addresses as ABI words, one of them twice, beside a small
    /// integer and an offset, padded with two plain transfers: below three transactions a block gets no reactive warm.
    /// </summary>
    private static Block BuildCalldataAddressBlock(out Address first, out Address second, out Address small)
    {
        first = new("0x95323debf3e1084237250e6b17a40b9299d7daf0");
        second = new("0x0e17015cb81c1eb8049764d80e133bf5d6b97d19");
        small = Address.FromNumber(5);
        byte[] data = new byte[4 + 10 * 32];
        first.Bytes.CopyTo(data.AsSpan(4 + 2 * 32 + 12));
        second.Bytes.CopyTo(data.AsSpan(4 + 3 * 32 + 12));
        small.Bytes.CopyTo(data.AsSpan(4 + 4 * 32 + 12));
        first.Bytes.CopyTo(data.AsSpan(4 + 5 * 32 + 12));
        data[4 + 32 - 1] = 0x40;

        return Build.A.Block.WithNumber(1).WithGasLimit(30_000_000)
            .WithTransactions(
                Build.A.Transaction.WithData(data).WithGasLimit(1_000_000).WithTo(TestItem.AddressD).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
                GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000))
            .TestObject;
    }

    /// <summary>
    /// Verifies that BAL-based prewarming populates the storage cache for storage slots
    /// listed as both changed and read-only in the BAL.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_WithBal_PopulatesStorageCacheForBalSlots()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressA)
                    .WithStorageChanges(1, new StorageChange(0, 0xFF)) // slot 1 written
                    .WithStorageReads(2) // slot 2 read-only
                    .TestObject,
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressB)
                    .WithStorageReads(10) // slot 10 read-only
                    .TestObject)
            .TestObject;

        Block block = Build.A.Block.WithNumber(1)
            .WithGasLimit(30_000_000)
            .WithBlockAccessList(bal)
            .TestObject;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Amsterdam.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressA, 1), out _), Is.True, "slot 1 (changed) should be pre-warmed via BAL");
            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressA, 2), out _), Is.True, "slot 2 (read-only) should be pre-warmed via BAL");
            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressB, 10), out _), Is.True, "slot 10 on AddressB should be pre-warmed via BAL");
        }
    }

    /// <summary>
    /// Verifies that when ParallelExecutionBatchRead is disabled, the BAL path is not used
    /// even when a BAL is present and EIP-7928 is enabled.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_WithBalButFlagDisabled_SkipsBalPath()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10, parallelExecutionBatchRead: false);

        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges.WithAddress(TestItem.AddressC).TestObject)
            .TestObject;

        // Block has < 3 txs — with BAL disabled, prewarming is skipped entirely
        Block block = Build.A.Block.WithNumber(1)
            .WithGasLimit(30_000_000)
            .WithBlockAccessList(bal)
            .TestObject;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Amsterdam.Instance);

        Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressC, out _), Is.False, "BAL path should be skipped when ParallelExecutionBatchRead is disabled");
    }

    /// <summary>
    /// Verifies that the BAL path is not triggered for pre-Amsterdam specs even when a
    /// BAL is attached to the block.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_WithBalButPreAmsterdam_UsesSpeculativePath()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges.WithAddress(TestItem.AddressA).TestObject)
            .TestObject;

        // Block has enough txs to trigger speculative prewarming
        Block block = Build.A.Block.WithNumber(1)
            .WithTransactions(BuildReactiveWarmBlock().Transactions)
            .WithGasLimit(30_000_000)
            .WithBlockAccessList(bal)
            .TestObject;

        // Use Osaka which does NOT have EIP-7928 — BAL path should not trigger
        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        // AddressA should still be warmed via speculative tx execution (not BAL path)
        // since it's a sender in the transactions
        Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressA, out _), Is.True, "AddressA should be warmed via speculative execution even without BAL path");
    }

    /// <summary>
    /// Withdrawals are credited at block end, so their recipients must be warmed in the address warmer's
    /// immediate phase, not in a pass that can only start once every transaction has been warmed.
    /// </summary>
    /// <remarks>
    /// Cache presence after the prewarm completes cannot tell the two apart. The transaction warmers are
    /// therefore parked inside their scope setup, which a pass sequenced after them could never outlive,
    /// and the recipient must already be warm while they are still in flight.
    /// </remarks>
    [Test]
    [CancelAfter(30_000)]
    public void PreWarmCaches_WarmsWithdrawalRecipients_WhileTransactionWarmingIsStillInFlight(CancellationToken testToken)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        using ManualResetEventSlim gate = new(initialState: false);
        using CountdownEvent txScopesInFlight = new(2);
        TxWarmGatePolicy policy = new(envFactory, preBlockCaches, gate, txScopesInFlight,
            onTxScope: static () => { },
            onWarmup: static () => { });

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 4,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance);

        // Four senders so both warm workers claim a job and park; the recipient is touched by nothing else.
        Transaction[] txs =
        [
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyD, nonce: 0, gasLimit: 100_000),
        ];
        Block block = Build.A.Block
            .WithTransactions(txs)
            .WithWithdrawals(Build.A.Withdrawal.WithRecipient(TestItem.AddressE).WithAmount(1).TestObject)
            .WithGasLimit(30_000_000)
            .TestObject;

        bool warmedWhileTxsParked;
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader parent = BuildParentHeader();
        using (mainWorldState.BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance);
            try
            {
                Assert.That(txScopesInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                    "precondition: both warm workers must be parked inside their first job's scope setup");

                warmedWhileTxsParked = SpinWait.SpinUntil(
                    () => preBlockCaches.StateCache.TryGetValue(TestItem.AddressE, out _),
                    TimeSpan.FromSeconds(10));
            }
            finally
            {
                gate.Set();
            }

            warmTask.GetAwaiter().GetResult();
        }

        Assert.That(warmedWhileTxsParked, Is.True,
            "withdrawal recipients are warmed in the address warmer's immediate phase, not after the transaction pass");
    }

    /// <summary>
    /// The sender and recipient fan-out, queued behind the transaction workers, runs while those workers are still in
    /// flight; it is never left until the transaction pass is over.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void PreWarmCaches_WarmsSendersAndRecipients_WhileTransactionWarmingIsStillInFlight(CancellationToken testToken)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        using ManualResetEventSlim gate = new(initialState: false);
        using CountdownEvent txScopesInFlight = new(2);
        TxWarmGatePolicy policy = new(envFactory, preBlockCaches, gate, txScopesInFlight,
            onTxScope: static () => { },
            onWarmup: static () => { });

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 4,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance);

        // Four senders so both warm workers claim a job and park; the recipient is read by nothing but the fan-out
        // while they are parked.
        Transaction[] txs =
        [
            Build.A.Transaction.WithNonce(0).WithGasLimit(100_000).WithTo(TestItem.AddressF).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
            Build.A.Transaction.WithNonce(0).WithGasLimit(100_000).WithTo(TestItem.AddressF).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Build.A.Transaction.WithNonce(0).WithGasLimit(100_000).WithTo(TestItem.AddressF).SignedAndResolved(TestItem.PrivateKeyC).TestObject,
            Build.A.Transaction.WithNonce(0).WithGasLimit(100_000).WithTo(TestItem.AddressF).SignedAndResolved(TestItem.PrivateKeyD).TestObject,
        ];
        Block block = Build.A.Block.WithTransactions(txs).WithGasLimit(30_000_000).TestObject;

        bool warmedWhileTxsParked;
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader parent = BuildParentHeader();
        using (mainWorldState.BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance);
            try
            {
                Assert.That(txScopesInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                    "precondition: both warm workers must be parked inside their first job's scope setup");

                warmedWhileTxsParked = SpinWait.SpinUntil(
                    () => preBlockCaches.StateCache.TryGetValue(TestItem.AddressF, out _),
                    TimeSpan.FromSeconds(10));
            }
            finally
            {
                gate.Set();
            }

            warmTask.GetAwaiter().GetResult();
        }

        Assert.That(warmedWhileTxsParked, Is.True,
            "the recipients are warmed by the fan-out while the transaction workers are in flight, not after the transaction pass");
    }

    /// <summary>
    /// A pass that fails before its transaction workers are queued still lets a held sender and recipient fan-out go, so
    /// its session ends without waiting for the session's token to be cancelled.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void PreWarmCaches_APassThatFailsBeforeItsWorkers_LetsTheHeldFanOutGo(CancellationToken testToken)
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        Block block = BuildReactiveWarmBlock();
        block.Header.Beneficiary = TestItem.AddressF;
        BlockHeader parent = BuildParentHeader();
        // Thrown once the address warmer has warmed the coinbase, so it is running when the pass unwinds and joins it.
        preWarmer.BeforeTransactionWorkers = () =>
        {
            SpinWait.SpinUntil(() => testToken.IsCancellationRequested || preBlockCaches.StateCache.TryGetValue(TestItem.AddressF, out _),
                TimeSpan.FromSeconds(10));
            throw new InvalidOperationException("the pass fails before its transaction workers are queued");
        };

        bool ended;
        using (preWarmer)
        using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
        {
            // Disposing the session cancels its token, which lets a fan-out still held go in any case.
            using IDisposable? session = preWarmer.PreWarmCaches(block, parent, Osaka.Instance, testToken);
            Task completion = Task.Run(() => ((PrewarmingSession?)session)?.WaitForCompletion(), testToken);
            ended = completion.Wait(TimeSpan.FromSeconds(10), testToken);
        }

        Assert.That(ended, Is.True, "the session waited for its token to be cancelled");
    }

    /// <summary>
    /// The fan-out over the senders and recipients is queued behind the transaction workers, so they take the worker
    /// budget first. The recipient is read by nothing else before the workers start.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void PreWarmCaches_QueuesTheSenderAndRecipientFanOutBehindTheTransactionWorkers(CancellationToken testToken)
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        Block block = BuildReactiveWarmBlock();
        block.Header.Beneficiary = TestItem.AddressF;
        bool fannedOutFirst = false;
        // Judged by the cache once the wait is over, and the wait ends well before the test is cancelled.
        preWarmer.BeforeTransactionWorkers = () =>
        {
            SpinWait.SpinUntil(
                () => testToken.IsCancellationRequested || preBlockCaches.StateCache.TryGetValue(TestItem.AddressC, out _),
                PendingProbe);
            fannedOutFirst = preBlockCaches.StateCache.TryGetValue(TestItem.AddressC, out _);
        };

        using (preWarmer)
        {
            RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance).GetAwaiter().GetResult();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fannedOutFirst, Is.False);
            Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressC, out _), Is.True);
        }
    }

    /// <summary>
    /// The system access lists are registered through an <c>as IHasAccessList</c> cast, so a decorator over
    /// <see cref="IExecutionRequestsProcessor"/> that stops implementing it would drop the hint with no error.
    /// </summary>
    [Test]
    public void SystemAccessLists_ResolvedFromTheProcessingScope_CoverTheRequestQueueContracts()
    {
        IHasAccessList[] systemAccessLists = _processingScope.Resolve<IHasAccessList[]>();
        IWorldState worldState = _processingScope.Resolve<IWorldState>();
        Block block = Build.A.Block.WithNumber(1).WithGasLimit(30_000_000).TestObject;

        List<Address> hintedAddresses = [];
        using (worldState.BeginScope(BuildParentHeader()))
        {
            foreach (IHasAccessList systemAccessList in systemAccessLists)
            {
                AccessList? accessList = systemAccessList.GetAccessList(block, Amsterdam.Instance);
                if (accessList is null) continue;

                foreach ((Address address, _) in accessList)
                {
                    hintedAddresses.Add(address);
                }
            }
        }

        Assert.That(hintedAddresses, Does.Contain(Eip7002Constants.WithdrawalRequestPredeployAddress)
            .And.Contains(Eip7251Constants.ConsolidationRequestPredeployAddress));
    }

    /// <summary>Prewarming warms a transaction's declared EIP-2930 access-list slots for the main thread.</summary>
    [Test]
    public async Task PreWarmCaches_WarmsAccessList_AndHonorsCancellation()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        StorageCell declaredSlot = new(TestItem.AddressB, 10); // seeded in genesis
        AccessList accessList = new AccessList.Builder()
            .AddAddress(TestItem.AddressB)
            .AddStorage(declaredSlot.Index)
            .Build();

        Transaction[] txs =
        [
            Build.A.Transaction.WithType(TxType.AccessList).WithNonce(0).WithTo(TestItem.AddressC).WithValue(1.Wei)
                .WithAccessList(accessList).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
            Build.A.Transaction.WithNonce(0).WithTo(TestItem.AddressC).WithValue(1.Wei)
                .SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Build.A.Transaction.WithNonce(1).WithTo(TestItem.AddressC).WithValue(1.Wei)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject,
        ];
        Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).TestObject;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        Assert.That(preBlockCaches.StorageCache.TryGetValue(in declaredSlot, out _), Is.True,
            "declared access-list slots are warmed for the main thread");
    }

    /// <summary>
    /// Ending a pass must interrupt a warm transaction mid-execution: block processing waits on the join, so a
    /// warm that runs to completion puts its whole length on the block.
    /// </summary>
    [Test]
    public void PreWarmCaches_Dispose_InterruptsATransactionMidExecution()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        using (preWarmer)
        {
            // Over the block gas limit, so storage discovery never admits it and only the warm pass runs the loop.
            Transaction[] txs =
            [
                Build.A.Transaction.WithNonce(0).WithTo(LongLoopContract).WithGasLimit(200_000_000_000)
                    .SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                Build.A.Transaction.WithNonce(0).WithTo(TestItem.AddressC).WithValue(1.Wei).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
                Build.A.Transaction.WithNonce(1).WithTo(TestItem.AddressC).WithValue(1.Wei).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            ];
            Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).TestObject;
            BlockHeader parent = BuildParentHeader();

            IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
            using (mainWorldState.BeginScope(parent))
            {
                IDisposable? session = preWarmer.PreWarmCaches(block, parent, Osaka.Instance);
                Assert.That(session, Is.Not.Null, "precondition: the block must get a reactive pass");

                bool entered = SpinWait.SpinUntil(() => preBlockCaches.StorageCache.TryGetValue(in LongLoopEntered, out _), DiscoveryTimeout);
                long started = Stopwatch.GetTimestamp();
                session!.Dispose();
                TimeSpan joined = Stopwatch.GetElapsedTime(started);

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(entered, Is.True, "precondition: the warm transaction must be running when the pass ends");
                    Assert.That(preBlockCaches.StorageCache.TryGetValue(in LongLoopFinished, out _), Is.False,
                        "the transaction must stop inside the loop, before the read that follows it");
                    Assert.That(joined, Is.LessThan(TimeSpan.FromSeconds(5)), "the join must not wait out the loop");
                }
            }
        }
    }

    /// <summary>Cancelling storage discovery must interrupt a candidate mid-execution, not wait for it to finish.</summary>
    [Test]
    public void DiscoverAndWarmStorage_Cancellation_InterruptsACandidateMidExecution()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            const ulong gasLimit = 200_000_000_000;
            Transaction loop = Build.A.Transaction.WithGasLimit(gasLimit).WithTo(LongLoopContract)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(loop).WithGasLimit(gasLimit).TestObject;
            using CancellationTokenSource cancellation = new();

            Assert.That(preBlockCaches.StateCache.TryGetValue(LongLoopContract, out _), Is.False, "precondition: the contract starts cold");

            Task discovery = Task.Run(() => preWarmer.DiscoverAndWarmStorage([(0, loop)], block, Osaka.Instance, null, cancellation.Token));
            // Discovery reads the contract account on entering the call, past every check between transactions.
            bool entered = SpinWait.SpinUntil(() => preBlockCaches.StateCache.TryGetValue(LongLoopContract, out _), DiscoveryTimeout);
            cancellation.Cancel();
            bool stopped = discovery.Wait(TimeSpan.FromSeconds(5));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(entered, Is.True, "precondition: the candidate must have entered its call when cancelled");
                Assert.That(stopped, Is.True, "cancellation must not wait out the loop");
            }
        }
    }

    /// <summary>A cancelled token stops the access-list warm (storage-key dimension): live warms the tail slot, cancelled does not.</summary>
    [Test]
    public void WarmUp_AccessList_StopsOnCancellation()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        IWorldState worldState = _processingScope.Resolve<IWorldState>();

        AccessList.Builder builder = new AccessList.Builder().AddAddress(TestItem.AddressB);
        for (int i = 0; i < 256; i++) builder.AddStorage((UInt256)(1000 + i));
        AccessList accessList = builder.Build();
        StorageCell tailSlot = new(TestItem.AddressB, 1255);

        using (worldState.BeginScope(BuildParentHeader()))
        {
            worldState.WarmUp(accessList, CancellationToken.None);
            bool warmedLive = preBlockCaches.StorageCache.TryGetValue(in tailSlot, out _);

            preBlockCaches.StorageCache.Clear();
            worldState.WarmUp(accessList, new CancellationToken(canceled: true));
            bool warmedCancelled = preBlockCaches.StorageCache.TryGetValue(in tailSlot, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(warmedLive, Is.True, "a live token warms the whole access list");
                Assert.That(warmedCancelled, Is.False, "a cancelled token stops the warm before the tail");
            }
        }
    }

    /// <summary>A cancelled token stops the per-address access-list warm (many address-only entries): live warms the tail address, cancelled does not.</summary>
    [Test]
    public void WarmUp_AccessList_StopsOnCancellation_ManyAddresses()
    {
        static Address AddrFromIndex(int i)
        {
            byte[] b = new byte[20];
            b[16] = (byte)(i >> 24); b[17] = (byte)(i >> 16); b[18] = (byte)(i >> 8); b[19] = (byte)i;
            return new Address(b);
        }

        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        IWorldState worldState = _processingScope.Resolve<IWorldState>();

        AccessList.Builder builder = new();
        for (int i = 0; i < 256; i++) builder.AddAddress(AddrFromIndex(i)); // address-only entries, no storage keys
        AccessList accessList = builder.Build();
        Address tail = AddrFromIndex(255);

        using (worldState.BeginScope(BuildParentHeader()))
        {
            worldState.WarmUp(accessList, CancellationToken.None);
            bool warmedLive = preBlockCaches.StateCache.TryGetValue(tail, out _);

            preBlockCaches.StateCache.Clear();
            worldState.WarmUp(accessList, new CancellationToken(canceled: true));
            bool warmedCancelled = preBlockCaches.StateCache.TryGetValue(tail, out _);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(warmedLive, Is.True, "a live token warms every declared address");
                Assert.That(warmedCancelled, Is.False, "a cancelled token stops the per-address warm before the tail");
            }
        }
    }

    /// <summary>
    /// Verifies that the prewarmer does not inherit the <see cref="ProcessingThread.IsBlockProcessingThread"/>
    /// flag from the caller, so speculative EVM work is attributed to the _other* metric counters.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_DoesNotFlowIsBlockProcessingThread_IntoTask()
    {
        bool observedFlag = true;
        using ManualResetEventSlim observed = new(initialState: false);

        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        FlagCapturingPolicy flagPolicy = new(envFactory, preBlockCaches, observed, v => observedFlag = v);
        using BlockCachePreWarmer flagWarmer = new(
            flagPolicy,
            minPoolSize: 10,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance);

        Task prewarmTask = Task.CompletedTask;
        ProcessingThread.IsBlockProcessingThread = true;
        try
        {
            prewarmTask = StartPrewarming(flagWarmer, BuildReactiveWarmBlock(), BuildParentHeader(), Osaka.Instance);
            Assert.That(
                ProcessingThread.IsBlockProcessingThread,
                Is.True,
                "scheduling prewarming must not disturb the caller's thread-local flag");
        }
        finally
        {
            ProcessingThread.IsBlockProcessingThread = false;
        }

        await prewarmTask;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observed.Wait(TimeSpan.FromSeconds(5)), Is.True, "the flag-capturing policy must have been invoked");
            Assert.That(observedFlag, Is.False, "IsBlockProcessingThread must be false inside the prewarmer task");
        }
    }

    /// <summary>
    /// Verifies the prewarmer gate logic: ParallelExecution ON skips speculative prewarming
    /// only when BAL is active for the spec (so parallel execution can actually run); when
    /// BAL is not active, speculative prewarming runs regardless of ParallelExecution.
    /// </summary>
    [TestCase(true, true, true, true, TestName = "ParallelExec ON, BALs ON, BatchRead ON => BAL warming")]
    [TestCase(true, true, false, false, TestName = "ParallelExec ON, BALs ON, BatchRead OFF => skipped")]
    [TestCase(true, false, true, true, TestName = "ParallelExec ON, BALs OFF, BatchRead ON => speculative")]
    [TestCase(true, false, false, true, TestName = "ParallelExec ON, BALs OFF, BatchRead OFF => speculative")]
    [TestCase(false, true, true, true, TestName = "ParallelExec OFF, BALs ON, BatchRead ON => BAL warming")]
    [TestCase(false, false, false, true, TestName = "ParallelExec OFF, BALs OFF, BatchRead OFF => speculative")]
    public async Task PreWarmCaches_GateLogic(bool parallelExecution, bool hasBal, bool batchRead, bool expectWarmed)
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution, batchRead);

        ReadOnlyBlockAccessList? bal = hasBal
            ? Build.A.BlockAccessList
                .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).TestObject)
                .TestObject
            : null;

        // Use Amsterdam (EIP-7928) when testing BALs, Osaka otherwise
        IReleaseSpec spec = hasBal ? Amsterdam.Instance : Osaka.Instance;

        Block block = Build.A.Block.WithNumber(1)
            .WithTransactions(BuildReactiveWarmBlock().Transactions)
            .WithGasLimit(30_000_000)
            .WithBlockAccessList(bal)
            .TestObject;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), spec);

        Assert.That(preBlockCaches.StateCache.TryGetValue(TestItem.AddressA, out _), Is.EqualTo(expectWarmed), $"ParallelExec={parallelExecution}, BALs={hasBal}, BatchRead={batchRead} => warmed={expectWarmed}");
    }

    [Test]
    public async Task ParentReaderEnvPolicy_SharesBalWarmupCachesAndPopulatesMisses()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: true, parallelExecutionBatchRead: true);

        StorageCell warmedCell = new(TestItem.AddressA, 1);
        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(
                Build.An.AccountChanges
                    .WithAddress(TestItem.AddressA)
                    .WithStorageReads(1)
                    .TestObject)
            .TestObject;
        Block block = Build.A.Block.WithNumber(1)
            .WithGasLimit(30_000_000)
            .WithBlockAccessList(bal)
            .TestObject;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Amsterdam.Instance);

        AddressAsKey warmedAddress = TestItem.AddressA;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StateCache.TryGetValue(in warmedAddress, out _), Is.True);
            Assert.That(preBlockCaches.StorageCache.TryGetValue(in warmedCell, out _), Is.True);
        }

        preBlockCaches.StateCache.Set(in warmedAddress, new Account(777UL));
        preBlockCaches.StorageCache.Set(in warmedCell, (UInt256)0x24);

        AddressAsKey missedAddress = TestItem.AddressB;
        StorageCell missedCell = new(TestItem.AddressB, 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StateCache.TryGetValue(in missedAddress, out _), Is.False);
            Assert.That(preBlockCaches.StorageCache.TryGetValue(in missedCell, out _), Is.False);
        }

        BlockCachePreWarmer.ReadOnlyTxProcessingEnvPooledObjectPolicy validationPolicy = new(envFactory, preBlockCaches);
        using IPrewarmerEnv source = validationPolicy.Create();
        using IReadOnlyTxProcessingScope scope = source.Build(BuildParentHeader());

        Assert.That(scope.WorldState.GetBalance(TestItem.AddressA), Is.EqualTo((UInt256)777));
        scope.WorldState.Get(warmedCell, out UInt256 storageValue1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(storageValue1, Is.EqualTo((UInt256)0x24));

            Assert.That(scope.WorldState.GetBalance(TestItem.AddressB), Is.EqualTo(1_000_000.Ether));
        }
        scope.WorldState.Get(missedCell, out UInt256 storageValue2);
#pragma warning disable NUnit2045 // The successful prerequisite is required before accessing its result.
        Assert.That(storageValue2, Is.EqualTo((UInt256)0x99));
#pragma warning restore NUnit2045

        Assert.That(preBlockCaches.StateCache.TryGetValue(in missedAddress, out Account? populatedAccount), Is.True,
            "parallel validation parent readers must populate cache misses");
        Assert.That(populatedAccount!.Balance, Is.EqualTo(1_000_000.Ether));
        Assert.That(preBlockCaches.StorageCache.TryGetValue(in missedCell, out UInt256 populatedStorage), Is.True);
        Assert.That(populatedStorage, Is.EqualTo((UInt256)0x99));
    }

    [TestCase(false, true, false, TestName = "PreWarmCaches_TinyBlockWithoutSpeculativePass_Clears")]
    [TestCase(true, true, true, TestName = "PreWarmCaches_TinyBlockWithSameParent_HandsOff")]
    [TestCase(true, false, false, TestName = "PreWarmCaches_TinyBlockWithDifferentParent_Clears")]
    public async Task PreWarmCaches_TinyBlockHandoffSentinelSurvival(
        bool speculative,
        bool sameParent,
        bool expectHandoff)
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        BlockHeader head = BuildParentHeader();
        BlockHeader parent = sameParent ? head : BuildOtherStateHeader(head);

        if (speculative) RunSpeculativePreWarm(preWarmer, head, Osaka.Instance);

        Assert.That(preWarmer.GetWarmedProducerAccounts(parent.Hash), speculative && sameParent ? Is.SameAs(preBlockCaches) : Is.Null);
        AddressAsKey sentinel = TestItem.AddressD;
        preBlockCaches.StateCache.Set(in sentinel, new Account(123));

        await RunPreWarmCaches(preWarmer, BuildChildBlock(parent), parent, Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preWarmer.GetWarmedProducerAccounts(head.Hash), Is.Null);
            Assert.That(preBlockCaches.StateCache.TryGetValue(in sentinel, out _), Is.EqualTo(expectHandoff),
                "sentinel survives only on a matching-parent handoff");
            Assert.That(nodeStorageCache.Enabled, Is.EqualTo(expectHandoff),
                "RLP caching remains enabled only for a matching-parent tiny-block handoff");
        }
    }

    [Test]
    public async Task PreWarmCaches_CachesPreparedForParent_KeepEntriesWithoutHandoff()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        BlockHeader head = BuildParentHeader();
        preBlockCaches.PrepareFor(head.StateRoot);

        AddressAsKey sentinel = TestItem.AddressD;
        preBlockCaches.StateCache.Set(in sentinel, new Account(123));

        await RunPreWarmCaches(preWarmer, BuildChildBlock(head), head, Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StateCache.TryGetValue(in sentinel, out _), Is.True,
                "entries describing the parent state carry into the block without a speculative pass");
            Assert.That(nodeStorageCache.Enabled, Is.False, "without a handoff or a reactive pass, RLP caching stays off as before");
        }
    }

    [Test]
    public void PreWarmCaches_KeepsTheCachesTheParentBlocksCommitBroughtForward()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        BlockHeader head = BuildParentHeader();
        preBlockCaches.PrepareFor(head.StateRoot);
        AddressAsKey untouched = TestItem.AddressD;
        preBlockCaches.StateCache.Set(in untouched, new Account(456));
        // Processing the block on top of head through the main world state writes its final values back.
        BlockHeader parent = BuildOtherStateHeader(head);

        StartPrewarming(preWarmer, BuildChildBlock(parent), parent, Osaka.Instance).GetAwaiter().GetResult();

        AddressAsKey written = TestItem.AddressA;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StateCache.TryGetValue(in written, out Account? account), Is.True);
            Assert.That(account!.Nonce, Is.EqualTo(1UL), "the committed value replaces the pre-block one");
            Assert.That(preBlockCaches.StateCache.TryGetValue(in untouched, out _), Is.True, "entries the block did not touch carry over");
            Assert.That(preBlockCaches.ValidFor, Is.EqualTo(parent.StateRoot));
        }
    }

    /// <summary>
    /// The block-start system calls race the reactive warm of their own slots; warming them in the idle gap, for the
    /// predicted next header, is the only way they are warm when the block arrives. The hints read state to decide
    /// whether the system contract is deployed, and between blocks the main world state has no scope open, so this
    /// also covers them being evaluated against the prewarmer env.
    /// </summary>
    [Test]
    public void StartSpeculativePreWarm_WarmsTheBeaconRootCellsOfThePredictedTimestamp()
    {
        const ulong predictedTimestamp = 12;
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: false, parallelExecutionBatchRead: false);

        BlockHeader head = BuildParentHeader();
        // No transactions: an idle node must still warm the system slots and the beneficiary for the predicted block.
        Block delta = Build.A.Block
            .WithNumber(head.Number + 1)
            .WithGasLimit(30_000_000)
            .WithParentHash(head.Hash!)
            .WithTimestamp(predictedTimestamp)
            .WithParentBeaconBlockRoot(TestItem.KeccakA)
            .TestObject;
        RunSpeculativePreWarm(preWarmer, head, Osaka.Instance, delta);

        // https://eips.ethereum.org/EIPS/eip-4788 — timestamp % 8191 holds the timestamp, + 8191 the root.
        StorageCell timestampCell = new(Eip4788Constants.BeaconRootsAddress, predictedTimestamp % Eip4788HistoryBufferLength);
        StorageCell rootCell = new(Eip4788Constants.BeaconRootsAddress, predictedTimestamp % Eip4788HistoryBufferLength + Eip4788HistoryBufferLength);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(preBlockCaches.StorageCache.TryGetValue(in timestampCell, out _), Is.True,
                "the idle pass must warm the ring-buffer cell the block-start call writes the timestamp to");
            Assert.That(preBlockCaches.StorageCache.TryGetValue(in rootCell, out _), Is.True,
                "the idle pass must warm the ring-buffer cell the block-start call writes the root to");
        }
    }

    /// <summary>
    /// The hints are fixed for a predicted header, so re-evaluating them on every idle pass is pure waste; only a
    /// missed slot moves the prediction, and with it the EIP-4788 cells the block-start call will read.
    /// </summary>
    [Test]
    public void StartSpeculativePreWarm_ReEvaluatesTheSystemAccessListsOnlyWhenThePredictionMovesSlot()
    {
        CountingAccessListHint hint = new();
        using ILifetimeScope hintScope = _processingScope.BeginLifetimeScope(b => b.AddSingleton<IHasAccessList>(hint));
        using BlockCachePreWarmer preWarmer = CreatePreWarmerWithHints(hintScope);

        BlockHeader head = BuildParentHeader();
        Block sameSlot = BuildEmptyChild(head, timestamp: 12);
        Block missedSlot = BuildEmptyChild(head, timestamp: 24);

        const int sameSlotPasses = 5;
        int passes = 0;
        // Stopping on the hint count would end the session the moment it reached two, which an evaluate-every-pass
        // implementation reaches just as fast; stopping on the pass count runs both predicted slots to the end.
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(
            RunIdleSession(preWarmer, head,
                _ => (Interlocked.Increment(ref passes) <= sameSlotPasses ? sameSlot : missedSlot, Osaka.Instance),
                () => Volatile.Read(ref passes) > sameSlotPasses * 2),
            Is.True, "the idle session must keep running past the pass that moves the prediction");
#pragma warning restore NUnit2045

        Assert.That(hint.Calls, Is.EqualTo(2), "the passes sharing a predicted timestamp must reuse the first warm");
    }

    /// <summary>
    /// A pass whose hints threw warmed nothing, and the address warmer swallows that failure; retiring the predicted
    /// slot on it would leave the system cells cold for the rest of the gap.
    /// </summary>
    [Test]
    public void StartSpeculativePreWarm_APassWhoseHintsFailed_DoesNotRetireThePredictedSlot()
    {
        CountingAccessListHint hint = new(failCalls: 1);
        using ILifetimeScope hintScope = _processingScope.BeginLifetimeScope(b => b.AddSingleton<IHasAccessList>(hint));
        using BlockCachePreWarmer preWarmer = CreatePreWarmerWithHints(hintScope);

        BlockHeader head = BuildParentHeader();
        Block sameSlot = BuildEmptyChild(head, timestamp: 12);

        int passes = 0;
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(
            RunIdleSession(preWarmer, head,
                _ =>
                {
                    Interlocked.Increment(ref passes);
                    return (sameSlot, Osaka.Instance);
                },
                () => Volatile.Read(ref passes) > BlockCachePreWarmer.MaxSystemWarmAttempts * 2),
            Is.True, "the idle session must keep running past the retry and the passes that reuse its warm");
#pragma warning restore NUnit2045

        Assert.That(hint.Calls, Is.EqualTo(2),
            "a pass that never reached its hints must leave the slot open for exactly one retry");
    }

    /// <summary>
    /// The inverse of the case above: a hint that never recovers must not charge a warm pass to every idle pass for
    /// the rest of the gap.
    /// </summary>
    [Test]
    public void StartSpeculativePreWarm_APassWhoseHintsKeepFailing_RetiresThePredictedSlotAfterAFewTries()
    {
        CountingAccessListHint hint = new(failCalls: int.MaxValue);
        using ILifetimeScope hintScope = _processingScope.BeginLifetimeScope(b => b.AddSingleton<IHasAccessList>(hint));
        using BlockCachePreWarmer preWarmer = CreatePreWarmerWithHints(hintScope);

        BlockHeader head = BuildParentHeader();
        Block sameSlot = BuildEmptyChild(head, timestamp: 12);

        int passes = 0;
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(
            RunIdleSession(preWarmer, head,
                _ =>
                {
                    Interlocked.Increment(ref passes);
                    return (sameSlot, Osaka.Instance);
                },
                () => Volatile.Read(ref passes) > BlockCachePreWarmer.MaxSystemWarmAttempts * 2),
            Is.True, "the idle session must keep running well past the attempt cap");
#pragma warning restore NUnit2045

        Assert.That(hint.Calls, Is.EqualTo(BlockCachePreWarmer.MaxSystemWarmAttempts),
            "a slot whose hints keep failing must be retired rather than retried for the rest of the gap");
    }

    /// <summary>
    /// The idle session only runs on a node with a gap to fill; the reactive pass must warm the same hints for the
    /// block it is about to process, for every node that never had one.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_WarmsTheSystemAccessListsOfTheBlockBeingProcessed()
    {
        CountingAccessListHint hint = new();
        using ILifetimeScope hintScope = _processingScope.BeginLifetimeScope(b => b.AddSingleton<IHasAccessList>(hint));
        using BlockCachePreWarmer preWarmer = CreatePreWarmerWithHints(hintScope);

        await RunPreWarmCaches(preWarmer, BuildReactiveWarmBlock(), BuildParentHeader(), Osaka.Instance);

        Assert.That(hint.Calls, Is.EqualTo(1), "the reactive pass must warm the system-contract slots of its own block");
    }

    [Test]
    public void PreWarmCaches_RunsOnLowPriorityThreads_WhenThreadNiceIsSet([Values(0, 5)] int nice, [Values] bool inWorkerGroup)
    {
        ConcurrentBag<string?> threadNames = [];
        IHasAccessList hint = Substitute.For<IHasAccessList>();
        hint.GetAccessList(Arg.Any<Block>(), Arg.Any<IReleaseSpec>()).Returns(_ =>
        {
            threadNames.Add(Thread.CurrentThread.Name);
            return null;
        });
        using ILifetimeScope hintScope = _processingScope.BeginLifetimeScope(b => b.AddSingleton(hint));
        using BlockCachePreWarmer preWarmer = CreatePreWarmerWithHints(hintScope, nice);
        using ManualResetEventSlim coordinatorStarted = new();
        preWarmer.BeforeTransactionWorkers = coordinatorStarted.Set;
        BlockHeader parent = BuildParentHeader();

        using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
        {
            // Block processing prewarms inside its worker group.
            using ParallelUnbalancedWork.WorkerScope? group = inWorkerGroup ? new ParallelUnbalancedWork.WorkerGroup(4).Enter() : null;
            using IDisposable? session = preWarmer.PreWarmCaches(BuildReactiveWarmBlock(), parent, Osaka.Instance);
            // A join before the coordinator starts runs it on this thread.
            Assert.That(coordinatorStarted.Wait(DiscoveryTimeout), Is.True, "the coordinator did not start");
            ((PrewarmingSession?)session)?.WaitForCompletion();
        }

        Assert.That(threadNames, Is.Not.Empty);
        Assert.That(threadNames, nice > 0 ? Is.All.EqualTo("Prewarm worker") : Is.All.Not.EqualTo("Prewarm worker"));
    }

    private const ulong Eip4788HistoryBufferLength = 8191;

    private static Block BuildEmptyChild(BlockHeader head, ulong timestamp) =>
        Build.A.Block.WithGasLimit(30_000_000).WithParentHash(head.Hash!).WithTimestamp(timestamp).TestObject;

    private static BlockCachePreWarmer CreatePreWarmerWithHints(ILifetimeScope hintScope, int threadNice = 0) =>
        new(hintScope.Resolve<PrewarmerEnvFactory>(),
            new BlocksConfig { PreWarming = PreWarmMode.BlockAndMempool, PreWarmStateConcurrency = 2, PreWarmThreadNice = threadNice },
            hintScope.Resolve<NodeStorageCache>(),
            hintScope.Resolve<PreBlockCaches>(),
            LimboLogs.Instance);

    /// <summary>Runs an idle session over <paramref name="nextDelta"/> until <paramref name="until"/> holds, then joins it.</summary>
    /// <returns>Whether <paramref name="until"/> held before the wait timed out.</returns>
    private static bool RunIdleSession(BlockCachePreWarmer preWarmer, BlockHeader head, Func<CancellationToken, (Block Block, IReleaseSpec Spec)?> nextDelta, Func<bool> until)
    {
        using CancellationTokenSource cancellation = new();
        Task session = preWarmer.StartSpeculativePreWarm(head, Osaka.Instance, generation: 1, nextDelta, idlePassDelayMs: 1, cancellation.Token);
        try
        {
            return SpinWait.SpinUntil(until, TimeSpan.FromSeconds(5));
        }
        finally
        {
            cancellation.Cancel();
            session.GetAwaiter().GetResult();
        }
    }

    /// <summary>Counts how often the idle loop asks for the hints; the slots it names are irrelevant.</summary>
    /// <param name="failCalls">How many of the first calls throw, standing in for a hint that cannot read its state.</param>
    private sealed class CountingAccessListHint(int failCalls = 0) : IHasAccessList
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public AccessList GetAccessList(Block block, IReleaseSpec spec)
        {
            if (Interlocked.Increment(ref _calls) <= failCalls) throw new InvalidOperationException("hint state unreadable");

            return new AccessList.Builder().AddAddress(TestItem.AddressD).Build();
        }
    }

    /// <summary>
    /// A session that slipped in before the consumer registered (the BAL sequential-retry scope swap leaves such a
    /// window) must not warm once the consumer reads, or its populators would write another head's state under it.
    /// </summary>
    [Test]
    public void ConsumerScope_Opening_StopsTheRunningSpeculativeSession()
    {
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: false, parallelExecutionBatchRead: false);
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader head = BuildParentHeader();
        using CancellationTokenSource cancellation = new();
        int passes = 0;
        Task session = preWarmer.StartSpeculativePreWarm(head, Osaka.Instance, generation: 1, _ =>
        {
            Interlocked.Increment(ref passes);
            return null;
        }, idlePassDelayMs: 5, cancellation.Token);
        Assert.That(session.IsCompleted, Is.False, "precondition: the speculative session must be running");

        int passesAtOpen;
        using (mainWorldState.BeginScope(head))
        {
            passesAtOpen = Volatile.Read(ref passes);
            Assert.That(session.Wait(DiscoveryTimeout), Is.True, "the stopped session must end");
        }

        Assert.That(Volatile.Read(ref passes), Is.EqualTo(passesAtOpen), "no pass may start once a consumer has opened");
    }

    [Test]
    public void ConsumerScope_Opening_WaitsForASessionInAPass()
    {
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: false, parallelExecutionBatchRead: false);
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader head = BuildParentHeader();
        using CancellationTokenSource cancellation = new();
        using ManualResetEventSlim inPass = new(false);
        // Not disposed: the fallback below may still set it after the test ends.
        ManualResetEventSlim release = new(false);
        // Should the open not wait, the pass is released anyway, so the test fails instead of hanging.
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => release.Set());
        CancellationToken speculativeToken = default;
        Task session = preWarmer.StartSpeculativePreWarm(head, Osaka.Instance, generation: 1, token =>
        {
            speculativeToken = token;
            inPass.Set();
            release.Wait(CancellationToken.None);
            return null;
        }, idlePassDelayMs: 5, cancellation.Token);
        Assert.That(inPass.Wait(DiscoveryTimeout), Is.True, "precondition: the session must be in a pass");

        Task open = Task.Run(() =>
        {
            using (mainWorldState.BeginScope(head)) { }
        });
        // The open is queued to the thread pool: only its stop cancelling the pass shows it reached the session in that pass.
#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
        Assert.That(SpinWait.SpinUntil(() => speculativeToken.IsCancellationRequested, DiscoveryTimeout), Is.True,
            "the open must stop the session while it is in a pass");
#pragma warning restore NUnit2045
        Assert.That(open.Wait(PendingProbe), Is.False, "a session in a pass may still write, so the open waits for it");
        release.Set();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(open.Wait(DiscoveryTimeout), Is.True, "the open goes ahead once the pass ends");
            Assert.That(session.IsCompleted, Is.True);
            Assert.That(preWarmer.SpeculativeSessionPending, Is.False, "the open joined it");
        }
    }

    [Test]
    public void ConsumerScope_Opening_WaitsForASessionWarmingItsDelta()
    {
        using ManualResetEventSlim inWarm = new(false);
        // Not disposed: the fallback below may still set it after the test ends.
        ManualResetEventSlim release = new(false);
        // Should the open not wait, the warm is released anyway, so the test fails instead of hanging.
        _ = Task.Delay(TimeSpan.FromSeconds(10)).ContinueWith(_ => release.Set());
        IHasAccessList hint = Substitute.For<IHasAccessList>();
        hint.GetAccessList(Arg.Any<Block>(), Arg.Any<IReleaseSpec>()).Returns(_ =>
        {
            inWarm.Set();
            release.Wait();
            return null;
        });
        using ILifetimeScope hintScope = _processingScope.BeginLifetimeScope(b => b.AddSingleton<IHasAccessList>(hint));
        using BlockCachePreWarmer preWarmer = CreatePreWarmerWithHints(hintScope);
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader head = BuildParentHeader();
        // An empty delta still warms the system-contract hints, which is where this pass is held.
        Block delta = BuildEmptyChild(head, timestamp: 12);
        using CancellationTokenSource cancellation = new();
        CancellationToken speculativeToken = default;
        Task session = preWarmer.StartSpeculativePreWarm(head, Osaka.Instance, generation: 1, token =>
        {
            speculativeToken = token;
            return (delta, Osaka.Instance);
        }, idlePassDelayMs: 5, cancellation.Token);
        Assert.That(inWarm.Wait(DiscoveryTimeout), Is.True, "precondition: the session must be warming its delta");

        Task open = Task.Run(() =>
        {
            using (mainWorldState.BeginScope(head)) { }
        });
#pragma warning disable NUnit2045 // Completion must be confirmed before inspecting or advancing the operation.
        Assert.That(SpinWait.SpinUntil(() => speculativeToken.IsCancellationRequested, DiscoveryTimeout), Is.True,
            "the open must stop the session while it is warming its delta");
#pragma warning restore NUnit2045
        Assert.That(open.Wait(PendingProbe), Is.False, "a session warming its delta may still write, so the open waits for it");
        release.Set();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(open.Wait(DiscoveryTimeout), Is.True, "the open goes ahead once the warm ends");
            Assert.That(session.IsCompleted, Is.True);
            Assert.That(preWarmer.SpeculativeSessionPending, Is.False, "the open joined it");
        }
    }

    /// <summary>
    /// Stopping a speculative session must also clear another parent's entries when the incoming spec disables warming.
    /// An idle session may finish asynchronously, but it must be cancelled and run no further pass over the cleared caches.
    /// </summary>
    /// <remarks>
    /// Osaka runs as block processing does, under the main state's scope, and plants the sentinel once that scope is open:
    /// opening it clears the caches itself, which would hide a skipped clear. Amsterdam disables warming only with parallel
    /// execution on, and runs without that scope.
    /// </remarks>
    [Test]
    public async Task PreWarmCaches_ForAnotherParent_StopsTheSessionAndClearsOtherHeadEntries([Values] bool specDisablesPreWarming)
    {
        PreBlockCaches caches = _processingScope.Resolve<PreBlockCaches>();
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: specDisablesPreWarming, parallelExecutionBatchRead: false);
        BlockHeader head = BuildParentHeader();
        BlockHeader parent = BuildOtherStateHeader(head);
        using CancellationTokenSource cancellation = new();
        CancellationToken speculativeToken = default;
        int passes = 0;
        Task session = preWarmer.StartSpeculativePreWarm(head, Osaka.Instance, generation: 1, token =>
        {
            speculativeToken = token;
            Interlocked.Increment(ref passes);
            return null;
        }, idlePassDelayMs: 60_000, cancellation.Token);
        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref passes) > 0 && !preWarmer.SpeculativePassActive, DiscoveryTimeout), Is.True,
            "precondition: the session must be waiting out its idle delay");
        AddressAsKey sentinel = TestItem.AddressD;

        // The block builds on another state, so the caches are cleared while the stopped session may not have ended yet.
        if (specDisablesPreWarming)
        {
            PlantSentinel();
            await StartPrewarming(preWarmer, BuildChildBlock(parent), parent, Amsterdam.Instance);
        }
        else
        {
            await RunPreWarmCaches(preWarmer, BuildChildBlock(parent), parent, Osaka.Instance, beforePrewarming: PlantSentinel);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(speculativeToken.IsCancellationRequested, Is.True, "the session is cancelled before execution can use the caches");
            Assert.That(preWarmer.SpeculativePassActive, Is.False, "no speculative pass may overlap execution");
            Assert.That(caches.StateCache.TryGetValue(in sentinel, out _), Is.False, "the caches held another state and are cleared");
        }
        await session.WaitAsync(DiscoveryTimeout);
        Assert.That(Volatile.Read(ref passes), Is.EqualTo(1), "the stopped session runs no further pass over the cleared caches");

        void PlantSentinel() => caches.StateCache.Set(in sentinel, new Account(123));
    }

    [Test]
    public void ConsumerScope_Opening_LeavesASessionBetweenPassesToEndOnItsOwn()
    {
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: false, parallelExecutionBatchRead: false);
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader head = BuildParentHeader();
        using CancellationTokenSource cancellation = new();
        int passes = 0;
        Task session = preWarmer.StartSpeculativePreWarm(head, Osaka.Instance, generation: 1, _ =>
        {
            Interlocked.Increment(ref passes);
            return null;
        }, idlePassDelayMs: 60_000, cancellation.Token);
        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref passes) > 0 && !preWarmer.SpeculativePassActive, DiscoveryTimeout), Is.True,
            "precondition: the session must be waiting out its idle delay");

        using (mainWorldState.BeginScope(head))
        {
            Assert.That(preWarmer.SpeculativeSessionPending, Is.True, "a session between passes is stopped, not waited for");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.Wait(DiscoveryTimeout), Is.True, "the stopped session ends on its own");
            Assert.That(Volatile.Read(ref passes), Is.EqualTo(1), "and starts no further pass");
        }
    }

    [Test]
    public async Task StartSpeculativePreWarm_CancellationInterruptsIdleDelay()
    {
        using BlockCachePreWarmer preWarmer = CreatePreWarmerFromConfig(parallelExecution: false, parallelExecutionBatchRead: false);
        using CancellationTokenSource cancellation = new();
        TaskCompletionSource passStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int passes = 0;
        int cancellationExceptions = 0;
        CancellationToken sessionToken = default;
        Task session = preWarmer.StartSpeculativePreWarm(BuildParentHeader(), Osaka.Instance, generation: 1, token =>
        {
            sessionToken = token;
            Interlocked.Increment(ref passes);
            passStarted.TrySetResult();
            return null;
        }, idlePassDelayMs: 60_000, cancellation.Token);

        try
        {
            await passStarted.Task.WaitAsync(DiscoveryTimeout);
            await Task.Delay(PendingProbe);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.IsCompleted, Is.False, "the session must remain active during the idle delay");
                Assert.That(Volatile.Read(ref passes), Is.EqualTo(1), "the idle delay must throttle subsequent passes");
            }
        }
        finally
        {
            void OnException(object? sender, FirstChanceExceptionEventArgs args)
            {
                if (sessionToken.CanBeCanceled && args.Exception is OperationCanceledException exception && exception.CancellationToken == sessionToken)
                    Interlocked.Increment(ref cancellationExceptions);
            }

            AppDomain.CurrentDomain.FirstChanceException += OnException;
            try
            {
                cancellation.Cancel();
                await session.WaitAsync(DiscoveryTimeout);
            }
            finally
            {
                AppDomain.CurrentDomain.FirstChanceException -= OnException;
            }
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(session.IsCompletedSuccessfully, Is.True);
            Assert.That(cancellationExceptions, Is.Zero, "cancelling the idle delay must not throw");
        }
    }

    [Test]
    public void StartSpeculativePreWarm_WhileABlockExecutes_DoesNotTouchTheCaches()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader head = BuildParentHeader();
        BlockHeader otherHead = Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakB).TestObject;

        // The consumer scope stays open for the whole block, so a late session for another head must stand down.
        using (mainWorldState.BeginScope(head))
        {
            AddressAsKey sentinel = TestItem.AddressD;
            preBlockCaches.StateCache.Set(in sentinel, new Account(123));

            using CancellationTokenSource cancellation = new();
            Task session = preWarmer.StartSpeculativePreWarm(otherHead, Osaka.Instance, generation: 1, _ => null, idlePassDelayMs: 5, cancellation.Token);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(session.IsCompleted, Is.True, "no session may start while a block executes");
                Assert.That(preBlockCaches.StateCache.TryGetValue(in sentinel, out _), Is.True, "the executing block's entries survive");
            }
        }
    }

    [TestCase(true, TestName = "StartSpeculativePreWarm_SameHead_KeepsEntries")]
    [TestCase(false, TestName = "StartSpeculativePreWarm_OtherHead_ClearsEntries")]
    public void StartSpeculativePreWarm_KeepsEntriesOnlyForTheHeadTheyDescribe(bool sameHead)
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        BlockHeader head = BuildParentHeader();
        RunSpeculativePreWarm(preWarmer, head, Osaka.Instance);

        AddressAsKey sentinel = TestItem.AddressD;
        preBlockCaches.StateCache.Set(in sentinel, new Account(123));
        BlockHeader nextHead = sameHead ? head : Build.A.BlockHeader.WithNumber(1).WithStateRoot(TestItem.KeccakB).TestObject;

        using CancellationTokenSource cancellation = new();
        Task session = preWarmer.StartSpeculativePreWarm(nextHead, Osaka.Instance, generation: 2, _ => null, idlePassDelayMs: 5, cancellation.Token);
        bool survived = preBlockCaches.StateCache.TryGetValue(in sentinel, out _);
        cancellation.Cancel();
        session.GetAwaiter().GetResult();

        Assert.That(survived, Is.EqualTo(sameHead), "a new session keeps the caches only when they describe its head");
    }

    [Test]
    public async Task PreWarmCaches_TinyBlockHandoffMarker_IsConsumedOnce()
    {
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        BlockHeader head = BuildParentHeader();
        RunSpeculativePreWarm(preWarmer, head, Osaka.Instance);

        await RunPreWarmCaches(preWarmer, BuildChildBlock(head), head, Osaka.Instance);

        Assert.That(preWarmer.SpeculativeMarkerPublished, Is.False,
            "the tiny-block handoff marker must only be honored once");
    }

    [Test]
    public void StartSpeculativePreWarm_CachesCommittedBaseState_NotSpeculativeWrites()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        RunSpeculativePreWarm(preWarmer, BuildParentHeader(), Osaka.Instance);

        AddressAsKey senderA = TestItem.AddressA;
#pragma warning disable NUnit2045 // The successful prerequisite is required before accessing its result.
        Assert.That(preBlockCaches.StateCache.TryGetValue(in senderA, out Account? cachedA), Is.True,
            "sender A must be warmed by speculative execution");
#pragma warning restore NUnit2045
        Assert.That(cachedA!.Balance, Is.EqualTo(1_000_000.Ether),
            "the cache must hold A's committed balance, not the post-execution (value + gas deducted) balance");
    }

    [Test]
    public async Task PreWarmCaches_AfterHandoff_SkipsSpeculativelyWarmedSenders()
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        int warmups = 0;
        using ManualResetEventSlim openGate = new(initialState: true);
        WarmupCountingPolicy policy = new(envFactory, preBlockCaches, openGate, () => Interlocked.Increment(ref warmups));
        using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 10, concurrency: 2,
            parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);

        BlockHeader head = BuildParentHeader();
        Block reactiveBlock = BuildReactiveWarmBlock();
        RunSpeculativePreWarm(preWarmer, head, Osaka.Instance, reactiveBlock);
        int speculativeWarmups = Volatile.Read(ref warmups);
        Volatile.Write(ref warmups, 0);

        await RunPreWarmCaches(preWarmer, BuildChildBlock(head, reactiveBlock), head, Osaka.Instance);

#pragma warning disable NUnit2045 // Each state transition must succeed before the following operation or state check.
        Assert.That(speculativeWarmups, Is.GreaterThan(0), "precondition: the speculative pass warmed the transactions");
#pragma warning restore NUnit2045
        Assert.That(Volatile.Read(ref warmups), Is.EqualTo(0), "the reactive pass must skip senders already fully warmed speculatively");
    }

    [Test]
    public void GroupTransactionsBySender_SameSenderStaysGroupedInOrder()
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: 100_000)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(2));
            ArrayPoolList<(int Index, Transaction Tx)> senderA = FindGroup(groups, TestItem.AddressA);
            Assert.That(senderA.Count, Is.EqualTo(2));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(senderA[0].Index, Is.EqualTo(0));
                Assert.That(senderA[1].Index, Is.EqualTo(2));
            }
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    // The split threshold is strictly greater-than 4,000,000 aggregate declared gas.
    [TestCase(1_900_000u, 1)]
    [TestCase(2_000_000u, 1)]
    [TestCase(2_000_001u, 2)]
    [TestCase(3_000_000u, 2)]
    public void GroupTransactionsBySender_SplitsOnlyAboveAggregateThreshold(uint gasPerTx, int expectedJobs)
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: gasPerTx),
            GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: gasPerTx)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(expectedJobs));
            if (expectedJobs > 1)
            {
                foreach (BlockCachePreWarmer.WarmupJob job in groups.AsSpan())
                {
                    Assert.That(job.Transactions.Count, Is.EqualTo(1), "a split group must warm per-tx");
                }
            }
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    [Test]
    public void GroupTransactionsBySender_DoesNotSplitSingleHeavyTransaction()
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 5_000_000)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(1), "there is nothing to parallelize within a single transaction");
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    // Below two workers a split cannot add parallelism; it only discards same-sender state
    // propagation. Negative means unlimited, matching ParallelOptions.MaxDegreeOfParallelism.
    [TestCase(1, 1)]
    [TestCase(2, 2)]
    [TestCase(-1, 2)]
    public void GroupTransactionsBySender_SplitsOnlyWithParallelWorkers(int maxWorkers, int expectedJobs)
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 3_000_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: 3_000_000)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(expectedJobs));
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    [Test]
    public void GroupTransactionsBySender_SaturatesAggregateGasInsteadOfWrapping()
    {
        // Without saturation these two declared limits sum to exactly 4,000,000 (mod 2^64),
        // which is not above the threshold, and the wrap would suppress the split.
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: ulong.MaxValue),
            GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: 4_000_001)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(2), "an extreme declared gas limit must saturate, not wrap, the aggregate");
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    [Test]
    public void GroupTransactionsBySender_HoistsHeavyGroupsAndKeepsRestInBlockOrder()
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyB, nonce: 1, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 1_000_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 5_000_000)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(3));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(groups[0].Transactions[0].Tx.SenderAddress, Is.EqualTo(TestItem.AddressA), "heavy group is hoisted to the front");
                Assert.That(groups[1].Transactions[0].Tx.SenderAddress, Is.EqualTo(TestItem.AddressB), "light groups keep block order");
                Assert.That(groups[2].Transactions[0].Tx.SenderAddress, Is.EqualTo(TestItem.AddressC));
            }
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    // Pins the current policy: split children below the individual hoist threshold are ordinary
    // jobs and stay in block order rather than inheriting the parent group's weight.
    [Test]
    public void GroupTransactionsBySender_SplitChildrenBelowHoistThresholdKeepBlockOrder()
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 3_000_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: 3_000_000)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(3));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(groups[0].Transactions[0].Tx.SenderAddress, Is.EqualTo(TestItem.AddressB), "the light sender at block index 0 warms first");
                Assert.That(groups[1].FirstIndex, Is.EqualTo(1));
                Assert.That(groups[2].FirstIndex, Is.EqualTo(2));
            }
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    [Test]
    public void GroupTransactionsBySender_EqualHeavyEstimatesKeepBlockOrder()
    {
        Block block = Build.A.Block.WithNumber(1).WithTransactions(
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 5_000_000),
            GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 5_000_000),
            GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 5_000_000)).TestObject;

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(3));
            for (int i = 0; i < groups.Count; i++)
            {
                Assert.That(groups[i].FirstIndex, Is.EqualTo(i), "equal-estimate heavy jobs tie-break by first block index");
            }
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    [Test]
    public void SelectDiscoveryCandidates_ReturnsNullWhenAllBelowThreshold()
    {
        Transaction belowThreshold = Build.A.Transaction.WithGasLimit(5_000_000).WithTo(TestItem.AddressC)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Block belowThresholdBlock = Build.A.Block.WithNumber(1).WithTransactions(belowThreshold).TestObject;

        Assert.That(BlockCachePreWarmer.SelectDiscoveryCandidates(belowThresholdBlock, speculativelyWarmed: null), Is.Null);
    }

    [Test]
    public void SelectDiscoveryCandidates_PicksHeavyCallsSkippingWarmedAndCreates()
    {
        Transaction heavy = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressD)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction heavyCreate = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(null)
            .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction heavyWarmed = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressD)
            .SignedAndResolved(TestItem.PrivateKeyC).TestObject;
        Transaction belowThreshold = Build.A.Transaction.WithGasLimit(5_000_000).WithTo(TestItem.AddressC)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        // Selection runs while recovery is still in flight, so a pending sender must not drop the candidate.
        Transaction heavyUnrecovered = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressD)
            .SignedAndResolved(TestItem.PrivateKeyD).WithSenderAddress(null).TestObject;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(heavy, heavyCreate, heavyWarmed, belowThreshold, heavyUnrecovered).TestObject;

        List<(int Index, Transaction Tx)>? candidates = BlockCachePreWarmer.SelectDiscoveryCandidates(
            block, speculativelyWarmed: new HashSet<Hash256> { heavyWarmed.Hash! });

        Assert.That(candidates, Is.EqualTo(new[] { (0, heavy), (4, heavyUnrecovered) }));
    }

    [Test]
    public void DiscoverAndWarmStorage_WarmsValueDependentReads()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction heavy = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(heavy).WithGasLimit(30_000_000).TestObject;

            preWarmer.DiscoverAndWarmStorage([(0, heavy)], block, Osaka.Instance, null, CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out UInt256 slot0), Is.True,
                    "the directly-read slot is warmed");
                Assert.That(slot0, Is.EqualTo((UInt256)5), "the warmed value must be the real one, never the speculative placeholder");
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 5), out UInt256 slot5), Is.True,
                    "the slot whose index is slot 0's value requires a second discovery round");
                Assert.That(slot5, Is.EqualTo((UInt256)7), "the warmed value must be the real one, never the speculative placeholder");
            }
        }
    }

    /// <summary>
    /// Two candidates of one contract capture the same cells in each round. The shared budget is charged once per
    /// distinct cell: the duplicate a second capture records is refunded, and the refund creates no extra credit.
    /// The contract reads slot[slot[0]], so the first round finds slot 0 and, through the placeholder 1, slot 1; the
    /// second round, with slot 0 warm, finds slot 5. Three cells: twice that charge without the refunds, less with a
    /// refund too many.
    /// </summary>
    [Test]
    public void DiscoverAndWarmStorage_ChargesASharedBudgetOncePerDistinctCell()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction first = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Transaction second = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(first, second).WithGasLimit(30_000_000).TestObject;
            const int budget = 100;
            StrongBox<int> sharedCells = new(budget);

            preWarmer.DiscoverAndWarmStorage([(0, first), (1, second)], block, Osaka.Instance, null, CancellationToken.None, sharedCells);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out _), Is.True);
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 1), out _), Is.True);
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 5), out _), Is.True);
                Assert.That(sharedCells.Value, Is.EqualTo(budget - 3), "slots 0, 1 and 5, each charged once");
            }
        }
    }

    /// <summary>
    /// A loop over packed slots that divides by an upper field ends at its first slot when every skipped read is 1, so
    /// rounds alone discover one slot each and the rounds run out long before the loop does. The run is repeated with a
    /// placeholder whose every byte is non-zero, which keeps it going to the end.
    /// </summary>
    [Test]
    public void DiscoverAndWarmStorage_RetriesAHaltedRunWithEveryPackedFieldNonZero()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction tx = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(PackedLoopContract)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(tx).WithGasLimit(30_000_000).TestObject;

            preWarmer.DiscoverAndWarmStorage([(0, tx)], block, Osaka.Instance, null, CancellationToken.None);

            StorageCell last = new(PackedLoopContract, (UInt256)(ulong)(PackedLoopSlots - 1));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(preBlockCaches.StorageCache.TryGetValue(in last, out UInt256 value), Is.True,
                    "the loop's last slot is discovered, far past what one slot per round would reach");
                Assert.That(value, Is.EqualTo(PackedLoopValue(PackedLoopSlots - 1)), "the warmed value is the real one");
            }
        }
    }

    /// <summary>
    /// A warm that keeps reading cold slots, below the gas a transaction needs to be picked for discovery up front, hands
    /// its transaction to discovery; one that reads a couple of slots does not.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_HandsAWarmCaughtInColdReadsToDiscovery()
    {
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        Assert.That(PackedLoopSlots, Is.GreaterThan(BlockCachePreWarmer.ColdReadsBeforeDiscovery));

        Block block = BuildPackedLoopBlock(gasLimit: 1_000_000);

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        Assert.That(preWarmer.DiscoveryHandOffCount, Is.EqualTo(1), "only the warm reading a chain of cold slots is handed off");
    }

    [Test]
    public async Task PreWarmCaches_HandsOffWhenTheSpecHasAccessListsButTheBlockCarriesNone()
    {
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);
        Assert.That(preWarmer.IsBalReadWarmingEnabled(Amsterdam.Instance), Is.True);

        // A block being produced has no access list yet, so its warms execute its transactions.
        Block block = BuildPackedLoopBlock(gasLimit: 1_000_000);

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Amsterdam.Instance);

        Assert.That(preWarmer.DiscoveryHandOffCount, Is.EqualTo(1), "the warm reading a chain of cold slots is handed off");
    }

    [Test]
    public async Task PreWarmCaches_LeavesAnUpFrontDiscoveryCandidateToTheUpFrontDiscovery()
    {
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        Block block = BuildPackedLoopBlock(gasLimit: 12_000_000);

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        Assert.That(preWarmer.DiscoveryHandOffCount, Is.Zero, "a transaction above the gas threshold is discovered up front");
    }

    /// <summary>
    /// A block whose first transaction runs the packed-slot loop with <paramref name="gasLimit"/>, followed by two
    /// plain transfers: below three transactions a block gets no reactive warm at all.
    /// </summary>
    private static Block BuildPackedLoopBlock(ulong gasLimit) =>
        Build.A.Block.WithNumber(1).WithGasLimit(30_000_000)
            .WithTransactions(
                Build.A.Transaction.WithGasLimit(gasLimit).WithTo(PackedLoopContract).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
                GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
                GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000))
            .TestObject;

    [Test]
    public async Task PreWarmCaches_CapsTheHandOffsOfOneBlock()
    {
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 10);

        Transaction[] transactions = new Transaction[PackedLoopCopies];
        for (int i = 0; i < PackedLoopCopies; i++)
        {
            transactions[i] = Build.A.Transaction.WithNonce((ulong)i).WithGasLimit(1_000_000).WithTo(PackedLoopCopy(i)).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        }

        Block block = Build.A.Block.WithNumber(1).WithGasLimit(30_000_000).WithTransactions(transactions).TestObject;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        Assert.That(preWarmer.DiscoveryHandOffCount, Is.EqualTo(16), "every warm reads a chain of cold slots, but a block hands off at most 16");
    }

    [TestCase(new byte[] { 0x4e, 0x48, 0x7b, 0x71, 0x00 }, "revert", true, TestName = "Panic revert")]
    [TestCase(new byte[0], "BadInstruction", true, TestName = "Halt")]
    [TestCase(new byte[0], "revert", false, TestName = "Revert without data")]
    [TestCase(new byte[] { 0x08, 0xc3, 0x79, 0xa0, 0x00 }, "deadline passed", false, TestName = "Error(string) revert")]
    public void PlaceholderFailureTracer_CountsOnlyFailuresAPlaceholderCanCause(byte[] output, string error, bool counted)
    {
        BlockCachePreWarmer.PlaceholderFailureTracer tracer = new();
        tracer.MarkAsFailed(TestItem.AddressA, default, output, error);
        Assert.That(tracer.Failed, Is.EqualTo(counted));
    }

    [Test]
    public void ColdReadWatch_CallsBackOnceAtTheThreshold()
    {
        CountingColdReadHandler handler = new();
        object item = new();
        ColdReadWatch.Arm(3, handler, 7, item);
        try
        {
            ColdReadWatch.Read();
            ColdReadWatch.Read();
            Assert.That(handler.Calls, Is.Zero, "below the threshold");
            ColdReadWatch.Read();
            ColdReadWatch.Read();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(handler.Calls, Is.EqualTo(1), "once, at the threshold");
                Assert.That(handler.LastIndex, Is.EqualTo(7));
                Assert.That(handler.LastItem, Is.SameAs(item));
            }
        }
        finally
        {
            ColdReadWatch.Disarm();
        }

        ColdReadWatch.Read();
        Assert.That(handler.Calls, Is.EqualTo(1), "nothing counts once disarmed");
    }

    [Test]
    public void ColdReadWatch_ArmingAllocatesNothing()
    {
        CountingColdReadHandler handler = new();
        object item = new();
        // The first arm on a thread allocates its thread-static storage.
        ColdReadWatch.Arm(3, handler, 0, item);
        ColdReadWatch.Disarm();

        // The runtime can allocate on this thread while it tiers up the loop (OSR), so keep the best of a few rounds.
        long allocated = long.MaxValue;
        for (int round = 0; round < 5 && allocated != 0; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1_000; i++)
            {
                ColdReadWatch.Arm(3, handler, i, item);
                ColdReadWatch.Read();
                ColdReadWatch.Disarm();
            }

            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.That(allocated, Is.Zero, "every warmed transaction arms the watch");
    }

    private sealed class CountingColdReadHandler : IColdReadHandler
    {
        public int Calls;
        public int LastIndex = -1;
        public object? LastItem;

        public void OnColdReads(int index, object? item)
        {
            Calls++;
            LastIndex = index;
            LastItem = item;
        }
    }

    [Test]
    public void DiscoverAndWarmStorage_SkipsCandidatesMainThreadHasStarted()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction heavy = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(heavy).WithGasLimit(30_000_000).TestObject;

            preWarmer.OnBeforeTxExecution(); // main thread reports it has started tx[0]

            preWarmer.DiscoverAndWarmStorage([(0, heavy)], block, Osaka.Instance, null, CancellationToken.None);

            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out _), Is.False,
                "a candidate the main thread has already started must not be re-executed by discovery");
        }
    }

    /// <summary>
    /// Selection runs while recovery is in flight, so the heaviest candidates - the ones ascending recovery reaches
    /// last - routinely arrive without a sender. Discovery waits for one rather than dropping the candidate.
    /// </summary>
    [Test]
    public void DiscoverAndWarmStorage_WaitsForACandidateWhoseSenderIsStillPending()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction heavy = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Address sender = heavy.SenderAddress!;
            heavy.SenderAddress = null;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(heavy).WithGasLimit(30_000_000).TestObject;
            FakeSenderRecovery recovery = new();

            using CancellationTokenSource cts = new();
            Task discovery = Task.Run(() =>
                preWarmer.DiscoverAndWarmStorage([(0, heavy)], block, Osaka.Instance, recovery, cts.Token));

            try
            {
                // Discovery cannot finish while the sender is missing, so completing here is the regression:
                // the candidate was dropped rather than waited for. Pending is also the handshake - the sender
                // below is published with the wait demonstrably in progress.
                Assert.That(discovery.Wait(PendingProbe), Is.False, "discovery must wait for the sender, not drop the candidate");

                recovery.Publish(heavy, sender);

#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
                Assert.That(discovery.Wait(DiscoveryTimeout), Is.True, "the wait must end when the sender lands");
#pragma warning restore NUnit2045
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out _), Is.True,
                    "the candidate must be discovered once its sender arrives");
            }
            finally
            {
                cts.Cancel();
                discovery.Wait(DiscoveryTimeout);
            }
        }
    }

    /// <summary>
    /// The sender may never arrive at all, so the wait is bounded by the main thread reaching the candidate: past that
    /// point discovering its reads only contends with the execution that is already doing them.
    /// </summary>
    [Test]
    public void DiscoverAndWarmStorage_StopsWaitingForASenderOnceTheMainThreadArrives()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction heavy = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).WithSenderAddress(null).TestObject;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(heavy).WithGasLimit(30_000_000).TestObject;
            FakeSenderRecovery recovery = new();

            using CancellationTokenSource cts = new();
            Task discovery = Task.Run(() =>
                preWarmer.DiscoverAndWarmStorage([(0, heavy)], block, Osaka.Instance, recovery, cts.Token));

            try
            {
                // Pending means the wait is in progress, so the main thread below arrives inside it rather than
                // before the skip test that opens the candidate.
                Assert.That(discovery.Wait(PendingProbe), Is.False, "discovery must wait for the sender, not drop the candidate");

                preWarmer.OnBeforeTxExecution();

#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
                Assert.That(discovery.Wait(DiscoveryTimeout), Is.True, "the wait must end when the main thread arrives");
#pragma warning restore NUnit2045
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out _), Is.False,
                    "a candidate the main thread has reached must not be re-executed by discovery");
            }
            finally
            {
                cts.Cancel();
                discovery.Wait(DiscoveryTimeout);
            }
        }
    }

    /// <summary>
    /// A candidate whose sender is still pending does not hold the round: the cells the ready candidates discover are
    /// warmed while it waits, and it is discovered once its sender lands.
    /// </summary>
    [Test]
    public void DiscoverAndWarmStorage_APendingSenderDoesNotHoldBackTheReadyCandidates()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction ready = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            // Gas for a few of F's reads: at 12M it discovers thousands of cells, whose warm-up can evict F's slot 0
            // from the set-associative cache.
            Transaction pending = Build.A.Transaction.WithGasLimit(50_000).WithTo(TestItem.AddressF)
                .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
            Address sender = pending.SenderAddress!;
            pending.SenderAddress = null;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(ready, pending).WithGasLimit(30_000_000).TestObject;
            FakeSenderRecovery recovery = new();

            using CancellationTokenSource cts = new();
            Task discovery = Task.Run(() =>
                preWarmer.DiscoverAndWarmStorage([(0, ready), (1, pending)], block, Osaka.Instance, recovery, cts.Token));

            try
            {
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
                Assert.That(SpinWait.SpinUntil(() => preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out _), DiscoveryTimeout), Is.True,
                    "the ready candidate's reads must be warmed while the other is still waiting for its sender");
#pragma warning restore NUnit2045
                // Pending is the handshake as well: the sender below lands with the wait demonstrably in progress.
                Assert.That(discovery.Wait(PendingProbe), Is.False, "discovery must wait for the pending sender, not drop the candidate");

                recovery.Publish(pending, sender);

#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
                Assert.That(discovery.Wait(DiscoveryTimeout), Is.True, "the wait must end when the sender lands");
#pragma warning restore NUnit2045
                Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressF, 0), out _), Is.True,
                    "the candidate must be discovered once its sender arrives");
            }
            finally
            {
                cts.Cancel();
                discovery.Wait(DiscoveryTimeout);
            }
        }
    }

    [Test]
    public void DiscoverAndWarmStorage_EnforcesCellBudgetBeforeWarming()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction heavy = Build.A.Transaction.WithGasLimit(25_000_000).WithTo(TestItem.AddressF)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Block block = Build.A.Block.WithNumber(1).WithTransactions(heavy).WithGasLimit(30_000_000).TestObject;

            preWarmer.DiscoverAndWarmStorage([(0, heavy)], block, Osaka.Instance, null, CancellationToken.None);

            int warmedWithinBudget = 0;
            for (int slot = 0; slot < BlockCachePreWarmer.MaxDiscoveredCells; slot++)
            {
                if (preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressF, (UInt256)slot), out _)) warmedWithinBudget++;
            }

            int warmedBeyondBudget = 0;
            for (int slot = BlockCachePreWarmer.MaxDiscoveredCells; slot < SloadManySlotCount; slot++)
            {
                if (preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressF, (UInt256)slot), out _)) warmedBeyondBudget++;
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(warmedBeyondBudget, Is.Zero,
                    "cells over the MaxDiscoveredCells budget must never be warmed — the cap is enforced before the backing reads");
                // Tolerance for the lossy set-associative cache: self-eviction counts vary with insertion order.
                Assert.That(warmedWithinBudget, Is.GreaterThan(BlockCachePreWarmer.MaxDiscoveredCells * 9 / 10),
                    "cells within the budget are warmed");
            }
        }
    }

    /// <summary>Declared gas limits are unvalidated on the discovery path; the aggregate speculative-work budget must bound them.</summary>
    [Test]
    public void DiscoverAndWarmStorage_SkipsCandidatesBeyondSpeculativeGasBudget()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction heavy = Build.A.Transaction.WithGasLimit(25_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            // Admission charges declared gas per round against block.GasLimit per round, so 25M > 4M is never admitted.
            Block block = Build.A.Block.WithNumber(1).WithTransactions(heavy).WithGasLimit(4_000_000).TestObject;

            preWarmer.DiscoverAndWarmStorage([(0, heavy)], block, Osaka.Instance, null, CancellationToken.None);

            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out _), Is.False,
                "a candidate whose declared gas exceeds the speculative budget must not be executed");
        }
    }

    [Test]
    public void SplitByRoundGasBudget_AdmitsGreedyFirstFitInBlockOrder()
    {
        Transaction tx30M = Build.A.Transaction.WithGasLimit(30_000_000).WithTo(TestItem.AddressD).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        Transaction tx20M = Build.A.Transaction.WithGasLimit(20_000_000).WithTo(TestItem.AddressD).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
        Transaction tx10M = Build.A.Transaction.WithGasLimit(10_000_001).WithTo(TestItem.AddressD).SignedAndResolved(TestItem.PrivateKeyC).TestObject;

        List<(int Index, Transaction Tx)> admitted = [];
        List<(int Index, Transaction Tx)> deferred = [];
        BlockCachePreWarmer.SplitByRoundGasBudget([(0, tx30M), (1, tx20M), (2, tx10M)], 45_000_000, admitted, deferred);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(admitted, Is.EqualTo(new[] { (0, tx30M), (2, tx10M) }),
                "greedy first-fit in block order: 30M fits, 20M exceeds the 15M remainder, 10M fits it");
            Assert.That(deferred, Is.EqualTo(new[] { (1, tx20M) }));
        }
    }

    [Test]
    public void SplitByRoundGasBudget_DefersAllWhenNothingFits()
    {
        Transaction heavy = Build.A.Transaction.WithGasLimit(25_000_000).WithTo(TestItem.AddressD).SignedAndResolved(TestItem.PrivateKeyA).TestObject;

        List<(int Index, Transaction Tx)> admitted = [];
        List<(int Index, Transaction Tx)> deferred = [];
        BlockCachePreWarmer.SplitByRoundGasBudget([(0, heavy)], 4_000_000, admitted, deferred);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(admitted, Is.Empty, "a declared limit exceeding the round budget is never admitted");
            Assert.That(deferred, Is.EqualTo(new[] { (0, heavy) }));
        }
    }

    /// <summary>Budget freed by an unproductive candidate is reclaimed, so a deferred heavy contract is still discovered in a later round.</summary>
    [Test]
    public void DiscoverAndWarmStorage_ReclaimsBudgetFromUnproductiveCandidates()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 4);
        using (preWarmer)
        {
            Transaction toEoa = Build.A.Transaction.WithGasLimit(30_000_000).WithTo(TestItem.AddressD)
                .SignedAndResolved(TestItem.PrivateKeyB).TestObject;
            Transaction toContract = Build.A.Transaction.WithGasLimit(30_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            // Round 1's 45M budget admits only the over-declared transfer; it captures nothing and drops out,
            // freeing budget for the deferred heavy contract in round 2.
            Block block = Build.A.Block.WithNumber(1).WithTransactions(toEoa, toContract).WithGasLimit(45_000_000).TestObject;

            preWarmer.DiscoverAndWarmStorage([(0, toEoa), (1, toContract)], block, Osaka.Instance, null, CancellationToken.None);

            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out _), Is.True,
                "a heavy contract crowded out of round 1 by an over-declared transfer must be discovered once that budget is reclaimed");
        }
    }

    /// <summary>End-to-end: a heavy transaction is routed from <see cref="BlockCachePreWarmer.PreWarmCaches"/> through storage discovery.</summary>
    [Test]
    public async Task PreWarmCaches_WithHeavyTransaction_RunsStorageDiscovery()
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        DiscoveryDetectingPolicy policy = new(envFactory, preBlockCaches);

        using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 4, concurrency: 2,
            parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);

        Block block = BuildHeavyDiscoveryBlock();

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.DiscoveryBuilds, Is.GreaterThan(0),
                "the heavy transaction must be routed through storage discovery");
            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 0), out UInt256 slot0), Is.True);
            Assert.That(slot0, Is.EqualTo((UInt256)5), "the warmed value must be the real one, never the speculative placeholder");
            Assert.That(preBlockCaches.StorageCache.TryGetValue(new StorageCell(TestItem.AddressE, 5), out UInt256 slot5), Is.True);
            Assert.That(slot5, Is.EqualTo((UInt256)7), "the warmed value must be the real one, never the speculative placeholder");
        }
    }

    /// <summary>A block that carries a BAL already enumerates its reads, so discovery must not run.</summary>
    [Test]
    public async Task PreWarmCaches_WithBalAndHeavyTransaction_SkipsDiscovery()
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        DiscoveryDetectingPolicy policy = new(envFactory, preBlockCaches);

        using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 4, concurrency: 2,
            parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);

        ReadOnlyBlockAccessList bal = Build.A.BlockAccessList
            .WithAccountChanges(Build.An.AccountChanges.WithAddress(TestItem.AddressA).TestObject)
            .TestObject;
        Block block = BuildHeavyDiscoveryBlock(bal);

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Amsterdam.Instance);

        Assert.That(policy.DiscoveryBuilds, Is.Zero, "a block carrying a BAL must skip storage discovery");
    }

    [Test]
    public async Task PreWarmCaches_WhenDiscoveryEnvThrows_StillCompletes()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        ThrowingBuildPolicy policy = new();

        using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 1, concurrency: 2,
            parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);

        Block block = BuildHeavyDiscoveryBlock();
        block.Header.Beneficiary = null;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        Assert.That(policy.Returned, Is.EqualTo(policy.Created),
            "every env, including discovery's, must be returned when scope construction throws");
    }

    /// <summary>A discovery-eligible heavy call plus enough light transactions to pass the reactive-warming gate.</summary>
    private static Block BuildHeavyDiscoveryBlock(ReadOnlyBlockAccessList? bal = null)
    {
        Transaction heavy = Build.A.Transaction.WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
            .SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        BlockBuilder builder = Build.A.Block.WithNumber(1).WithTransactions(
                heavy,
                GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
                GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000))
            .WithGasLimit(30_000_000);
        if (bal is not null) builder = builder.WithBlockAccessList(bal);
        return builder.TestObject;
    }

    [Test]
    public void GroupTransactionsBySender_PrunesWarmedGroupsAndSplitChildren()
    {
        Transaction[] heavyChain =
        [
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 1_000_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: 1_000_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 2, gasLimit: 1_000_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 3, gasLimit: 1_000_000),
            GroupingTx(TestItem.PrivateKeyA, nonce: 4, gasLimit: 1_000_000),
        ];
        Transaction warmedLight = GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000);
        Block block = Build.A.Block.WithNumber(1).WithTransactions([.. heavyChain, warmedLight]).TestObject;

        HashSet<Nethermind.Core.Crypto.Hash256> warmed =
            [heavyChain[0].Hash!, heavyChain[1].Hash!, heavyChain[2].Hash!, warmedLight.Hash!];

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups =
            BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4, warmed);
        try
        {
            Assert.That(groups.Count, Is.EqualTo(2), "already-warmed split children are pruned");
            foreach (BlockCachePreWarmer.WarmupJob job in groups.AsSpan())
            {
                Assert.That(job.FirstIndex, Is.InRange(3, 4), "only the unwarmed tail of the chain remains");
            }
        }
        finally
        {
            DisposeGroups(groups);
        }
    }

    /// <summary>
    /// Verifies that a job whose whole transaction range has been overtaken by the main thread
    /// is skipped before a transaction-processing scope is built. Two workers are parked inside
    /// their first job's scope setup, the main thread's progress is published past the entire
    /// block, and the remaining jobs must then produce no scope and no warm execution.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_SkipsWhollyOvertakenJobsBeforeScopeConstruction(CancellationToken testToken)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        using ManualResetEventSlim gate = new(initialState: false);
        using CountdownEvent txScopesInFlight = new(2);
        int txScopes = 0;
        int warmedTxs = 0;
        TxWarmGatePolicy policy = new(envFactory, preBlockCaches, gate, txScopesInFlight,
            onTxScope: () => Interlocked.Increment(ref txScopes),
            onWarmup: () => Interlocked.Increment(ref warmedTxs));

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 4,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance);

        Transaction[] txs =
        [
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyD, nonce: 0, gasLimit: 100_000),
        ];
        Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).TestObject;

        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader parent = BuildParentHeader();
        using (mainWorldState.BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance);
            try
            {
                Assert.That(txScopesInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                    "precondition: two workers must be parked inside their first job's scope setup");

                // Publish main-thread progress past the whole block while the workers are parked.
                for (int i = 0; i < txs.Length; i++)
                {
                    preWarmer.OnBeforeTxExecution();
                }
            }
            finally
            {
                gate.Set();
            }

            warmTask.GetAwaiter().GetResult();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txScopes, Is.EqualTo(2), "jobs claimed after the overtake must not build a scope");
            Assert.That(warmedTxs, Is.EqualTo(0), "the per-tx guard must discard every overtaken transaction");
        }
    }

    /// <summary>
    /// A transaction whose sender lands after the block's jobs were grouped is warmed by the same fan-out: a
    /// worker claims it once the sender is there, with no second pass over the block.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_WarmsATransactionWhoseSenderArrivesDuringTheFanOut([Values] bool hasInFlightRecovery, CancellationToken testToken)
    {
        Transaction late = GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000);
        late.SenderAddress = null;
        Block block = Build.A.Block
            .WithTransactions(
                GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
                late,
                GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000))
            .WithGasLimit(30_000_000)
            .TestObject;

        FakeSenderRecovery? recovery = hasInFlightRecovery ? new FakeSenderRecovery() : null;
        int warmedTxs = RunGatedFanOut(
            block,
            testToken,
            whileParked: () =>
            {
                if (recovery is not null) recovery.Publish(late, TestItem.AddressB);
                else late.SenderAddress = TestItem.AddressB;
            },
            recovery: recovery);

        Assert.That(warmedTxs, Is.EqualTo(3), "the transaction whose sender arrived late must be warmed by the running fan-out");
    }

    /// <summary>
    /// A transaction the main thread has already started by the time its sender lands is never warmed, and it must
    /// not keep the waiting worker busy either: left unclaimed it would read as an arrival on every scan while
    /// nothing could act on it, and the fan-out would spin until the block was cancelled instead of finishing.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_ATransactionOvertakenBeforeItsSenderArrives_IsSkippedAndDoesNotStallTheFanOut(CancellationToken testToken)
    {
        Transaction late = GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000);
        late.SenderAddress = null;
        Block block = Build.A.Block
            .WithTransactions(
                GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
                late,
                GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000),
                GroupingTx(TestItem.PrivateKeyD, nonce: 0, gasLimit: 100_000))
            .WithGasLimit(30_000_000)
            .TestObject;

        BlockCachePreWarmer? preWarmer = null;
        // Left incomplete: a completed recovery would end the wait before the arrival is ever reported.
        FakeSenderRecovery recovery = new();
        int warmedTxs = RunGatedFanOut(block, testToken, whileParked: () =>
        {
            // The main thread reaches the late transaction before its sender does, then the sender lands.
            preWarmer!.OnBeforeTxExecution();
            preWarmer.OnBeforeTxExecution();
            recovery.Publish(late, TestItem.AddressB);
        }, created: created => preWarmer = created, recovery: recovery);

        Assert.That(warmedTxs, Is.EqualTo(2), "only the two transactions ahead of the main thread are warmed; the overtaken ones are skipped, not spun on");
    }

    /// <summary>
    /// Once the fan-out's own workers have run dry and returned to the pool, a wave of late senders is still warmed in
    /// parallel: the worker that stayed behind recruits a helper for every further run that is ready, instead of
    /// warming the wave one transaction at a time for the rest of the block.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_AWaveOfLateSendersAfterTheWorkersRanDry_IsWarmedInParallel(
        [Values] bool callerRunsDry,
        [Values] bool sameHeavySender,
        CancellationToken testToken)
    {
        Transaction lateFirst = GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: sameHeavySender ? 3_000_000UL : 100_000UL);
        Transaction lateSecond = sameHeavySender
            ? GroupingTx(TestItem.PrivateKeyB, nonce: 1, gasLimit: 3_000_000UL)
            : GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000UL);
        Address lateSecondSender = sameHeavySender ? TestItem.AddressB : TestItem.AddressC;
        lateFirst.SenderAddress = null;
        lateSecond.SenderAddress = null;
        Block block = Build.A.Block
            .WithTransactions(GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000), lateFirst, lateSecond)
            .WithGasLimit(30_000_000)
            .TestObject;

        // Three workers for one job and two unrecovered senders: one parks in the job, one stays as the waiter, and
        // one finds nothing and leaves. Only then does the wave land, so the waiter is all the fan-out has left.
        using ManualResetEventSlim workerLeftDry = new(initialState: false);
        FakeSenderRecovery recovery = new();
        int warmedTxs = RunGatedFanOut(block, testToken, whileParked: static () => { }, concurrency: 3, parkedScopes: 3,
            beforeParked: () =>
            {
                Assert.That(workerLeftDry.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                    "precondition: a worker must have run dry and left before the wave lands");
                recovery.PublishWave((lateFirst, TestItem.AddressB), (lateSecond, lateSecondSender));
            },
            workerLeftDry: workerLeftDry,
            recovery: recovery,
            callerRunsDry: callerRunsDry);

        Assert.That(warmedTxs, Is.EqualTo(3),
            "both late transactions must be warmed at once: the first is parked until the second is too, so one worker alone never gets there");
    }

    /// <summary>
    /// Runs a reactive warm with <paramref name="concurrency"/> workers, runs <paramref name="beforeParked"/> once the
    /// warm has started, waits until <paramref name="parkedScopes"/> workers are parked inside a job's scope, runs
    /// <paramref name="whileParked"/>, releases them and returns how many transactions were warmed. A worker that
    /// returns its env without ever building a scope ran dry and left; <paramref name="workerLeftDry"/> is set when
    /// one does. Passes <paramref name="recovery"/> as the in-flight sender recovery, or <see langword="null"/> when
    /// none is tracked.
    /// </summary>
    private int RunGatedFanOut(
        Block block,
        CancellationToken testToken,
        Action whileParked,
        Action<BlockCachePreWarmer>? created = null,
        int concurrency = 2,
        int parkedScopes = 2,
        Action? beforeParked = null,
        ManualResetEventSlim? workerLeftDry = null,
        FakeSenderRecovery? recovery = null,
        bool callerRunsDry = false)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        using ManualResetEventSlim gate = new(initialState: false);
        using CountdownEvent txScopesInFlight = new(parkedScopes);
        int warmedTxs = 0;
        int coordinatorThread = 0;
        using ManualResetEventSlim recoveryWaiting = new(false);
        ILogManager logManager = LimboLogs.Instance;
        if (callerRunsDry)
        {
            InterfaceLogger logger = Substitute.For<InterfaceLogger>();
            logger.IsDebug.Returns(true);
            logger.When(l => l.Debug(Arg.Is<string>(message => message.StartsWith("Started pre-warming"))))
                .Do(_ => Volatile.Write(ref coordinatorThread, Environment.CurrentManagedThreadId));
            logManager = new OneLoggerLogManager(new(logger));
            recovery!.OnWait = recoveryWaiting.Set;
        }
        TxWarmGatePolicy policy = new(envFactory, preBlockCaches, gate, txScopesInFlight,
            onTxScope: static () => { },
            onWarmup: () => Interlocked.Increment(ref warmedTxs),
            onIdleEnvReturn: () => workerLeftDry?.Set(),
            beforeCreate: () =>
            {
                if (callerRunsDry && Environment.CurrentManagedThreadId == Volatile.Read(ref coordinatorThread))
                    Assert.That(recoveryWaiting.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                        "the other workers must claim the initial job and the recovery wait before the caller runs");
            },
            retain: !callerRunsDry);

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 4,
            concurrency: concurrency,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            logManager,
            senderRecovery: recovery);
        created?.Invoke(preWarmer);

        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader parent = BuildParentHeader();
        using (mainWorldState.BeginScope(parent))
        {
            using CancellationTokenSource warmCts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance, warmCts.Token);
            bool completed = false;
            try
            {
                try
                {
                    beforeParked?.Invoke();
                    Assert.That(txScopesInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                        $"precondition: {parkedScopes} workers must be parked inside a job's scope setup");
                    whileParked();
                }
                finally
                {
                    gate.Set();
                }

                completed = warmTask.Wait(TimeSpan.FromSeconds(10), testToken);
            }
            finally
            {
                if (!completed)
                {
                    warmCts.Cancel();
                    warmTask.Wait(TimeSpan.FromSeconds(5), CancellationToken.None);
                }
            }

            Assert.That(completed, Is.True, "warming must terminate");
        }

        return warmedTxs;
    }

    /// <summary>
    /// Verifies that warm workers rent one environment for their whole lifetime instead of one
    /// per job: two workers parked on their first jobs then draining four jobs must produce
    /// exactly two tx-warm env returns, not four.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_RentsOneEnvPerWorkerAcrossJobs(CancellationToken testToken)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        using ManualResetEventSlim gate = new(initialState: false);
        using CountdownEvent txScopesInFlight = new(2);
        int txWarmEnvReturns = 0;
        TxWarmGatePolicy policy = new(envFactory, preBlockCaches, gate, txScopesInFlight,
            onTxScope: static () => { },
            onWarmup: static () => { },
            onTxWarmEnvReturn: () => Interlocked.Increment(ref txWarmEnvReturns));

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 4,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance);

        Transaction[] txs =
        [
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyD, nonce: 0, gasLimit: 100_000),
        ];
        Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).TestObject;

        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader parent = BuildParentHeader();
        using (mainWorldState.BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance);
            try
            {
                Assert.That(txScopesInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                    "precondition: two workers must be parked inside their first job's scope setup");
            }
            finally
            {
                gate.Set();
            }

            warmTask.GetAwaiter().GetResult();
        }

        Assert.That(txWarmEnvReturns, Is.EqualTo(2),
            "each worker returns its env once; per-job rental would return four");
    }

    [Test]
    public async Task PreWarmCaches_ReturnsAddressWarmEnvWhenScopeBuildThrows()
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        ThrowingBuildPolicy policy = new();

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 1,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance);

        Block block = BuildReactiveWarmBlock();
        block.Header.Beneficiary = null;

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.Created, Is.GreaterThan(0), "the address worker must rent an env");
            Assert.That(policy.Returned, Is.EqualTo(policy.Created),
                "every env must be returned when scope construction fails");
        }
    }

    private const int SloadManySlotCount = BlockCachePreWarmer.MaxDiscoveredCells + 808;

    /// <summary>
    /// for (i = 0; i &lt; slots; i++) if (sload(i) &gt;&gt; 72 == 0) invalid();
    /// </summary>
    private static byte[] BuildPackedLoopCode(int slots) =>
    [
        0x5F,             // 00 PUSH0              i
        0x5B,             // 01 JUMPDEST           loop
        0x80,             // 02 DUP1               i i
        0x54,             // 03 SLOAD              v i
        0x60, 0x48,       // 04 PUSH1 72           72 v i
        0x1C,             // 06 SHR                v>>72 i
        0x60, 0x0B,       // 07 PUSH1 ok           ok v>>72 i
        0x57,             // 09 JUMPI              i
        0xFE,             // 0A INVALID
        0x5B,             // 0B JUMPDEST           ok
        0x60, 0x01,       // 0C PUSH1 1
        0x01,             // 0E ADD                i+1
        0x80,             // 0F DUP1               i+1 i+1
        0x60, (byte)slots, // 10 PUSH1 slots       slots i+1 i+1
        0x11,             // 12 GT                 slots>i+1 i+1
        0x60, 0x01,       // 13 PUSH1 loop
        0x57,             // 15 JUMPI              i+1
        0x00,             // 16 STOP
    ];

    /// <summary>Reads slot 1, counts down from 2^32 - 1 (minutes of execution), then reads slot 2.</summary>
    private static byte[] BuildLongLoopCode() =>
    [
        0x60, 0x01, 0x54, 0x50,             // PUSH1 1 SLOAD POP
        0x63, 0xFF, 0xFF, 0xFF, 0xFF,       // PUSH4 counter
        0x5B,                               // 9: JUMPDEST
        0x60, 0x01, 0x90, 0x03,             // PUSH1 1 SWAP1 SUB
        0x80, 0x60, 0x09, 0x57,             // DUP1 PUSH1 9 JUMPI
        0x50,                               // POP
        0x60, 0x02, 0x54, 0x50,             // PUSH1 2 SLOAD POP
        0x00,                               // STOP
    ];

    /// <summary>Bytecode SLOADing slots 0..<paramref name="slotCount"/>-1 (unrolled PUSH2/SLOAD/POP per slot).</summary>
    private static byte[] BuildSloadManyCode(int slotCount)
    {
        byte[] code = new byte[slotCount * 5 + 1];
        int offset = 0;
        for (int slot = 0; slot < slotCount; slot++)
        {
            code[offset++] = 0x61; // PUSH2
            code[offset++] = (byte)(slot >> 8);
            code[offset++] = (byte)slot;
            code[offset++] = 0x54; // SLOAD
            code[offset++] = 0x50; // POP
        }

        code[offset] = 0x00; // STOP
        return code;
    }

    private static Transaction GroupingTx(PrivateKey sender, uint nonce, ulong gasLimit) =>
        Build.A.Transaction.WithNonce(nonce).WithGasLimit(gasLimit).WithTo(TestItem.AddressD).SignedAndResolved(sender).TestObject;

    private static ArrayPoolList<(int Index, Transaction Tx)> FindGroup(
        ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups, Address sender)
    {
        foreach (BlockCachePreWarmer.WarmupJob job in groups.AsSpan())
        {
            if (job.Transactions[0].Tx.SenderAddress == sender) return job.Transactions;
        }

        throw new InvalidOperationException($"No group for {sender}");
    }

    private static void DisposeGroups(ArrayPoolList<BlockCachePreWarmer.WarmupJob> groups)
    {
        foreach (BlockCachePreWarmer.WarmupJob job in groups.AsSpan())
        {
            job.Transactions.Dispose();
        }
        groups.Dispose();
    }

    private Block BuildChildBlock(BlockHeader head, Block? body = null) =>
        Build.A.Block.WithNumber(head.Number + 1).WithTransactions((body ?? BuildTwoSenderBlock()).Transactions)
            .WithGasLimit(30_000_000).WithParentHash(head.Hash!).TestObject;

    private void RunSpeculativePreWarm(BlockCachePreWarmer preWarmer, BlockHeader head, IReleaseSpec spec, Block? delta = null) =>
        preWarmer.RunSpeculativePreWarm(
            head,
            spec,
            delta ?? BuildTwoSenderBlock(),
            () => preWarmer.SpeculativeMarkerPublished);

    private BlockCachePreWarmer CreatePreWarmerFromConfig(
        bool parallelExecution,
        bool parallelExecutionBatchRead,
        ILogManager? logManager = null)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        BlocksConfig config = new()
        {
            PreWarming = PreWarmMode.Block,
            PreWarmStateConcurrency = 2,
            ParallelExecution = parallelExecution,
            ParallelExecutionBatchRead = parallelExecutionBatchRead
        };

        return new BlockCachePreWarmer(envFactory, config, nodeStorageCache, preBlockCaches, logManager ?? LimboLogs.Instance);
    }

    [Test]
    public void Speculative_warmers_share_one_worker_budget([Range(1, 2)] int budget)
    {
        ConcurrentBag<int> observedBudgets = [];
        IHasAccessList hint = Substitute.For<IHasAccessList>();
        hint.GetAccessList(Arg.Any<Block>(), Arg.Any<IReleaseSpec>()).Returns(_ =>
        {
            ParallelUnbalancedWork.For(0, 16, Core.Cpu.RuntimeInformation.ParallelOptionsLogicalCores,
                _ => observedBudgets.Add(ParallelUnbalancedWork.WorkerScheduler.Current?.Concurrency ?? 0));
            return null;
        });
        using ILifetimeScope warmingScope = _processingScope.BeginLifetimeScope(b => b
            .AddSingleton<IHasAccessList>(hint)
            .AddSingleton<IBlocksConfig>(new BlocksConfig
            {
                PreWarming = PreWarmMode.BlockAndMempool,
                PreWarmStateConcurrency = 4,
                MempoolPreWarmConcurrency = budget,
                ParallelExecutionBatchRead = true
            }));
        BlockCachePreWarmer preWarmer = (BlockCachePreWarmer)warmingScope.Resolve<IBlockCachePreWarmer>();

        RunSpeculativePreWarm(preWarmer, BuildParentHeader(), Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observedBudgets, Is.Not.Empty);
            Assert.That(observedBudgets, Is.All.EqualTo(budget));
        }
    }

    [Test]
    public void Reactive_warmers_share_one_worker_budget([Values] bool cancel, [Values(1, 2, 4)] int budget, [Values] bool shared)
    {
        PreBlockCaches caches = _processingScope.Resolve<PreBlockCaches>();
        using ManualResetEventSlim release = new(false);
        using CountdownEvent occupied = new(Math.Min(budget, 2));
        using ManualResetEventSlim exceeded = new(false);
        using ManualResetEventSlim entered = new(false);
        using CancellationTokenSource cancellation = new();
        SharedBudgetPolicy policy = new(_processingScope.Resolve<PrewarmerEnvFactory>(), caches,
            release, occupied, exceeded, entered);
        using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 4, concurrency: 2,
            parallelExecutionBatchRead: true, _processingScope.Resolve<NodeStorageCache>(), caches, LimboLogs.Instance);
        Block block = Build.A.Block.WithTransactions(
            Build.A.Transaction.WithNonce(0).WithGasLimit(12_000_000).WithTo(TestItem.AddressE)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject,
            Build.A.Transaction.WithNonce(0).WithGasLimit(12_000_000).WithTo(TestItem.AddressF)
                .SignedAndResolved(TestItem.PrivateKeyB).TestObject,
            Build.A.Transaction.WithNonce(1).WithTo(TestItem.AddressC)
                .SignedAndResolved(TestItem.PrivateKeyA).TestObject).WithGasLimit(30_000_000).TestObject;
        BlockHeader parent = BuildParentHeader();
        using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
        {
            // Only a budget above one gets a runner that could take the coordinator.
            Task warming = StartPrewarming(preWarmer, block, parent, Osaka.Instance, cancellation.Token, budget,
                budget > 1 ? entered : null, shared ? new ParallelUnbalancedWork.WorkerGroup(budget) : null);
            bool filled;
            bool oversubscribed;
            try
            {
                filled = occupied.Wait(DiscoveryTimeout);
                oversubscribed = exceeded.Wait(PendingProbe);
                if (cancel) cancellation.Cancel();
            }
            finally
            {
                release.Set();
                warming.WaitAsync(DiscoveryTimeout).GetAwaiter().GetResult();
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(filled, Is.True, "all available workers must actually enter warming");
                Assert.That(oversubscribed || exceeded.IsSet, Is.False, "all warming paths must honor both the configured and inherited worker budgets");
                Assert.That(policy.Timeouts, Is.Zero);
                if (!cancel) Assert.That(policy.DiscoveryBuilds, Is.GreaterThan(0), "storage discovery must still run");
            }
        }
    }

    private sealed class SharedBudgetPolicy(PrewarmerEnvFactory factory, PreBlockCaches caches,
        ManualResetEventSlim release, CountdownEvent occupied, ManualResetEventSlim exceeded, ManualResetEventSlim entered)
        : IPooledObjectPolicy<IPrewarmerEnv>
    {
        private int _active;
        private int _entered;
        private ManualResetEventSlim Release => release;
        private CountdownEvent Occupied => occupied;
        private ManualResetEventSlim Exceeded => exceeded;
        private ManualResetEventSlim Entered => entered;
        private PreBlockCaches Caches => caches;
        public int Timeouts;
        public int DiscoveryBuilds;

        public IPrewarmerEnv Create() => new BudgetEnv(factory.Create(caches), this);
        public bool Return(IPrewarmerEnv obj) => true;

        private sealed class BudgetEnv(IPrewarmerEnv inner, SharedBudgetPolicy owner) : IPrewarmerEnv
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                int active = Interlocked.Increment(ref owner._active);
                try
                {
                    if (active > owner.Occupied.InitialCount) owner.Exceeded.Set();
                    owner.Entered.Set();
                    if (Interlocked.Increment(ref owner._entered) <= owner.Occupied.InitialCount) owner.Occupied.Signal();
                    if (!owner.Release.Wait(DiscoveryTimeout)) Interlocked.Increment(ref owner.Timeouts);
                    if (owner.Caches.CurrentStorageReadCapture is not null) Interlocked.Increment(ref owner.DiscoveryBuilds);
                    return inner.TryBuildAtTarget(targetBlock, out scope);
                }
                finally { Interlocked.Decrement(ref owner._active); }
            }

            public ReadOnlySpan<IHasAccessList> SystemAccessLists => inner.SystemAccessLists;
            public void Dispose() => inner.Dispose();
        }
    }

    private (BlockCachePreWarmer, ConcurrentBag<IPrewarmerEnv> created, ConcurrentBag<IPrewarmerEnv> disposed) CreatePreWarmer(int minPoolSize, bool parallelExecutionBatchRead = true)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        ConcurrentBag<IPrewarmerEnv> created = [];
        ConcurrentBag<IPrewarmerEnv> disposed = [];
        DisposalTrackingPolicy trackingPolicy = new(envFactory, preBlockCaches, created, disposed);

        BlockCachePreWarmer preWarmer = new(
            trackingPolicy,
            minPoolSize: minPoolSize,
            concurrency: 2,
            parallelExecutionBatchRead: parallelExecutionBatchRead,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance);

        return (preWarmer, created, disposed);
    }

    /// <summary>The genesis-state parent every default-built block points at (the builders' default ParentHash).</summary>
    private BlockHeader BuildParentHeader() =>
        Build.A.BlockHeader
            .WithNumber(0)
            .WithStateRoot(_genesisStateRoot)
            .WithGasLimit(30_000_000)
            .WithHash(Build.A.BlockHeader.TestObject.ParentHash!)
            .TestObject;

    /// <summary>A real state other than <paramref name="head"/>'s, for blocks whose parent is not the head a session warmed.</summary>
    private BlockHeader BuildOtherStateHeader(BlockHeader head)
    {
        IWorldState worldState = _processingScope.Resolve<IWorldState>();
        using (worldState.BeginScope(head))
        {
            worldState.IncrementNonce(TestItem.AddressA, 1);
            worldState.Commit(Osaka.Instance);
            worldState.CommitTree(1);
            return _parents.Add(Build.A.BlockHeader
                .WithNumber(1)
                .WithParentHash(head.Hash!)
                .WithStateRoot(worldState.StateRoot)
                .WithGasLimit(30_000_000)
                .TestObject);
        }
    }

    /// <summary>Resolves a block's parent by hash, standing in for the block tree the prewarmer's world states consult.</summary>
    private sealed class KnownParents : IStateHeaderProvider
    {
        private readonly Dictionary<Hash256, BlockHeader> _headers = [];

        public BlockHeader Add(BlockHeader header)
        {
            _headers[header.Hash!] = header;
            return header;
        }

        public BlockHeader? FindParentHeader(BlockHeader target) => _headers.GetValueOrDefault(target.ParentHash!);
        public ulong FinalizedBlockNumber => 0;
        public BlockHeader? GetFinalizedHeader(ulong blockNumber) => null;
    }

    [Test]
    public void Prewarming_session_disposed_before_dispatch_does_not_start_work()
    {
        using ParallelUnbalancedWork.WorkerScope scope = ParallelUnbalancedWork.BeginWorkerScope(1);
        using PrewarmingSession session = new(CancellationToken.None, LimboLogs.Instance.GetClassLogger<PrewarmingSession>());
        SessionResources resources = new();
        bool ran = false;
        CancellationToken token = session.Token;
        session.Start(() => ran = true, resources);

        session.Dispose();
        session.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ran, Is.False);
            Assert.That(token.IsCancellationRequested, Is.True);
            Assert.That(resources.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Prewarming_session_disposal_cancels_and_drains_running_work()
    {
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim cancelled = new(false);
        using ManualResetEventSlim release = new(false);
        using PrewarmingSession session = new(CancellationToken.None, LimboLogs.Instance.GetClassLogger<PrewarmingSession>());
        SessionResources resources = new();
        CancellationToken token = session.Token;
        int timeouts = 0;
        session.Start(() =>
        {
            entered.Set();
            if (!token.WaitHandle.WaitOne(DiscoveryTimeout)) Interlocked.Increment(ref timeouts);
            cancelled.Set();
            if (!release.Wait(DiscoveryTimeout)) Interlocked.Increment(ref timeouts);
        }, resources);
        Task? disposal = null;
        try
        {
            Assert.That(entered.Wait(DiscoveryTimeout), Is.True);
            disposal = Task.Run(session.Dispose);
            Assert.That(cancelled.Wait(DiscoveryTimeout), Is.True);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(disposal.IsCompleted, Is.False, "disposal must drain the active callback");
                Assert.That(resources.DisposeCount, Is.Zero, "resources remain alive until the callback returns");
            }
        }
        finally
        {
            release.Set();
            disposal?.WaitAsync(DiscoveryTimeout).GetAwaiter().GetResult();
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(timeouts, Is.Zero);
            Assert.That(resources.DisposeCount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Prewarming_session_logs_a_failed_pass_and_still_releases_resources()
    {
        TestLogger testLogger = new();
        SessionResources resources = new();
        using (PrewarmingSession session = new(CancellationToken.None, new ILogger(testLogger)))
        {
            session.Start(static () => throw new InvalidOperationException("warming failed"), resources);
            session.WaitForCompletion();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(testLogger.LogList, Has.One.Contains("Error pre-warming caches"), "Disposal cannot report the fault, so it must be logged.");
            Assert.That(resources.DisposeCount, Is.EqualTo(1));
        }
    }

    private sealed class SessionResources : IDisposable
    {
        public int DisposeCount;
        public void Dispose() => Interlocked.Increment(ref DisposeCount);
    }

    private static Task StartPrewarming(BlockCachePreWarmer preWarmer, Block block, BlockHeader parent,
        IReleaseSpec spec, CancellationToken token = default, int workerBudget = 0, ManualResetEventSlim? warmerEntered = null,
        ParallelUnbalancedWork.WorkerGroup? group = null)
    {
        if (workerBudget > 0)
            return Task.Run(() =>
            {
                using ParallelUnbalancedWork.WorkerScope scope = group?.Enter() ?? ParallelUnbalancedWork.BeginWorkerScope(workerBudget);
                // Queued ahead of the session: a helper that starts before this thread joins would otherwise take the
                // coordinator and leave this thread's share of the budget idle in the join. Relies on the scope handing
                // its runner queued work oldest-first and requesting no runner beyond the one this item already has.
                // Parked here, the runner waits for the coordinator to be warming on this thread, then drains the
                // session's helper work.
                using ParallelUnbalancedWork.BackgroundWork? parkedHelper = warmerEntered is null ? null
                    : ParallelUnbalancedWork.BackgroundFor(0, 1, ParallelUnbalancedWork.DefaultOptions, _ =>
                    {
                        if (!warmerEntered.Wait(DiscoveryTimeout))
                            throw new TimeoutException("no warmer entered while the scope's runner was parked");
                    });
                using IDisposable? scopedSession = preWarmer.PreWarmCaches(block, parent, spec, token);
                ((PrewarmingSession?)scopedSession)?.WaitForCompletion();
                parkedHelper?.WaitForCompletion();
            });

        IDisposable? session = preWarmer.PreWarmCaches(block, parent, spec, token);
        return Task.Run(() =>
        {
            using (session) ((PrewarmingSession?)session)?.WaitForCompletion();
        });
    }

    // Sync on purpose — TrieStore's Lock-based BeginScope dispose must run on the same thread.
    private Task RunPreWarmCaches(BlockCachePreWarmer preWarmer, Block block, BlockHeader parent, IReleaseSpec spec, Action? beforePrewarming = null)
    {
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        using (mainWorldState.BeginScope(parent))
        {
            beforePrewarming?.Invoke();
            // Prewarm before hinting, as block processing does: PreWarmCaches may clear the caches the hint fills.
            Task prewarmTask = StartPrewarming(preWarmer, block, parent, spec);
            Task? hintBalTask = block.BlockAccessList is not null && preWarmer.IsBalReadWarmingEnabled(spec)
                ? mainWorldState.HintBal(block.BlockAccessList)
                : null;
            prewarmTask.GetAwaiter().GetResult();
            hintBalTask?.GetAwaiter().GetResult();
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Builds a block with transactions from two distinct senders, producing two parallel
    /// sender groups in <c>WarmupTransactions</c> and guaranteeing concurrent pool usage.
    /// </summary>
    private static Block BuildTwoSenderBlock()
    {
        Transaction[] txs =
        [
            Build.A.Transaction.WithNonce(0).WithTo(TestItem.AddressC).WithValue(1.Wei).SignedAndResolved(TestItem.PrivateKeyA).TestObject,
            Build.A.Transaction.WithNonce(0).WithTo(TestItem.AddressC).WithValue(1.Wei).SignedAndResolved(TestItem.PrivateKeyB).TestObject,
        ];

        return Build.A.Block.WithNumber(1)
            .WithTransactions(txs)
            .WithGasLimit(30_000_000)
            .TestObject;
    }

    private static Block BuildReactiveWarmBlock() =>
        Build.A.Block.WithNumber(1)
            .WithTransactions([
                .. BuildTwoSenderBlock().Transactions,
                Build.A.Transaction.WithNonce(1).WithTo(TestItem.AddressC).WithValue(1.Wei)
                    .SignedAndResolved(TestItem.PrivateKeyA).TestObject,
            ])
            .WithGasLimit(30_000_000)
            .TestObject;

    /// <summary>
    /// Pool policy that captures the processing-thread flag when the prewarmer builds an env.
    /// </summary>
    private sealed class FlagCapturingPolicy(
        PrewarmerEnvFactory factory,
        PreBlockCaches caches,
        ManualResetEventSlim observed,
        Action<bool> capture)
        : IPooledObjectPolicy<IPrewarmerEnv>
    {
        private readonly ManualResetEventSlim _observed = observed;
        private readonly Action<bool> _capture = capture;
        private int _captured;

        public IPrewarmerEnv Create()
        {
            IPrewarmerEnv inner = factory.Create(caches);
            return new CapturingEnv(inner, this);
        }

        public bool Return(IPrewarmerEnv obj) => true;

        private sealed class CapturingEnv(
            IPrewarmerEnv inner,
            FlagCapturingPolicy owner)
            : IPrewarmerEnv
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                if (Interlocked.CompareExchange(ref owner._captured, 1, 0) == 0)
                {
                    owner._capture(ProcessingThread.IsBlockProcessingThread);
                    owner._observed.Set();
                }

                return inner.TryBuildAtTarget(targetBlock, out scope);
            }

            public ReadOnlySpan<IHasAccessList> SystemAccessLists => inner.SystemAccessLists;

            public void Dispose() => inner.Dispose();
        }
    }

    /// <summary>
    /// Pool policy that delegates to <see cref="PrewarmerEnvFactory"/> and records
    /// every env created and every env disposed via <see cref="TrackingEnv"/> wrappers.
    /// </summary>
    private sealed class DisposalTrackingPolicy(
        PrewarmerEnvFactory factory,
        PreBlockCaches caches,
        ConcurrentBag<IPrewarmerEnv> created,
        ConcurrentBag<IPrewarmerEnv> disposed)
        : IPooledObjectPolicy<IPrewarmerEnv>
    {
        public IPrewarmerEnv Create()
        {
            TrackingEnv env = new(factory.Create(caches), disposed);
            created.Add(env);
            return env;
        }

        public bool Return(IPrewarmerEnv obj) => true;

        /// <summary>
        /// Wraps an inner env and records itself in <paramref name="disposed"/> when
        /// <see cref="Dispose"/> is called, allowing the test to distinguish envs
        /// disposed by pool eviction from those still retained.
        /// </summary>
        private sealed class TrackingEnv(
            IPrewarmerEnv inner,
            ConcurrentBag<IPrewarmerEnv> disposed)
            : IPrewarmerEnv
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) =>
                inner.TryBuildAtTarget(targetBlock, out scope);

            public ReadOnlySpan<IHasAccessList> SystemAccessLists => inner.SystemAccessLists;

            public void Dispose()
            {
                disposed.Add(this);
                inner.Dispose();
            }
        }
    }

    /// <summary>Counts env builds made under an active storage-read capture, i.e. by storage discovery.</summary>
    private sealed class DiscoveryDetectingPolicy(
        PrewarmerEnvFactory factory,
        PreBlockCaches caches)
        : IPooledObjectPolicy<IPrewarmerEnv>
    {
        private readonly PreBlockCaches _caches = caches;
        private int _discoveryBuilds;

        public int DiscoveryBuilds => Volatile.Read(ref _discoveryBuilds);

        public IPrewarmerEnv Create() => new DetectingEnv(factory.Create(_caches), this);

        public bool Return(IPrewarmerEnv obj) => true;

        private sealed class DetectingEnv(
            IPrewarmerEnv inner,
            DiscoveryDetectingPolicy owner)
            : IPrewarmerEnv
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                if (owner._caches.CurrentStorageReadCapture is not null) Interlocked.Increment(ref owner._discoveryBuilds);
                return inner.TryBuildAtTarget(targetBlock, out scope);
            }

            public ReadOnlySpan<IHasAccessList> SystemAccessLists => inner.SystemAccessLists;

            public void Dispose() => inner.Dispose();
        }
    }

    private sealed class ThrowingBuildPolicy : IPooledObjectPolicy<IPrewarmerEnv>
    {
        private int _created;
        private int _returned;

        public int Created => Volatile.Read(ref _created);
        public int Returned => Volatile.Read(ref _returned);

        public IPrewarmerEnv Create()
        {
            Interlocked.Increment(ref _created);
            return new ThrowingBuildEnv();
        }

        /// <remarks>
        /// Refuses retention so every rental is a fresh <see cref="Create"/>: a pooled env rented
        /// twice would otherwise increment <see cref="Returned"/> twice against a single create,
        /// failing the <c>Returned == Created</c> assertion on timing-dependent pool hits.
        /// </remarks>
        public bool Return(IPrewarmerEnv obj)
        {
            Interlocked.Increment(ref _returned);
            return false;
        }

        private sealed class ThrowingBuildEnv : IPrewarmerEnv
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) =>
                throw new InvalidOperationException("scope build failure");

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) =>
                throw new InvalidOperationException("scope build failure");

            public ReadOnlySpan<IHasAccessList> SystemAccessLists => default;

            public void Dispose() { }
        }
    }

    [Test]
    public async Task PreWarmCaches_SkipStarted_SkipsTransactionsMainThreadHasStarted()
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        Block block = BuildReactiveWarmBlock();

        // Control: main thread has not started any tx, so every tx is speculatively warmed.
        int warmedWhenNoneStarted = 0;
        using (ManualResetEventSlim openGate = new(initialState: true))
        {
            WarmupCountingPolicy policy = new(envFactory, preBlockCaches, openGate, () => Interlocked.Increment(ref warmedWhenNoneStarted));
            using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 10, concurrency: 2,
                parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);
            await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);
        }
        Assert.That(warmedWhenNoneStarted, Is.EqualTo(block.Transactions.Length),
            "with the main thread not started, all transactions must be speculatively warmed");

        // Skip: main thread reports it has started every tx (while warming is gated before building its scopes),
        // so all speculative warming must be skipped.
        int warmedWhenAllStarted = 0;
        using (ManualResetEventSlim gate = new(initialState: false))
        {
            WarmupCountingPolicy policy = new(envFactory, preBlockCaches, gate, () => Interlocked.Increment(ref warmedWhenAllStarted));
            using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 10, concurrency: 2,
                parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);

            IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
            using (mainWorldState.BeginScope(BuildParentHeader()))
            {
                Task task = StartPrewarming(preWarmer, block, BuildParentHeader(), Osaka.Instance);
                // Advance the prewarmer's view of main-thread progress past every tx while warming is gated at env.Build.
                for (int i = 0; i < block.Transactions.Length; i++)
                {
                    preWarmer.OnBeforeTxExecution();
                }
                gate.Set();
                task.GetAwaiter().GetResult();
            }
        }
        Assert.That(warmedWhenAllStarted, Is.EqualTo(0),
            "transactions the main thread has already started must not be speculatively warmed");
    }

    [Test]
    public async Task PreWarmCaches_Worker_WarmsEveryJobInOneScope()
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        const int senders = 8;
        const int workers = 2;
        Block block = BuildOneTxPerSenderBlock(senders, 1.Wei);
        int warmups = 0;
        ConcurrentDictionary<IReadOnlyTxProcessingScope, bool> warmingScopes = new();
        int jobsSeeingEarlierJobs = 0;
        using ManualResetEventSlim openGate = new(initialState: true);
        WarmupCountingPolicy policy = new(envFactory, preBlockCaches, openGate,
            () => Interlocked.Increment(ref warmups), scope =>
            {
                warmingScopes.TryAdd(scope, true);
                // Each sender's job pays AddressC; a job that starts with a non-zero balance sees an earlier job's state.
                if (!scope.WorldState.GetBalance(TestItem.AddressC).IsZero) Interlocked.Increment(ref jobsSeeingEarlierJobs);
            });
        using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 10, concurrency: workers,
            parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warmups, Is.GreaterThanOrEqualTo(senders), "every sender's job must be warmed");
            Assert.That(warmingScopes, Has.Count.LessThanOrEqualTo(workers), "a worker must reuse its scope for every job of the block");
            Assert.That(jobsSeeingEarlierJobs, Is.Zero, "a reused scope must not carry an earlier job's speculative state");
        }
    }

    /// <summary>
    /// A block whose blob base fee overflows fails a worker's scope initialization; the scope must still be closed
    /// when the env goes back to the pool, or every later rental of that env fails to open a world-state scope.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_Worker_ScopeInitializationFails_EnvStaysReusable()
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        const int senders = 8;
        int warmups = 0;
        using ManualResetEventSlim openGate = new(initialState: true);
        WarmupCountingPolicy policy = new(envFactory, preBlockCaches, openGate, () => Interlocked.Increment(ref warmups));
        using BlockCachePreWarmer preWarmer = new(policy, minPoolSize: 10, concurrency: 2,
            parallelExecutionBatchRead: true, nodeStorageCache, preBlockCaches, LimboLogs.Instance);

        await RunPreWarmCaches(preWarmer, BuildOneTxPerSenderBlock(senders, 1.Wei, excessBlobGas: ulong.MaxValue), BuildParentHeader(), Osaka.Instance);
        Assert.That(warmups, Is.Zero, "a block whose context cannot be built must not be warmed");

        await RunPreWarmCaches(preWarmer, BuildOneTxPerSenderBlock(senders, 2.Wei), BuildParentHeader(), Osaka.Instance);
        Assert.That(warmups, Is.GreaterThanOrEqualTo(senders), "the envs of the failed block must warm the next one");
    }

    private static Block BuildOneTxPerSenderBlock(int senders, UInt256 value, ulong? excessBlobGas = null)
    {
        Transaction[] txs = new Transaction[senders];
        for (int i = 0; i < senders; i++)
        {
            txs[i] = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(value).SignedAndResolved(TestItem.PrivateKeys[i]).TestObject;
        }

        return Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).WithExcessBlobGas(excessBlobGas).TestObject;
    }

    /// <summary>
    /// Only the main execution reports per-tx progress to the prewarmer; the prewarmer's own speculative envs
    /// must stay silent, otherwise they would advance its view of main-thread progress and suppress warming.
    /// The two are told apart by the injected <see cref="IPrewarmerState"/>.
    /// </summary>
    [TestCase(false, 0, TestName = "PrewarmerTxAdapter_MainExecution_ReportsTxProgress")]
    [TestCase(true, -1, TestName = "PrewarmerTxAdapter_PrewarmerEnv_DoesNotReportTxProgress")]
    public void PrewarmerTxAdapter_ReportsTxProgress_OnlyWhenNotPrewarmer(bool isPrewarmer, int expectedTxIndex)
    {
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        (BlockCachePreWarmer preWarmer, _, _) = CreatePreWarmer(minPoolSize: 1);
        using (preWarmer)
        {
            PrewarmerTxAdapter adapter = new(
                new NoopTxProcessorAdapter(),
                preWarmer,
                new PrewarmerState(preBlockCaches, isPrewarmer),
                _processingScope.Resolve<IWorldState>(),
                _processingScope.Resolve<ICodeInfoRepository>(),
                LimboLogs.Instance);

            adapter.Execute(Build.A.Transaction.TestObject, NullTxTracer.Instance);

            Assert.That(preWarmer.MainThreadTxIndex, Is.EqualTo(expectedTxIndex));
        }
    }

    /// <summary>
    /// The main execution hands a transaction whose sender has not landed to the block's in-flight recovery, which
    /// recovers unclaimed senders on this thread meanwhile, instead of recovering a sender a worker already holds.
    /// A transaction with its sender goes straight to execution.
    /// </summary>
    [Test]
    public void PrewarmerTxAdapter_MainExecution_HelpsTheRecoveryOnlyForAMissingSender([Values] bool senderKnown)
    {
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        FakeSenderRecovery recovery = new();
        using BlockCachePreWarmer preWarmer = new(
            new DisposalTrackingPolicy(envFactory, preBlockCaches, [], []),
            minPoolSize: 1,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            _processingScope.Resolve<NodeStorageCache>(),
            preBlockCaches,
            LimboLogs.Instance,
            senderRecovery: recovery);
        IWorldState mainWorldState = _processingScope.Resolve<IWorldState>();
        BlockHeader parent = BuildParentHeader();
        Transaction tx = Build.A.Transaction.SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        if (!senderKnown) tx.SenderAddress = null;

        using (mainWorldState.BeginScope(parent))
        {
            using CancellationTokenSource warming = new();
            // The prewarmer takes the block's recovery when warming starts, before this returns.
            Task warm = StartPrewarming(preWarmer, BuildReactiveWarmBlock(), parent, Osaka.Instance, warming.Token);
            try
            {
                PrewarmerTxAdapter adapter = new(
                    new NoopTxProcessorAdapter(),
                    preWarmer,
                    new PrewarmerState(preBlockCaches, false),
                    mainWorldState,
                    _processingScope.Resolve<ICodeInfoRepository>(),
                    LimboLogs.Instance);

                adapter.Execute(tx, NullTxTracer.Instance);

                Assert.That(recovery.HelpedWith, senderKnown ? Is.Empty : Is.EqualTo(new[] { tx }));
            }
            finally
            {
                warming.Cancel();
                recovery.Complete();
                Assert.That(warm.Wait(TimeSpan.FromSeconds(10)), Is.True, "warming must end once cancelled");
            }
        }
    }

    private sealed class NoopTxProcessorAdapter : ITransactionProcessorAdapter
    {
        public TransactionResult Execute(Transaction transaction, ITxTracer txTracer) => TransactionResult.Ok;
        public void SetBlockExecutionContext(in BlockExecutionContext blockExecutionContext) { }
    }

    /// <summary>Gates scope construction and counts speculative Warmup executions, optionally with the scope and tx each ran in.</summary>
    private sealed class WarmupCountingPolicy(
        PrewarmerEnvFactory factory,
        PreBlockCaches caches,
        ManualResetEventSlim gate,
        Action onWarmup,
        Action<IReadOnlyTxProcessingScope>? onWarmupIn = null,
        Action<Transaction, IReadOnlyTxProcessingScope>? onWarmupTx = null)
        : IPooledObjectPolicy<IPrewarmerEnv>
    {
        public IPrewarmerEnv Create() => new CountingEnv(factory.Create(caches), gate, onWarmup, onWarmupIn, onWarmupTx);

        public bool Return(IPrewarmerEnv obj) => true;

        private sealed class CountingEnv(
            IPrewarmerEnv inner,
            ManualResetEventSlim gate,
            Action onWarmup,
            Action<IReadOnlyTxProcessingScope>? onWarmupIn,
            Action<Transaction, IReadOnlyTxProcessingScope>? onWarmupTx) : IPrewarmerEnv
        {
            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                gate.Wait();
                scope = new CountingScope(inner.BuildAtTarget(targetBlock), onWarmup, onWarmupIn, onWarmupTx);
                return true;
            }

            public ReadOnlySpan<IHasAccessList> SystemAccessLists => inner.SystemAccessLists;

            public void Dispose() => inner.Dispose();
        }

        private sealed class CountingScope : IReadOnlyTxProcessingScope
        {
            private readonly IReadOnlyTxProcessingScope _inner;
            private readonly CountingTxProcessor _processor;

            public CountingScope(
                IReadOnlyTxProcessingScope inner,
                Action onWarmup,
                Action<IReadOnlyTxProcessingScope>? onWarmupIn,
                Action<Transaction, IReadOnlyTxProcessingScope>? onWarmupTx)
            {
                _inner = inner;
                _processor = new(inner.TransactionProcessor, tx =>
                {
                    onWarmup();
                    onWarmupIn?.Invoke(this);
                    onWarmupTx?.Invoke(tx, this);
                });
            }

            public Nethermind.Evm.TransactionProcessing.ITransactionProcessor TransactionProcessor => _processor;
            public IWorldState WorldState => _inner.WorldState;
            public void Dispose() => _inner.Dispose();
        }

        private sealed class CountingTxProcessor(Nethermind.Evm.TransactionProcessing.ITransactionProcessor inner, Action<Transaction> onWarmup)
            : Nethermind.Evm.TransactionProcessing.ITransactionProcessor
        {
            public Nethermind.Evm.TransactionProcessing.TransactionResult Process(Transaction transaction, Nethermind.Evm.Tracing.ITxTracer txTracer, Nethermind.Evm.TransactionProcessing.ExecutionOptions options)
            {
                if ((options & Nethermind.Evm.TransactionProcessing.ExecutionOptions.Warmup) != 0) onWarmup(transaction);
                return inner.Process(transaction, txTracer, options);
            }

            public void SetBlockExecutionContext(BlockHeader blockHeader) => inner.SetBlockExecutionContext(blockHeader);
            public void SetBlockExecutionContext(in Nethermind.Evm.BlockExecutionContext blockExecutionContext) => inner.SetBlockExecutionContext(in blockExecutionContext);
        }
    }

    /// <summary>
    /// The recovery a test drives by hand: a published sender bumps the count and pulses the waiters, the way the real
    /// one's batches and completion do.
    /// </summary>
    private sealed class FakeSenderRecovery : ISenderRecoveryTracker, ISenderRecoveryProgress
    {
        private readonly object _gate = new();
        private int _recovered;
        private volatile bool _completed;

        public ISenderRecoveryProgress? GetInFlight(Transaction[] txs) => this;
        public int Recovered => Volatile.Read(ref _recovered);
        public bool IsCompleted => _completed;

        public Action? OnWait { get; set; }

        public ConcurrentQueue<Transaction> HelpedWith { get; } = new();

        void ISenderRecoveryProgress.HelpUntilRecovered(Transaction tx) => HelpedWith.Enqueue(tx);

        public bool WaitForCompletion(int millisecondsTimeout)
        {
            OnWait?.Invoke();
            lock (_gate)
            {
                return _completed || Monitor.Wait(_gate, millisecondsTimeout);
            }
        }

        public void Publish(Transaction tx, Address sender) => PublishWave((tx, sender));

        /// <summary>Publishes several senders as one wave.</summary>
        /// <remarks>
        /// A waiter rescans when the recovered count moves, and past its spin window on every wake as well,
        /// so publishing one at a time pulses it awake straight into the gap between the writes: it claims
        /// the first sender alone, finds nothing else ready and recruits no one. Every sender is therefore
        /// set before the count moves and before the pulse.
        /// </remarks>
        public void PublishWave(params ReadOnlySpan<(Transaction Tx, Address Sender)> wave)
        {
            foreach ((Transaction tx, Address sender) in wave)
            {
                tx.SenderAddress = sender;
            }

            Interlocked.Add(ref _recovered, wave.Length);
            lock (_gate)
            {
                Monitor.PulseAll(_gate);
            }
        }

        public void Complete()
        {
            lock (_gate)
            {
                _completed = true;
                Monitor.PulseAll(_gate);
            }
        }
    }

    /// <summary>
    /// Gates transaction-warm scopes at <c>SetBlockExecutionContext</c> — which the address
    /// warmer never calls, so its scope builds on the shared env pool pass through ungated —
    /// signalling arrival and counting warm executions for deterministic overtake tests.
    /// </summary>
    private sealed class TxWarmGatePolicy(
        PrewarmerEnvFactory factory,
        PreBlockCaches caches,
        ManualResetEventSlim gate,
        CountdownEvent txScopesInFlight,
        Action onTxScope,
        Action onWarmup,
        Action? onTxWarmEnvReturn = null,
        Action? onIdleEnvReturn = null,
        Action? beforeCreate = null,
        bool retain = true,
        Action<Transaction>? onWarmupTx = null,
        Action<Transaction, IReadOnlyTxProcessingScope>? onWarmupTxScope = null,
        Action? onWarmupAfter = null)
        : IPooledObjectPolicy<IPrewarmerEnv>
    {
        private readonly ManualResetEventSlim _gate = gate;
        private readonly CountdownEvent _txScopesInFlight = txScopesInFlight;
        private readonly Action _onTxScope = onTxScope;
        private readonly Action _onWarmup = onWarmup;
        private readonly Action? _onTxWarmEnvReturn = onTxWarmEnvReturn;
        private readonly Action? _onIdleEnvReturn = onIdleEnvReturn;
        private readonly Action<Transaction>? _onWarmupTx = onWarmupTx;
        private readonly Action<Transaction, IReadOnlyTxProcessingScope>? _onWarmupTxScope = onWarmupTxScope;
        private readonly Action? _onWarmupAfter = onWarmupAfter;

        public IPrewarmerEnv Create()
        {
            beforeCreate?.Invoke();
            return new GateEnv(factory.Create(caches), this);
        }

        public bool Return(IPrewarmerEnv obj)
        {
            // The address warmer shares the pool; count only envs that built a tx-warm scope, and clear the marks
            // so pooled reuse by another section does not double-count. Every other renter builds a scope, so an
            // env returned without one was a tx worker that found nothing to do.
            if (obj is GateEnv env)
            {
                if (env.BuiltTxWarmScope)
                {
                    env.BuiltTxWarmScope = false;
                    _onTxWarmEnvReturn?.Invoke();
                }
                else if (!env.BuiltScope)
                {
                    _onIdleEnvReturn?.Invoke();
                }

                env.BuiltScope = false;
            }
            return retain;
        }

        private sealed class GateEnv(IPrewarmerEnv inner, TxWarmGatePolicy owner) : IPrewarmerEnv
        {
            public bool BuiltTxWarmScope;
            public bool BuiltScope;

            public bool TryBuild(BlockHeader? baseBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope) => inner.TryBuild(baseBlock, out scope);

            public bool TryBuildAtTarget(BlockHeader targetBlock, [NotNullWhen(true)] out IReadOnlyTxProcessingScope? scope)
            {
                BuiltScope = true;
                scope = new GateScope(inner.BuildAtTarget(targetBlock), owner, this);
                return true;
            }
            public ReadOnlySpan<IHasAccessList> SystemAccessLists => inner.SystemAccessLists;
            public void Dispose() => inner.Dispose();
        }

        private sealed class GateScope : IReadOnlyTxProcessingScope
        {
            private readonly IReadOnlyTxProcessingScope _inner;
            private readonly GateTxProcessor _processor;

            public GateScope(IReadOnlyTxProcessingScope inner, TxWarmGatePolicy owner, GateEnv env)
            {
                _inner = inner;
                _processor = new(inner.TransactionProcessor, owner, env, this);
            }

            public Nethermind.Evm.TransactionProcessing.ITransactionProcessor TransactionProcessor => _processor;
            public IWorldState WorldState => _inner.WorldState;
            public void Dispose() => _inner.Dispose();
        }

        private sealed class GateTxProcessor(
            Nethermind.Evm.TransactionProcessing.ITransactionProcessor inner,
            TxWarmGatePolicy owner,
            GateEnv env,
            GateScope scope)
            : Nethermind.Evm.TransactionProcessing.ITransactionProcessor
        {
            public Nethermind.Evm.TransactionProcessing.TransactionResult Process(Transaction transaction, Nethermind.Evm.Tracing.ITxTracer txTracer, Nethermind.Evm.TransactionProcessing.ExecutionOptions options)
            {
                bool warmup = (options & Nethermind.Evm.TransactionProcessing.ExecutionOptions.Warmup) != 0;
                if (warmup)
                {
                    owner._onWarmup();
                    owner._onWarmupTx?.Invoke(transaction);
                    owner._onWarmupTxScope?.Invoke(transaction, scope);
                }

                try
                {
                    return inner.Process(transaction, txTracer, options);
                }
                finally
                {
                    if (warmup) owner._onWarmupAfter?.Invoke();
                }
            }

            public void SetBlockExecutionContext(BlockHeader blockHeader) => inner.SetBlockExecutionContext(blockHeader);

            public void SetBlockExecutionContext(in Nethermind.Evm.BlockExecutionContext blockExecutionContext)
            {
                env.BuiltTxWarmScope = true;
                owner._onTxScope();
                // Once the gate is open, later scopes pass straight through without signalling.
                if (!owner._gate.IsSet) owner._txScopesInFlight.Signal();
                owner._gate.Wait();
                inner.SetBlockExecutionContext(in blockExecutionContext);
            }
        }
    }

    /// <summary>
    /// The prewarmer waits on the recovery the engine handler started, so the tracker the container hands it must be
    /// the pipeline's own instance; any other would report nothing in flight and every late sender would be final.
    /// </summary>
    [Test]
    public void PreWarmer_IsHandedThePipelineSenderRecovery()
    {
        BlockCachePreWarmer preWarmer = (BlockCachePreWarmer)_processingScope.Resolve<IBlockCachePreWarmer>();

        Assert.That(preWarmer.SenderRecovery, Is.SameAs(_container.Resolve<RecoverSignatures>()));
    }

    [Test]
    public void GroupTransactionsBySender_ClaimsGroupedTransactionsAndLeavesUnrecoveredOnesUnclaimed()
    {
        Transaction late = GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000);
        late.SenderAddress = null;
        Block block = Build.A.Block.WithTransactions(
            GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
            late,
            GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: 100_000)).TestObject;
        ulong[] unclaimed = new ulong[BlockCachePreWarmer.UnclaimedWordCount(3)];
        BlockCachePreWarmer.InitUnclaimed(unclaimed, 3);

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> firstPass = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4, unclaimed: unclaimed);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(firstPass.Count, Is.EqualTo(1), "the unrecovered tx is left unclaimed for a later wave once its sender lands");
                Assert.That(unclaimed[0], Is.EqualTo(0b010UL));
            }
        }
        finally
        {
            DisposeGroups(firstPass);
        }

        late.SenderAddress = TestItem.AddressB;
        ArrayPoolList<BlockCachePreWarmer.WarmupJob> secondPass = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4, unclaimed: unclaimed);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(secondPass.Count, Is.EqualTo(1));
                Assert.That(FindGroup(secondPass, TestItem.AddressB)[0].Index, Is.EqualTo(1));
                Assert.That(unclaimed[0], Is.Zero);
            }
        }
        finally
        {
            DisposeGroups(secondPass);
        }

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> thirdPass = BlockCachePreWarmer.GroupTransactionsBySender(block, maxWorkers: 4, unclaimed: unclaimed);
        Assert.That(thirdPass.Count, Is.Zero);
        thirdPass.Dispose();
    }

    [Test]
    public void InitUnclaimed_SetsExactTransactionBits([Values(0, 1, 63, 64, 65, 128, 130)] int txCount)
    {
        int wordCount = BlockCachePreWarmer.UnclaimedWordCount(txCount);
        ulong[] unclaimed = new ulong[wordCount];
        BlockCachePreWarmer.InitUnclaimed(unclaimed, txCount);

        int totalSetBits = 0;
        foreach (ulong word in unclaimed)
        {
            totalSetBits += BitOperations.PopCount(word);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(totalSetBits, Is.EqualTo(txCount));
            for (int i = 0; i < txCount; i++)
            {
                Assert.That((unclaimed[i >> 6] & (1UL << (i & 63))) != 0, Is.True, $"bit {i} must be set");
            }

            if ((txCount & 63) != 0)
            {
                ulong tailUnusedMask = ~((1UL << (txCount & 63)) - 1);
                Assert.That(unclaimed[wordCount - 1] & tailUnusedMask, Is.Zero, "bits past txCount must stay clear");
            }
        }
    }

    [Test]
    public void GroupTransactionsBySender_OvertakenAcrossWordBoundary_ClaimsOvertakenBitsEvenWhenUnrecovered()
    {
        const int txCount = 135;
        Transaction[] txs = new Transaction[txCount];
        for (int i = 0; i < txCount; i++)
        {
            txs[i] = Build.A.Transaction.WithNonce(0).WithGasLimit(100_000).WithTo(TestItem.AddressD)
                .WithSenderAddress(i == 65 || i == 128 ? Address.FromNumber((ulong)(i + 1000)) : null).TestObject;
        }

        Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).TestObject;
        ulong[] unclaimed = new ulong[BlockCachePreWarmer.UnclaimedWordCount(txCount)];
        BlockCachePreWarmer.InitUnclaimed(unclaimed, txCount);

        ArrayPoolList<BlockCachePreWarmer.WarmupJob> jobs = BlockCachePreWarmer.GroupTransactionsBySender(
            block, maxWorkers: 4, unclaimed: unclaimed, mainThreadTxIndex: 64);
        try
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(jobs.Count, Is.EqualTo(2), "recovered txs past mainThreadTxIndex are grouped");
                Assert.That(jobs[0].FirstIndex, Is.EqualTo(65));
                Assert.That(jobs[1].FirstIndex, Is.EqualTo(128));
                Assert.That(unclaimed[0], Is.Zero, "word 0 (txs 0..63) is overtaken and cleared");
                Assert.That(unclaimed[1] & 0b11UL, Is.Zero, "tx 64 (overtaken) and tx 65 (grouped) are both cleared in word 1");
                Assert.That(unclaimed[1] & (1UL << 2), Is.Not.Zero, "tx 66 remains unclaimed");
                Assert.That(unclaimed[2] & 1UL, Is.Zero, "tx 128 was grouped and cleared");
                Assert.That(unclaimed[2] & (1UL << 1), Is.Not.Zero, "tx 129 remains unclaimed");
            }
        }
        finally
        {
            DisposeGroups(jobs);
        }
    }

    /// <summary>
    /// Multiple staggered late waves across several bitmap words — with tx 0 pinned unrecovered for the entire block —
    /// warm every recovered transaction exactly once and terminate cleanly once recovery finishes.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public void PreWarmCaches_LateWavesWithPinnedEarlyUnrecoveredTx_WarmsEveryRecoveredTxExactlyOnce(CancellationToken testToken)
    {
        const int txCount = 260;
        const int concurrency = 4;
        Transaction[] txs = new Transaction[txCount];
        Address[] senders = new Address[txCount];
        for (int i = 0; i < txCount; i++)
        {
            senders[i] = Address.FromNumber((ulong)(0x10_000 + (i % 64)));
            txs[i] = Build.A.Transaction
                .WithNonce((ulong)(i / 64))
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressD)
                // Only indices 1..15 are ready at Load; tx 0 stays null for the whole block to pin the head.
                .WithSenderAddress(i is >= 1 and <= 15 ? senders[i] : null)
                .TestObject;
        }

        Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).TestObject;
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        FakeSenderRecovery recovery = new();

        ConcurrentDictionary<Transaction, int> warmCounts = new(ReferenceEqualityComparer.Instance);
        using ManualResetEventSlim openGate = new(initialState: true);
        WarmupCountingPolicy policy = new(envFactory, preBlockCaches, openGate,
            onWarmup: static () => { },
            onWarmupTx: (tx, _) => warmCounts.AddOrUpdate(tx, 1, static (_, count) => count + 1));

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: concurrency * 2,
            concurrency: concurrency,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance,
            senderRecovery: recovery);

        BlockHeader parent = BuildParentHeader();
        using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance);

            int[][] waveBounds = [[16, 70], [70, 140], [140, 200], [200, txCount]];
            foreach (int[] bounds in waveBounds)
            {
                (Transaction Tx, Address Sender)[] wave = new (Transaction, Address)[bounds[1] - bounds[0]];
                for (int i = bounds[0]; i < bounds[1]; i++)
                {
                    wave[i - bounds[0]] = (txs[i], senders[i]);
                }

                recovery.PublishWave(wave);
                // Let workers drain part or all of the wave before the next wave lands.
                SpinWait.SpinUntil(() => testToken.IsCancellationRequested || warmCounts.Count >= bounds[0], TimeSpan.FromSeconds(5));
            }

            recovery.Complete();
            Assert.That(warmTask.Wait(TimeSpan.FromSeconds(20), testToken), Is.True, "warming must terminate");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warmCounts.ContainsKey(txs[0]), Is.False, "tx 0 stayed unrecovered and must never be warmed");
            Assert.That(warmCounts.Count, Is.EqualTo(txCount - 1), "every recovered transaction across all waves must be warmed");
            for (int i = 1; i < txCount; i++)
            {
                Assert.That(warmCounts.GetValueOrDefault(txs[i]), Is.EqualTo(1), $"tx[{i}] must be warmed exactly once");
            }
        }
    }

    /// <summary>
    /// When the initial wave already claims words 0 and 1 (advancing firstUnclaimedWord to 2), a main-thread progress
    /// update inside word 1 (index 64) must not falsely mark index 128 in word 2 as overtaken during a late wave.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_LateWaveInLaterWord_NotFalselyClearedByEarlierWordMainThreadProgress(CancellationToken testToken)
    {
        const int txCount = 135;
        Transaction[] txs = new Transaction[txCount];
        Address[] lateSenders = new Address[txCount - 128];
        for (int i = 0; i < txCount; i++)
        {
            Address sender = Address.FromNumber((ulong)(0x20_000 + i));
            if (i >= 128) lateSenders[i - 128] = sender;
            txs[i] = Build.A.Transaction
                .WithNonce(0)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressD)
                .WithSenderAddress(i < 128 ? sender : null)
                .TestObject;
        }

        Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).TestObject;
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        FakeSenderRecovery recovery = new();

        using ManualResetEventSlim gate = new(initialState: false);
        using CountdownEvent txScopesInFlight = new(2);
        ConcurrentDictionary<Transaction, int> warmCounts = new(ReferenceEqualityComparer.Instance);
        TxWarmGatePolicy policy = new(envFactory, preBlockCaches, gate, txScopesInFlight,
            onTxScope: static () => { },
            onWarmup: static () => { },
            onWarmupTx: tx => warmCounts.AddOrUpdate(tx, 1, static (_, count) => count + 1));

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 4,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance,
            senderRecovery: recovery);

        BlockHeader parent = BuildParentHeader();
        using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance);
            try
            {
                Assert.That(txScopesInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                    "precondition: both workers must park on initial jobs so words 0 and 1 are claimed");

                // Advance main thread to index 64 (word 1, bit 0) while firstUnclaimedWord is already 2.
                for (int i = 0; i <= 64; i++) preWarmer.OnBeforeTxExecution();

                (Transaction Tx, Address Sender)[] wave = new (Transaction, Address)[txCount - 128];
                for (int i = 128; i < txCount; i++) wave[i - 128] = (txs[i], lateSenders[i - 128]);
                recovery.PublishWave(wave);
                recovery.Complete();
            }
            finally
            {
                gate.Set();
            }

            Assert.That(warmTask.Wait(TimeSpan.FromSeconds(10), testToken), Is.True, "warming must terminate");
        }

        using (Assert.EnterMultipleScope())
        {
            for (int i = 128; i < txCount; i++)
            {
                Assert.That(warmCounts.GetValueOrDefault(txs[i]), Is.EqualTo(1), $"late tx[{i}] in word 2 must not be dropped as overtaken");
            }
        }
    }

    /// <summary>
    /// A sender filled in without bumping <see cref="ISenderRecoveryProgress.Recovered"/> (e.g. lagged batch
    /// publication or inline recovery) is still picked up by a forced regroup once <see cref="WaitForArrival"/>
    /// rescans past the spin window, without livelocking.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_LateSenderWithoutProgressBump_IsWarmedAfterArrivalWindow(CancellationToken testToken)
    {
        Transaction late = GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000);
        late.SenderAddress = null;
        Block block = Build.A.Block
            .WithTransactions(
                GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000),
                late,
                GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000))
            .WithGasLimit(30_000_000)
            .TestObject;

        FakeSenderRecovery recovery = new();
        using ManualResetEventSlim waiterEnteredSleep = new(initialState: false);
        recovery.OnWait = () =>
        {
            // Fill SenderAddress directly without advancing recovery.Recovered or completing recovery.
            late.SenderAddress = TestItem.AddressB;
            waiterEnteredSleep.Set();
        };

        int warmedTxs = RunGatedFanOut(block, testToken, whileParked: static () => { }, recovery: recovery);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(waiterEnteredSleep.IsSet, Is.True, "precondition: waiter must have reached WaitForCompletion");
            Assert.That(warmedTxs, Is.EqualTo(3), "late tx must be warmed even when recovery.Recovered never moved");
        }
    }

    /// <summary>
    /// Transactions of the same sender arriving together in a late wave stay grouped in ascending block order on one
    /// worker scope, and a wave larger than the worker degree does not recruit helpers past the degree.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_LateWave_GroupsSameSenderInOrderAndBoundsConcurrencyToDegree(CancellationToken testToken)
    {
        const int concurrency = 2;
        Transaction lateA0 = GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000);
        Transaction lateA1 = GroupingTx(TestItem.PrivateKeyA, nonce: 1, gasLimit: 100_000);
        Transaction lateA2 = GroupingTx(TestItem.PrivateKeyA, nonce: 2, gasLimit: 100_000);
        Transaction[] lateOthers = new Transaction[12];
        for (int i = 0; i < lateOthers.Length; i++)
        {
            lateOthers[i] = Build.A.Transaction.WithNonce(0).WithGasLimit(100_000).WithTo(TestItem.AddressD)
                .WithSenderAddress(null).TestObject;
        }
        lateA0.SenderAddress = null;
        lateA1.SenderAddress = null;
        lateA2.SenderAddress = null;

        // Interleave sender A's late txs with other senders so grouping must gather non-adjacent indices in order.
        List<Transaction> blockTxs =
        [
            GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000),
            GroupingTx(TestItem.PrivateKeyD, nonce: 0, gasLimit: 100_000),
            lateA0,
            lateOthers[0],
            lateA1,
            lateOthers[1],
            lateA2,
        ];
        blockTxs.AddRange(lateOthers[2..]);
        Block block = Build.A.Block.WithNumber(1).WithTransactions([.. blockTxs]).WithGasLimit(30_000_000).TestObject;

        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        FakeSenderRecovery recovery = new();

        List<ulong> senderAOrder = [];
        ConcurrentDictionary<IReadOnlyTxProcessingScope, byte> senderAScopes = new(ReferenceEqualityComparer.Instance);
        int activeWarmups = 0;
        int maxActiveWarmups = 0;
        int totalWarmups = 0;

        using ManualResetEventSlim gate = new(initialState: false);
        using CountdownEvent txScopesInFlight = new(concurrency);
        TxWarmGatePolicy policy = new(envFactory, preBlockCaches, gate, txScopesInFlight,
            onTxScope: static () => { },
            onWarmup: () =>
            {
                Interlocked.Increment(ref totalWarmups);
                int current = Interlocked.Increment(ref activeWarmups);
                int prev;
                while (current > (prev = Volatile.Read(ref maxActiveWarmups)))
                {
                    Interlocked.CompareExchange(ref maxActiveWarmups, current, prev);
                }
            },
            onWarmupTx: tx =>
            {
                if (tx.SenderAddress == TestItem.AddressA)
                {
                    lock (senderAOrder) senderAOrder.Add(tx.Nonce);
                }
            },
            onWarmupTxScope: (tx, scope) =>
            {
                if (tx.SenderAddress == TestItem.AddressA) senderAScopes.TryAdd(scope, 0);
            },
            onWarmupAfter: () => Interlocked.Decrement(ref activeWarmups));

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 8,
            concurrency: concurrency,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance,
            senderRecovery: recovery);

        BlockHeader parent = BuildParentHeader();
        using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance);
            try
            {
                Assert.That(txScopesInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                    "precondition: both initial workers must be parked");

                List<(Transaction Tx, Address Sender)> wave =
                [
                    (lateA0, TestItem.AddressA),
                    (lateA1, TestItem.AddressA),
                    (lateA2, TestItem.AddressA),
                ];
                for (int i = 0; i < lateOthers.Length; i++)
                {
                    wave.Add((lateOthers[i], Address.FromNumber((ulong)(0x30_000 + i))));
                }

                recovery.PublishWave(wave.ToArray());
                recovery.Complete();
            }
            finally
            {
                gate.Set();
            }

            Assert.That(warmTask.Wait(TimeSpan.FromSeconds(10), testToken), Is.True, "warming must terminate");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(totalWarmups, Is.EqualTo(blockTxs.Count), "every initial and late tx must be warmed");
            Assert.That(senderAOrder, Is.EqualTo(new ulong[] { 0, 1, 2 }), "same-sender txs in a late wave stay grouped in ascending order");
            Assert.That(senderAScopes.Count, Is.EqualTo(1), "an unsplit same-sender late group warms on one worker scope");
            Assert.That(maxActiveWarmups, Is.LessThanOrEqualTo(concurrency), "late recruitment must never exceed the fan-out degree");
        }
    }

    /// <summary>
    /// When recovery progress advances while the waiter is busy warming an earlier late job, a non-waiter worker
    /// leaving its initial jobs sweeps and warms the newly arrived wave via progress-triggered regrouping instead of
    /// exiting and waiting for the waiter to return.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_ProgressTriggeredRegroup_SweepsNewWaveWhileWaiterIsBusy(CancellationToken testToken)
    {
        Transaction tx0 = GroupingTx(TestItem.PrivateKeyA, nonce: 0, gasLimit: 100_000);
        Transaction tx1 = GroupingTx(TestItem.PrivateKeyB, nonce: 0, gasLimit: 100_000);
        Transaction tx2 = GroupingTx(TestItem.PrivateKeyC, nonce: 0, gasLimit: 100_000);
        tx1.SenderAddress = null;
        tx2.SenderAddress = null;
        Block block = Build.A.Block.WithNumber(1).WithTransactions(tx0, tx1, tx2).WithGasLimit(30_000_000).TestObject;

        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();
        FakeSenderRecovery recovery = new();

        using ManualResetEventSlim openGate = new(initialState: true);
        using ManualResetEventSlim gate0 = new(initialState: false);
        using ManualResetEventSlim gate1 = new(initialState: false);
        using ManualResetEventSlim tx0InFlight = new(initialState: false);
        using ManualResetEventSlim tx1InFlight = new(initialState: false);
        using ManualResetEventSlim tx2Warmed = new(initialState: false);
        using ManualResetEventSlim waiterWaiting = new(initialState: false);
        recovery.OnWait = waiterWaiting.Set;

        ConcurrentDictionary<Transaction, int> warmCounts = new(ReferenceEqualityComparer.Instance);
        using CancellationTokenSource warmCts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        WarmupCountingPolicy policy = new(envFactory, preBlockCaches, openGate,
            onWarmup: static () => { },
            onWarmupTx: (tx, _) =>
            {
                warmCounts.AddOrUpdate(tx, 1, static (_, count) => count + 1);
                if (ReferenceEquals(tx, tx0))
                {
                    tx0InFlight.Set();
                    gate0.Wait(warmCts.Token);
                }
                else if (ReferenceEquals(tx, tx1))
                {
                    tx1InFlight.Set();
                    gate1.Wait(warmCts.Token);
                }
                else if (ReferenceEquals(tx, tx2))
                {
                    tx2Warmed.Set();
                }
            });

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 4,
            concurrency: 2,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance,
            senderRecovery: recovery);

        BlockHeader parent = BuildParentHeader();
        using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
        {
            Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance, warmCts.Token);
            bool completed = false;
            try
            {
                try
                {
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(tx0InFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                            "precondition: worker 0 must be parked inside tx0");
                        Assert.That(waiterWaiting.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                            "precondition: worker 1 must claim the waiter role before Wave 1 lands");
                    }

                    recovery.Publish(tx1, TestItem.AddressB);
                    Assert.That(tx1InFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                        "precondition: the waiter must pick up Wave 1 and park inside tx1");

                    // Publish Wave 2 while the waiter is still held in tx1, then release the non-waiter from tx0.
                    recovery.Publish(tx2, TestItem.AddressC);
                    gate0.Set();

                    Assert.That(tx2Warmed.Wait(TimeSpan.FromSeconds(5), testToken), Is.True,
                        "the non-waiter worker must sweep and warm Wave 2 via progress-triggered regrouping while the waiter is busy");
                }
                finally
                {
                    gate0.Set();
                    gate1.Set();
                    recovery.Complete();
                }

                completed = warmTask.Wait(TimeSpan.FromSeconds(10), testToken);
            }
            finally
            {
                if (!completed)
                {
                    warmCts.Cancel();
                    warmTask.Wait(TimeSpan.FromSeconds(5), CancellationToken.None);
                }
            }

            Assert.That(completed, Is.True, "warming must terminate");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(warmCounts.GetValueOrDefault(tx0), Is.EqualTo(1));
            Assert.That(warmCounts.GetValueOrDefault(tx1), Is.EqualTo(1));
            Assert.That(warmCounts.GetValueOrDefault(tx2), Is.EqualTo(1));
        }
    }

    /// <summary>
    /// Without an in-flight recovery tracker, intermediate draining workers coalesce onto an earlier empty late sweep
    /// instead of rescanning the unclaimed bitmap on every worker exit, while the final worker finishing initial jobs
    /// still runs one sweep so untracked senders arriving mid-fan-out are warmed.
    /// </summary>
    [Test]
    [CancelAfter(15_000)]
    public void PreWarmCaches_WithoutRecoveryTracker_CoalescesEmptySweepsAndPreservesFinalSweep(
        [Values] bool lateWaveArrivesBeforeLastWorker,
        CancellationToken testToken)
    {
        const int concurrency = 6;
        const int unclaimedCount = 32;
        Transaction[] initial = new Transaction[concurrency];
        ManualResetEventSlim[] txGates = new ManualResetEventSlim[concurrency];
        Dictionary<Transaction, int> initialIndices = [with(ReferenceEqualityComparer.Instance)];
        for (int i = 0; i < concurrency; i++)
        {
            txGates[i] = new ManualResetEventSlim(initialState: false);
            initial[i] = Build.A.Transaction
                .WithNonce(0)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressD)
                .WithSenderAddress(Address.FromNumber((ulong)(0x40_000 + i)))
                .TestObject;
            initialIndices[initial[i]] = i;
        }

        Transaction[] unclaimed = new Transaction[unclaimedCount];
        for (int i = 0; i < unclaimedCount; i++)
        {
            unclaimed[i] = Build.A.Transaction
                .WithNonce(0)
                .WithGasLimit(100_000)
                .WithTo(TestItem.AddressD)
                .WithSenderAddress(null)
                .TestObject;
        }

        Block block = Build.A.Block
            .WithNumber(1)
            .WithTransactions([.. initial, .. unclaimed])
            .WithGasLimit(30_000_000)
            .TestObject;

        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        using ManualResetEventSlim openGate = new(initialState: true);
        using CountdownEvent unusedScopes = new(1);
        using CountdownEvent initialInFlight = new(concurrency);
        using SemaphoreSlim envReturned = new(0, concurrency * 2);
        using CancellationTokenSource warmCts = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        ConcurrentDictionary<Transaction, int> warmCounts = new(ReferenceEqualityComparer.Instance);

        try
        {
            TxWarmGatePolicy policy = new(
                envFactory,
                preBlockCaches,
                openGate,
                unusedScopes,
                onTxScope: static () => { },
                onWarmup: static () => { },
                onTxWarmEnvReturn: () => envReturned.Release(),
                onWarmupTx: tx =>
                {
                    warmCounts.AddOrUpdate(tx, 1, static (_, count) => count + 1);
                    if (initialIndices.TryGetValue(tx, out int idx))
                    {
                        initialInFlight.Signal();
                        txGates[idx].Wait(warmCts.Token);
                    }
                });

            using BlockCachePreWarmer preWarmer = new(
                policy,
                minPoolSize: concurrency * 2,
                concurrency: concurrency,
                parallelExecutionBatchRead: true,
                nodeStorageCache,
                preBlockCaches,
                LimboLogs.Instance,
                senderRecovery: null);

            int sweepsAfterIntermediateWorkers = -1;
            BlockHeader parent = BuildParentHeader();
            using (_processingScope.Resolve<IWorldState>().BeginScope(parent))
            {
                Task warmTask = StartPrewarming(preWarmer, block, parent, Osaka.Instance, warmCts.Token);
                bool completed = false;
                try
                {
                    try
                    {
                        Assert.That(initialInFlight.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                            "precondition: all workers must hold one initial job each");

                        // Drain workers 0..4 strictly one after another so each exits after the prior worker parked.
                        for (int i = 0; i < concurrency - 1; i++)
                        {
                            txGates[i].Set();
                            Assert.That(envReturned.Wait(TimeSpan.FromSeconds(10), testToken), Is.True,
                                $"worker {i} must finish draining and return its env");
                        }

                        sweepsAfterIntermediateWorkers = preWarmer.LateRegroupCount;

                        if (lateWaveArrivesBeforeLastWorker)
                        {
                            unclaimed[0].SenderAddress = TestItem.AddressB;
                            unclaimed[1].SenderAddress = TestItem.AddressC;
                        }
                    }
                    finally
                    {
                        foreach (ManualResetEventSlim txGate in txGates) txGate.Set();
                    }

                    completed = warmTask.Wait(TimeSpan.FromSeconds(10), testToken);
                }
                finally
                {
                    if (!completed)
                    {
                        warmCts.Cancel();
                        warmTask.Wait(TimeSpan.FromSeconds(5), CancellationToken.None);
                    }
                }

                Assert.That(completed, Is.True, "warming must terminate");
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(sweepsAfterIntermediateWorkers, Is.EqualTo(1),
                    "workers 1..4 must coalesce onto worker 0's empty sweep while initial job 5 is still running");
                if (lateWaveArrivesBeforeLastWorker)
                {
                    Assert.That(warmCounts.Count, Is.EqualTo(concurrency + 2));
                    Assert.That(warmCounts.GetValueOrDefault(unclaimed[0]), Is.EqualTo(1));
                    Assert.That(warmCounts.GetValueOrDefault(unclaimed[1]), Is.EqualTo(1));
                    Assert.That(preWarmer.LateRegroupCount, Is.EqualTo(3));
                }
                else
                {
                    Assert.That(warmCounts.Count, Is.EqualTo(concurrency));
                    Assert.That(preWarmer.LateRegroupCount, Is.EqualTo(2),
                        "only the first draining worker and the worker completing the last initial job sweep");
                }
            }
        }
        finally
        {
            foreach (ManualResetEventSlim txGate in txGates) txGate?.Dispose();
        }
    }

    /// <summary>
    /// Without a recovery tracker in flight, unclaimed transactions do not inflate the initial worker count: workers
    /// never wait without a tracker, so starting extra slots beyond <c>_initialJobCount</c> would only rent environments
    /// and leave idle.
    /// </summary>
    [Test]
    public async Task PreWarmCaches_WithoutRecoveryTracker_DoesNotStartIdleWorkersForUnclaimedTransactions([Values(0, 1)] int readySenders)
    {
        Transaction[] txs = new Transaction[readySenders + 10];
        for (int i = 0; i < readySenders; i++)
        {
            txs[i] = GroupingTx(TestItem.PrivateKeyA, nonce: (uint)i, gasLimit: 100_000);
        }
        for (int i = readySenders; i < txs.Length; i++)
        {
            txs[i] = Build.A.Transaction.WithNonce(0).WithGasLimit(100_000).WithTo(TestItem.AddressD).WithSenderAddress(null).TestObject;
        }

        Block block = Build.A.Block.WithNumber(1).WithTransactions(txs).WithGasLimit(30_000_000).TestObject;
        PrewarmerEnvFactory envFactory = _processingScope.Resolve<PrewarmerEnvFactory>();
        PreBlockCaches preBlockCaches = _processingScope.Resolve<PreBlockCaches>();
        NodeStorageCache nodeStorageCache = _processingScope.Resolve<NodeStorageCache>();

        using ManualResetEventSlim openGate = new(initialState: true);
        using CountdownEvent unusedScopes = new(1);
        int txWarmEnvReturns = 0;
        int idleEnvReturns = 0;
        TxWarmGatePolicy policy = new(
            envFactory,
            preBlockCaches,
            openGate,
            unusedScopes,
            onTxScope: static () => { },
            onWarmup: static () => { },
            onTxWarmEnvReturn: () => Interlocked.Increment(ref txWarmEnvReturns),
            onIdleEnvReturn: () => Interlocked.Increment(ref idleEnvReturns));

        using BlockCachePreWarmer preWarmer = new(
            policy,
            minPoolSize: 8,
            concurrency: 4,
            parallelExecutionBatchRead: true,
            nodeStorageCache,
            preBlockCaches,
            LimboLogs.Instance,
            senderRecovery: null);

        await RunPreWarmCaches(preWarmer, block, BuildParentHeader(), Osaka.Instance);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(idleEnvReturns, Is.Zero, "no extra worker should rent an env only to leave without warming");
            Assert.That(txWarmEnvReturns, Is.EqualTo(readySenders));
            Assert.That(preWarmer.LateRegroupCount, Is.EqualTo(readySenders));
        }
    }

    [Test]
    public void TryClaimJob_FrontAndBack_MeetWithoutSharingAJob()
    {
        long taken = 0;
        List<int> front = [];
        List<int> back = [];

        // Front and back alternate over five jobs: the front takes 0, 1, 2 and the back 4, 3.
        for (int i = 0; i < 10; i++)
        {
            bool fromBack = i % 2 == 1;
            if (BlockCachePreWarmer.TryClaimJob(ref taken, 5, fromBack, out int index)) (fromBack ? back : front).Add(index);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(front, Is.EqualTo(new[] { 0, 1, 2 }), "the front takes block order");
            Assert.That(back, Is.EqualTo(new[] { 4, 3 }), "the back takes from the end");
            Assert.That(BlockCachePreWarmer.TryClaimJob(ref taken, 5, fromBack: false, out _), Is.False, "every job is handed out once");
        }
    }

    [Test]
    public void TryClaimJob_Concurrently_HandsOutEveryJobExactlyOnce()
    {
        const int jobs = 10_000;
        long taken = 0;
        int[] claims = new int[jobs];

        Parallel.For(0, 8, worker =>
        {
            while (BlockCachePreWarmer.TryClaimJob(ref taken, jobs, fromBack: worker % 2 == 1, out int index))
                Interlocked.Increment(ref claims[index]);
        });

        Assert.That(claims, Is.All.EqualTo(1));
    }

    [Test]
    public void CancellationPollTracers_AreMarkedStackIndependent(
        [Values(typeof(BlockCachePreWarmer.InFlightCancellationTracer), typeof(FootprintRecorder.OutcomeTracer))] Type tracerType)
    {
        // Without the marker the EVM runs these cancelable executions on pinned StackPool arrays instead of its stack slab.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(tracerType.IsAssignableTo(typeof(IStackIndependentCancellationPoll)), Is.True);
            Assert.That(tracerType.IsSealed, Is.True, "a subclass would inherit the marker with any IsCancelled override");
        }
    }
}
