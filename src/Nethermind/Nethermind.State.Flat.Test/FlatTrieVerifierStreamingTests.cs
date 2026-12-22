// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.ScopeProvider;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

/// <summary>
/// Verifies a synced state by rebuilding its tries from flat, on a database of each trie layout: every node stored, no
/// storage leaf, and state leaf stubs, alone and together, and with storage buckets.
/// </summary>
/// <remarks>
/// A corrupted state must be counted as the trie walk counts it on the same database, as the walk is what counts every
/// disagreement the rebuild finds.
/// </remarks>
[TestFixture(false, false, 0)]
[TestFixture(true, false, 0)]
[TestFixture(false, true, 0)]
[TestFixture(true, true, 0)]
[TestFixture(true, true, 16)]
public class FlatTrieVerifierStreamingTests(bool elideStorageLeaves, bool elideStateLeaves, int storageTrieBucketSize)
{
    private readonly FlatTrieLayout _layout = new(elideStorageLeaves, elideStateLeaves, storageTrieBucketSize);
    private readonly FlatTrieLayout _seedLayout = FlatTrieLayout.Full with { FullAddressStorageKeys = elideStorageLeaves };

    // Enough slots for the root and all its children to be full branches, so the storage is built in parts.
    private const int LargeSlotCount = 4096;
    private static readonly int[] SlotCounts = [0, 1, 2, 5, 16, 17, 40, 300];
    private const int AccountCount = 64;

    private SnapshotableMemColumnsDb<FlatDbColumns> _db = null!;
    private IPersistence _persistence = null!;
    private Address[] _addresses = null!;
    private int[] _slotCounts = null!;
    private Hash256[] _storageRoots = null!;
    private Hash256 _stateRoot = null!;

    [SetUp]
    public void SetUp()
    {
        _db = new SnapshotableMemColumnsDb<FlatDbColumns>();
        BasePersistence.SetSlotEncoding(_db.GetColumnDb(FlatDbColumns.Metadata), BasePersistence.SlotEncodingRaw);
        _persistence = new RocksDbPersistence(_db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: _seedLayout);
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    [Test]
    public void Verify_CleanState_Succeeds()
    {
        SeedState(AccountCount, index => index is 0 or 1 ? LargeSlotCount : SlotCounts[index % SlotCounts.Length]);

        (bool isOk, FlatTrieVerifier.VerificationStats stats, TestLogger logger) = VerifyStreaming();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.True);
            Assert.That(stats, Is.EqualTo(new FlatTrieVerifier.VerificationStats(
                AccountCount: AccountCount, SlotCount: _slotCounts.Sum(), MismatchedAccount: 0, MismatchedSlot: 0,
                MissingInFlat: 0, MissingInTrie: 0, HashMismatches: 0, MissingTrieNodes: 0)));
            Assert.That(logger.GetSnapshot(), Has.Some.Contains("account ranges"), "the tries were rebuilt from flat");
            Assert.That(logger.GetSnapshot(), Has.Some.Contains("walked 0 storage tries"));
            Assert.That(logger.GetSnapshot(), Has.None.Contains("differs from the stored one"));
        }
    }

    [Test]
    public void Verify_EmptyState_Succeeds()
    {
        SeedState(0, _ => 0);

        (bool isOk, FlatTrieVerifier.VerificationStats stats, _) = VerifyStreaming();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.True);
            Assert.That(stats, Is.EqualTo(default(FlatTrieVerifier.VerificationStats)));
        }
    }

    [Test]
    public void Verify_TooManyStorageDisagreements_FallsBackWithoutReportingAStateRootMismatch()
    {
        SeedState(1025, static _ => 0);
        foreach (Address address in _addresses) WriteFlatSlot(address, 0, [1]);

        (bool isOk, FlatTrieVerifier.VerificationStats stats, TestLogger logger) = VerifyStreaming();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(stats.MissingInTrie, Is.EqualTo(_addresses.Length));
            Assert.That(logger.GetSnapshot(), Has.Some.Contains("Too many pending storage checks"));
            Assert.That(logger.GetSnapshot(), Has.None.Contains("differs from the stored one"));
        }
    }

    [Test]
    public void Verify_SingleAccountWithOneSlot_Succeeds()
    {
        SeedState(1, _ => 1);

        (bool isOk, FlatTrieVerifier.VerificationStats stats, _) = VerifyStreaming();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.True);
            Assert.That(stats.AccountCount, Is.EqualTo(1));
            Assert.That(stats.SlotCount, Is.EqualTo(1));
        }
    }

    /// <summary>A storage corruption: the account's storage is co-iterated alone, so every counter equals the walk's.</summary>
    [TestCase(Corruption.StorageVersionChanged)]
    [TestCase(Corruption.FlatSlotChanged)]
    [TestCase(Corruption.FlatSlotAdded)]
    [TestCase(Corruption.FlatSlotRemoved)]
    [TestCase(Corruption.StorageNodeChanged)]
    [TestCase(Corruption.StorageNodeMissing)]
    [TestCase(Corruption.LargeStorageNodeChanged)]
    [TestCase(Corruption.LargeStorageNodeMissing)]
    [TestCase(Corruption.LargeFlatSlotAddedAtLastKey)]
    public void Verify_CorruptedStorage_CountsAsTheTrieWalk(Corruption corruption)
    {
        SeedState(AccountCount, index => index == 0 ? LargeSlotCount : SlotCounts[index % SlotCounts.Length]);
        Corrupt(corruption);

        (bool isOk, FlatTrieVerifier.VerificationStats stats, _) = VerifyStreaming();
        (bool walkIsOk, FlatTrieVerifier.VerificationStats walkStats) = VerifyByTrieWalk();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(walkIsOk, Is.False);
            Assert.That(stats, Is.EqualTo(walkStats));
            AssertExpectedCounter(corruption, stats);
        }
    }

    /// <summary>
    /// A stale account must not cause storage diagnostics against a root supplied only by flat.
    /// </summary>
    [TestCase(Corruption.FlatStorageRootChanged)]
    [TestCase(Corruption.FlatAccountChanged)]
    [TestCase(Corruption.FlatAccountRemoved)]
    [TestCase(Corruption.TruncatedExtraAccount)]
    [TestCase(Corruption.MalformedSlotExtraAccount)]
    [TestCase(Corruption.LastKeyExtraAccount)]
    [TestCase(Corruption.LastKeyEmptyRow)]
    [TestCase(Corruption.LastKeyLongRow)]
    [TestCase(Corruption.StateNodeChanged)]
    [TestCase(Corruption.StateNodeMissing)]
    public void Verify_CorruptedStateTrie_CountsAccountsAsTheTrieWalk(Corruption corruption)
    {
        SeedState(AccountCount, index => index == 0 ? LargeSlotCount : SlotCounts[index % SlotCounts.Length]);
        Corrupt(corruption);

        (bool isOk, FlatTrieVerifier.VerificationStats stats, TestLogger logger) = VerifyStreaming();
        (bool walkIsOk, FlatTrieVerifier.VerificationStats walkStats) = VerifyByTrieWalk();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(walkIsOk, Is.False);
            Assert.That(stats, Is.EqualTo(walkStats));
            Assert.That(logger.GetSnapshot(), Has.Some.Contains("differs from the stored one"));
            Assert.That(logger.GetSnapshot(), Has.None.Contains("Code verification failed"));
            AssertExpectedCounter(corruption, stats);
        }
    }

    [Test]
    public void Verify_Stored_leaf_after_an_elided_leaf_is_still_checked()
    {
        Assume.That(_layout.ElideStorageLeaves, Is.True);
        SeedState(1, _ => 40);
        // Keep the first leaf absent, then put stale values at later leaf paths in this same storage trie.
        for (int slot = 0; slot < 40; slot++)
        {
            TreePath key = new(SlotKey((UInt256)slot), 64);
            for (int depth = 1; depth <= 15; depth++)
            {
                TreePath path = key.Truncate(depth);
                if (SlotsUnder(path, 40) != 1) continue;
                if (path.Path.Bytes[0] >= 0x80) WriteStorageNode(_addresses[0], path, FlatTestHelpers.LeafRlp(0x80));
                break;
            }
        }

        AssertStreamingFails();
    }

    /// <summary>
    /// After the reader rebuilt the elided buckets of a storage, a stale node stored at the path of another bucket is still
    /// read and compared, and fails the verification.
    /// </summary>
    [Test]
    public void Verify_Stored_node_at_an_elided_bucket_path_is_still_checked()
    {
        Assume.That(_layout.StorageTrieBucketSize, Is.GreaterThan(1));
        SeedState(1, _ => 300);
        TreePath stale = default;
        bool found = false;
        for (int slot = 0; slot < 300 && !found; slot++)
        {
            TreePath key = new(SlotKey((UInt256)slot), 64);
            for (int depth = 1; depth <= 15; depth++)
            {
                TreePath path = key.Truncate(depth);
                int slots = SlotsUnder(path, 300);
                if (slots > _layout.StorageTrieBucketSize) continue;
                // A bucket of more than one slot whose path sorts late, so the reader has rebuilt others first.
                if (slots >= 2 && path.Path.Bytes[0] >= 0x80)
                {
                    stale = path;
                    found = true;
                }

                break;
            }
        }

        Assume.That(found, "a bucket of two or more slots");
        WriteStorageNode(_addresses[0], stale, FlatTestHelpers.BranchRlp([FlatTestHelpers.LeafRlp(1), FlatTestHelpers.LeafRlp(2)]));
        AssertStreamingFails();
    }

    /// <summary>
    /// Blocks grow a storage past the bucket size and shrink it back, each persisted on its own; the state verifies after each
    /// persist, with the bucket nodes a block leaves out rebuilt and the ones it stores read as they are.
    /// </summary>
    [Test]
    public void Verify_after_blocks_grow_and_shrink_a_storage_across_persists()
    {
        SeedState(4, index => index == 0 ? 10 : 3);
        ulong block = 0;
        foreach (int slots in (int[])[60, 10, 2, 40, 17, 16])
        {
            System.Collections.Generic.List<(TreePath Path, byte[] Rlp)> storageNodes = ApplyBlock(++block, 0, slots);
            int wronglyStored = storageTrieBucketSize > 1 ? storageNodes.Count(n => IsStored(0, n.Path) != SlotsUnder(n.Path, slots) > storageTrieBucketSize) : 0;
            (bool isOk, FlatTrieVerifier.VerificationStats stats, _) = VerifyStreaming();
            (bool walkIsOk, _) = VerifyByTrieWalk();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(isOk, Is.True, $"streaming after the block to {slots} slots");
                Assert.That(walkIsOk, Is.True, $"walk after the block to {slots} slots");
                Assert.That(stats.SlotCount, Is.EqualTo(slots + 3 * 3));
                Assert.That(wronglyStored, Is.Zero, $"nodes stored as buckets or left out as not, after the block to {slots} slots");
            }
        }
    }

    /// <summary>Persists one block that sets the storage of account <paramref name="index"/> to its first <paramref name="slots"/> slots.</summary>
    /// <remarks>The block writes every node of the new storage and state tries, as a persisted snapshot writes the ones it changed and more.</remarks>
    /// <returns>The storage nodes of the account, as the block writes them.</returns>
    private System.Collections.Generic.List<(TreePath Path, byte[] Rlp)> ApplyBlock(ulong block, int index, int slots)
    {
        RawTrieStore store = new(new TestMemDb());
        StateTree stateTree = new(store.GetTrieStore(null), LimboLogs.Instance);
        Hash256 addressHash = Keccak.Compute(_addresses[index].Bytes);
        Account[] accounts = new Account[_addresses.Length];
        for (int account = 0; account < _addresses.Length; account++)
        {
            int count = account == index ? slots : _slotCounts[account];
            StorageTree storageTree = new(store.GetTrieStore(Keccak.Compute(_addresses[account].Bytes)), LimboLogs.Instance);
            for (int slot = 0; slot < count; slot++) storageTree.Set((UInt256)slot, SlotValue(account, slot).ToBigEndian().WithoutLeadingZeros());
            storageTree.Commit();
            accounts[account] = new Account((ulong)account, (UInt256)(account + 1), storageTree.RootHash, Keccak.OfAnEmptyString);
            stateTree.Set(_addresses[account], accounts[account]);
        }

        stateTree.Commit();
        NodeCollector collector = new(addressHash);
        new PatriciaTree(store.GetTrieStore(null), LimboLogs.Instance).Accept(collector, stateTree.RootHash, new VisitingOptions { MaxDegreeOfParallelism = 1 });

        StateId from;
        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader()) from = reader.CurrentState;
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(from, new StateId(block, stateTree.RootHash), WriteFlags.None))
        {
            for (int slot = Math.Min(slots, _slotCounts[index]); slot < Math.Max(slots, _slotCounts[index]); slot++)
                batch.SetStorage(_addresses[index], (UInt256)slot, slot < slots ? SlotValue(index, slot) : null);
            batch.SetAccount(_addresses[index], accounts[index]);
            foreach ((TreePath path, byte[] rlp) in collector.StateNodes) batch.SetStateTrieNode(path, rlp);
            // Each with the slot code a commit that counted every node gives it: the slot count plus one.
            foreach ((TreePath path, byte[] rlp) in collector.StorageNodes) batch.SetStorageTrieNode(addressHash, path, rlp, (byte)(SlotsUnder(path, slots) + 1));
        }

        _slotCounts[index] = slots;
        _storageRoots[index] = accounts[index].StorageRoot;
        _stateRoot = stateTree.RootHash;
        return collector.StorageNodes;
    }

    private bool IsStored(int index, in TreePath path)
    {
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        return ((IStoredTrieNodeReader)reader).CopyStoredStorageNode(ValueKeccak.Compute(_addresses[index].Bytes), path, new byte[StoredNodeLength])
            != IStoredTrieNodeReader.NotStored;
    }

    private const int StoredNodeLength = 1024;

    private sealed class NodeCollector(Hash256 storageOf) : ITreeVisitor<TreePathContextWithStorage>
    {
        public System.Collections.Generic.List<(TreePath Path, byte[] Rlp)> StateNodes { get; } = [];
        public System.Collections.Generic.List<(TreePath Path, byte[] Rlp)> StorageNodes { get; } = [];
        public bool IsFullDbScan => true;
        public bool ShouldVisit(in TreePathContextWithStorage nodeContext, in ValueHash256 nextNode) => true;
        public void VisitTree(in TreePathContextWithStorage nodeContext, in ValueHash256 rootHash) { }
        public void VisitMissingNode(in TreePathContextWithStorage nodeContext, in ValueHash256 nodeHash) =>
            throw new InvalidOperationException($"Missing node {nodeHash} at {nodeContext.Path}");
        public void VisitBranch(in TreePathContextWithStorage nodeContext, TrieNode node) => Add(nodeContext, node);
        public void VisitExtension(in TreePathContextWithStorage nodeContext, TrieNode node) => Add(nodeContext, node);
        public void VisitLeaf(in TreePathContextWithStorage nodeContext, TrieNode node) => Add(nodeContext, node);
        public void VisitAccount(in TreePathContextWithStorage nodeContext, TrieNode node, in AccountStruct account) { }

        private void Add(in TreePathContextWithStorage nodeContext, TrieNode node)
        {
            if (node.FullRlp.Length < Hash256.Size && nodeContext.Path.Length != 0) return;
            if (nodeContext.Storage is null) StateNodes.Add((nodeContext.Path, node.FullRlp.ToArray()!));
            else if (nodeContext.Storage == storageOf) StorageNodes.Add((nodeContext.Path, node.FullRlp.ToArray()!));
        }
    }

    /// <summary>A stub stored in place of a state leaf on a layout that stores state leaves is not rebuilt by the reader.</summary>
    [Test]
    public void Verify_StateLeafStubOnALayoutWithoutStubs_Fails()
    {
        Assume.That(_layout.ElideStateLeaves, Is.False, "the layout rebuilds state leaves from stubs");
        SeedState(AccountCount, index => SlotCounts[index % SlotCounts.Length]);

        (TreePath path, byte[] leaf) = FirstStoredStateNode(static rlp => LeafRlp.IsLeaf(rlp));
        byte[] stub = new byte[StateLeafElision.StubLength];
        StateLeafElision.WriteStub(path, leaf, stub);
        WriteStateNode(path, stub);

        AssertStreamingFails();
    }

    /// <summary>A stub's key bytes are checked through the hash of the leaf's parent, though the stub has no hash of its own.</summary>
    [Test]
    public void Verify_CorruptedStateLeafStub_Fails()
    {
        Assume.That(_layout.ElideStateLeaves, Is.True, "the layout stores state leaves");
        SeedState(AccountCount, index => SlotCounts[index % SlotCounts.Length]);

        (TreePath path, byte[] stub) = FirstStoredStateNode(static rlp => StateLeafElision.IsStub(rlp));
        stub[^1] ^= 0xFF;
        WriteStateNode(path, stub);

        AssertStreamingFails();
    }

    private (TreePath Path, byte[] Rlp) FirstStoredStateNode(Func<byte[], bool> match)
    {
        IDb column = _db.GetColumnDb(FlatDbColumns.StateTopNodes);
        return Enumerable.Range(0, 256)
            .Select(i => TreePath.Empty.Append(i >> 4).Append(i & 0xF))
            .Select(path => (path, rlp: column.Get(StateNodeKey(path))))
            .Where(node => node.rlp is not null && match(node.rlp))
            .Select(node => (node.path, node.rlp!))
            .First();
    }

    private void AssertStreamingFails()
    {
        (bool isOk, FlatTrieVerifier.VerificationStats stats, _) = VerifyStreaming();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(stats.HashMismatches + stats.MissingTrieNodes, Is.GreaterThan(0));
        }
    }

    [Test]
    public void Verify_RetryAfterACorruptedRun_CountsFromZero()
    {
        SeedState(AccountCount, index => SlotCounts[index % SlotCounts.Length]);
        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, LimboLogs.Instance, System.IO.Path.GetTempPath());
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(_stateRoot).TestObject;

        Address address = _addresses[7];
        byte[] original = ReadFlatSlot(address, 0);
        WriteFlatSlot(address, 0, [0xEE]);
        Assert.That(verifier.VerifySyncedState(pivot, CancellationToken.None), Is.False);

        WriteFlatSlot(address, 0, original);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.VerifySyncedState(pivot, CancellationToken.None), Is.True);
            Assert.That(verifier.Stats.SlotCount, Is.EqualTo(_slotCounts.Sum()));
        }
    }

    public enum Corruption
    {
        StorageVersionChanged,
        FlatSlotChanged,
        FlatSlotAdded,
        FlatSlotRemoved,
        StorageNodeChanged,
        StorageNodeMissing,
        LargeStorageNodeChanged,
        LargeStorageNodeMissing,
        LargeFlatSlotAddedAtLastKey,
        FlatStorageRootChanged,
        FlatAccountChanged,
        FlatAccountRemoved,
        TruncatedExtraAccount,
        MalformedSlotExtraAccount,
        LastKeyExtraAccount,
        LastKeyEmptyRow,
        LastKeyLongRow,
        StateNodeChanged,
        StateNodeMissing,
    }

    private void Corrupt(Corruption corruption)
    {
        // The 300-slot account: its root's children hold about 19 slots each, so they are stored in every layout.
        Address smallAddress = _addresses[Array.IndexOf(_slotCounts, 300)];
        Address largeAddress = _addresses[0];
        switch (corruption)
        {
            case Corruption.StorageVersionChanged:
                using (IPersistence.IPersistenceReader reader = _persistence.CreateReader(ReaderFlags.Sync))
                using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
                {
                    WriteStorage(reader, batch, 7, changeSlot: true);
                }
                break;
            case Corruption.FlatSlotChanged:
                WriteFlatSlot(_addresses[7], 3, [0xEE]);
                break;
            case Corruption.FlatSlotAdded:
                WriteFlatSlot(_addresses[7], 1_000_000, [0xAB]);
                break;
            case Corruption.FlatSlotRemoved:
                WriteFlatSlot(_addresses[7], 3, null);
                break;
            case Corruption.StorageNodeChanged:
                CopyStorageNode(smallAddress, StoredChild(smallAddress, 1), StoredChild(smallAddress, 0));
                break;
            case Corruption.StorageNodeMissing:
                WriteStorageNode(smallAddress, StoredChild(smallAddress, 0), null);
                break;
            case Corruption.LargeStorageNodeChanged:
                CopyStorageNode(largeAddress, StoredChild(largeAddress, 1), StoredChild(largeAddress, 0));
                break;
            case Corruption.LargeStorageNodeMissing:
                WriteStorageNode(largeAddress, StoredChild(largeAddress, 0), null);
                break;
            case Corruption.LargeFlatSlotAddedAtLastKey:
                WriteFlatSlot(largeAddress, ValueKeccak.MaxValue, [0xAB]);
                break;
            case Corruption.FlatStorageRootChanged:
                WriteFlatAccount(_addresses[0], new Account(999, 999, Keccak.Compute("stale"), Keccak.OfAnEmptyString));
                break;
            case Corruption.FlatAccountChanged:
                WriteFlatAccount(_addresses[5], new Account(999, 999, _storageRoots[5], TestItem.KeccakA));
                break;
            case Corruption.TruncatedExtraAccount:
                _db.GetColumnDb(FlatDbColumns.Account).PutSpan(TestItem.AddressA.ToAccountPath.Bytes[..20], [0xc4, 0x80]);
                break;
            case Corruption.MalformedSlotExtraAccount:
                WriteFlatAccount(TestItem.AddressA, new Account(1, 1, Keccak.Compute("extra"), Keccak.OfAnEmptyString));
                WriteFlatSlot(TestItem.AddressA, 0, Enumerable.Repeat((byte)0xEE, 200).ToArray());
                break;
            case Corruption.LastKeyExtraAccount:
                WriteLastFlatAccountKey(AccountDecoder.Slim.Encode(new Account(1, 1)));
                break;
            case Corruption.LastKeyEmptyRow:
                WriteLastFlatAccountKey([]);
                break;
            case Corruption.LastKeyLongRow:
                WriteLastFlatAccountKey(Enumerable.Repeat((byte)0xEE, 257).ToArray());
                break;
            case Corruption.FlatAccountRemoved:
                WriteFlatAccount(_addresses[5], null);
                break;
            case Corruption.StateNodeChanged:
                CopyStateNode(StoredStateChild(1), StoredStateChild(0));
                break;
            case Corruption.StateNodeMissing:
                WriteStateNode(StoredStateChild(0), null);
                break;
        }
    }

    /// <summary>Checks the counter that names each corruption.</summary>
    /// <remarks>
    /// Where a layout rebuilds the corrupted leaf from flat, the walk sees a node that does not hash to its parent's
    /// reference instead of a value that differs, so a value check applies only to a layout that stores the leaf.
    /// </remarks>
    private void AssertExpectedCounter(Corruption corruption, FlatTrieVerifier.VerificationStats stats)
    {
        switch (corruption)
        {
            case Corruption.FlatSlotChanged when !_layout.ElideStorageLeaves:
                Assert.That(stats.MismatchedSlot, Is.EqualTo(1));
                break;
            case Corruption.FlatSlotAdded or Corruption.TruncatedExtraAccount or Corruption.MalformedSlotExtraAccount or Corruption.LastKeyExtraAccount
                or Corruption.LastKeyEmptyRow or Corruption.LastKeyLongRow or Corruption.LargeFlatSlotAddedAtLastKey:
                Assert.That(stats.MissingInTrie, Is.GreaterThanOrEqualTo(1));
                break;
            case Corruption.FlatSlotRemoved when !_layout.ElideStorageLeaves:
                Assert.That(stats.MissingInFlat, Is.EqualTo(1));
                break;
            case Corruption.StorageVersionChanged or Corruption.StorageNodeChanged or Corruption.LargeStorageNodeChanged or Corruption.StateNodeChanged:
                Assert.That(stats.HashMismatches, Is.GreaterThan(0));
                break;
            case Corruption.StorageNodeMissing or Corruption.LargeStorageNodeMissing or Corruption.StateNodeMissing:
                Assert.That(stats.MissingTrieNodes, Is.GreaterThan(0));
                break;
            case Corruption.FlatStorageRootChanged or Corruption.FlatAccountChanged when !_layout.ElideStateLeaves:
                Assert.That(stats.MismatchedAccount, Is.EqualTo(1));
                break;
            case Corruption.FlatAccountRemoved when !_layout.ElideStateLeaves:
                Assert.That(stats.MissingInFlat, Is.EqualTo(1));
                break;
        }
    }

    private (bool IsOk, FlatTrieVerifier.VerificationStats Stats, TestLogger Logger) VerifyStreaming()
    {
        TestLogger logger = new() { IsDebug = false, IsTrace = false };
        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, new OneLoggerLogManager(new ILogger(logger)), System.IO.Path.GetTempPath());
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(_stateRoot).TestObject;
        bool isOk = verifier.VerifySyncedState(pivot, CancellationToken.None);
        return (isOk, verifier.Stats, logger);
    }

    /// <summary>Verifies the same database by walking the trie node by node, through the same readers.</summary>
    private (bool IsOk, FlatTrieVerifier.VerificationStats Stats) VerifyByTrieWalk()
    {
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader(ReaderFlags.Sync);
        using IPersistence.IPersistenceReader trieReader = _persistence.CreateReader(ReaderFlags.Sync | ReaderFlags.FullScan);
        FlatTrieVerifier verifier = new(LimboLogs.Instance);
        bool isOk = verifier.Verify(reader, new ReaderTrieStore(trieReader, null), _stateRoot, CancellationToken.None);
        return (isOk, verifier.Stats);
    }

    [Test]
    public void Verify_MissingCode_ReportsFailureOnceAfterVerifyingState()
    {
        SeedState(1, static _ => 0, TestItem.KeccakA);

        (bool isOk, _, TestLogger logger) = VerifyStreaming();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(logger.GetSnapshot().Count(line => line.Contains("Code verification failed")), Is.EqualTo(1));
        }
    }

    private void SeedState(int accounts, Func<int, int> slotCount, Hash256? codeHash = null)
    {
        _addresses = new Address[accounts];
        _slotCounts = new int[accounts];
        _storageRoots = new Hash256[accounts];
        using (IPersistence.IPersistenceReader syncReader = _persistence.CreateReader(ReaderFlags.Sync))
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            StateTree stateTree = new(new PersistenceTrieStoreAdapter(syncReader, batch, enableDoubleWriteCheck: false), LimboLogs.Instance);
            for (int index = 0; index < accounts; index++)
            {
                Address address = new(Keccak.Compute(index.ToString()).Bytes[..Address.Size]);
                _addresses[index] = address;
                _slotCounts[index] = slotCount(index);

                _storageRoots[index] = WriteStorage(syncReader, batch, index);
                Account account = new((ulong)index, (UInt256)(index + 1), _storageRoots[index], codeHash ?? Keccak.OfAnEmptyString);
                stateTree.Set(address, account);
                batch.SetAccount(address, account);
            }

            stateTree.Commit();
            _stateRoot = stateTree.RootHash;
        }

        // Seeded with every node stored, then converted, as a DB synced in the full layout is.
        if (_layout != _seedLayout) new FlatTrieLayoutConverter(_db, LimboLogs.Instance).Convert(_seedLayout, _layout);
        _persistence = new RocksDbPersistence(_db, LimboLogs.Instance, NullTrieNodeLog.Instance, trieLayout: _layout);
    }

    private Hash256 WriteStorage(IPersistence.IPersistenceReader reader, IPersistence.IWriteBatch batch, int index, bool changeSlot = false)
    {
        Address address = _addresses[index];
        StorageTree tree = new(new PersistenceStorageTrieStoreAdapter(reader, batch, Keccak.Compute(address.Bytes), enableDoubleWriteCheck: false), LimboLogs.Instance);
        for (int slot = 0; slot < _slotCounts[index]; slot++)
        {
            UInt256 value = changeSlot && slot == 3 ? (UInt256)0xEE : SlotValue(index, slot);
            tree.Set((UInt256)slot, value.ToBigEndian().WithoutLeadingZeros());
            batch.SetStorage(address, (UInt256)slot, value);
        }

        tree.Commit();
        return tree.RootHash;
    }

    private static UInt256 SlotValue(int account, int slot) => (UInt256)(account * 100_000 + slot + 1);

    private static ValueHash256 SlotKey(UInt256 slot)
    {
        ValueHash256 key = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(slot, ref key);
        return key;
    }

    private byte[] StorageKey(Address address, in ValueHash256 slotKey)
    {
        ValueHash256 addressHash = ValueKeccak.Compute(address.Bytes);
        byte[] key = new byte[52];
        if (_layout.FullAddressStorageKeys)
        {
            addressHash.Bytes[..20].CopyTo(key);
            slotKey.Bytes.CopyTo(key.AsSpan(20));
            return key;
        }

        addressHash.Bytes[..4].CopyTo(key);
        slotKey.Bytes.CopyTo(key.AsSpan(4));
        addressHash.Bytes[4..20].CopyTo(key.AsSpan(36));
        return key;
    }

    private byte[] ReadFlatSlot(Address address, UInt256 slot) => _db.GetColumnDb(FlatDbColumns.Storage).Get(StorageKey(address, SlotKey(slot)))!;

    private void WriteFlatSlot(Address address, UInt256 slot, byte[]? value) => WriteFlatSlot(address, SlotKey(slot), value);

    private void WriteFlatSlot(Address address, in ValueHash256 slotKey, byte[]? value)
    {
        IDb storage = _db.GetColumnDb(FlatDbColumns.Storage);
        if (value is null) storage.Remove(StorageKey(address, slotKey));
        else storage.PutSpan(StorageKey(address, slotKey), value);
    }

    private void WriteLastFlatAccountKey(byte[] value) =>
        _db.GetColumnDb(FlatDbColumns.Account).PutSpan(Enumerable.Repeat((byte)0xFF, 20).ToArray(), value);

    private void WriteFlatAccount(Address address, Account? account)
    {
        IDb accounts = _db.GetColumnDb(FlatDbColumns.Account);
        byte[] key = ValueKeccak.Compute(address.Bytes).Bytes[..20].ToArray();
        if (account is null) accounts.Remove(key);
        else accounts.PutSpan(key, AccountDecoder.Slim.Encode(account));
    }

    /// <summary>
    /// A child of the storage root stored as a branch, so no layout rebuilds it from flat; <paramref name="skip"/> picks a
    /// later one.
    /// </summary>
    private TreePath StoredChild(Address address, int skip)
    {
        int slots = _slotCounts[Array.IndexOf(_addresses, address)];
        ValueHash256 addressHash = ValueKeccak.Compute(address.Bytes);
        IDb column = _db.GetColumnDb(FlatDbColumns.StorageNodes);
        return Enumerable.Range(0, 16).Select(i => TreePath.Empty.Append(i))
            .Where(path => SlotsUnder(path, slots) > 1
                && column.Get(StorageNodeKey(addressHash, path)) is { } rlp && !LeafRlp.IsLeaf(rlp))
            .Skip(skip).First();
    }

    private static int SlotsUnder(TreePath path, int slots) =>
        Enumerable.Range(0, slots).Count(slot => new TreePath(SlotKey((UInt256)slot), 64).Truncate(path.Length) == path);

    private TreePath StoredStateChild(int skip)
    {
        IDb column = _db.GetColumnDb(FlatDbColumns.StateTopNodes);
        return Enumerable.Range(0, 16).Select(i => TreePath.Empty.Append(i))
            .Where(path => column.Get(StateNodeKey(path)) is { } rlp && !LeafRlp.IsLeaf(rlp) && !StateLeafElision.IsStub(rlp))
            .Skip(skip).First();
    }

    private void CopyStorageNode(Address address, TreePath from, TreePath to)
    {
        ValueHash256 addressHash = ValueKeccak.Compute(address.Bytes);
        WriteStorageNode(addressHash, to, _db.GetColumnDb(FlatDbColumns.StorageNodes).Get(StorageNodeKey(addressHash, from)));
    }

    private void CopyStateNode(TreePath from, TreePath to) =>
        WriteStateNode(to, _db.GetColumnDb(FlatDbColumns.StateTopNodes).Get(StateNodeKey(from)));

    private void WriteStorageNode(Address address, TreePath path, byte[]? rlp) => WriteStorageNode(ValueKeccak.Compute(address.Bytes), path, rlp);

    private void WriteStorageNode(in ValueHash256 address, TreePath path, byte[]? rlp)
    {
        IDb column = _db.GetColumnDb(path.Length <= 15 ? FlatDbColumns.StorageNodes : FlatDbColumns.FallbackNodes);
        byte[] key = StorageNodeKey(address, path);
        if (rlp is null) column.Remove(key);
        else column.PutSpan(key, rlp);
    }

    private void WriteStateNode(TreePath path, byte[]? rlp)
    {
        IDb column = _db.GetColumnDb(path.Length switch
        {
            <= 5 => FlatDbColumns.StateTopNodes,
            <= 15 => FlatDbColumns.StateNodes,
            _ => FlatDbColumns.FallbackNodes,
        });
        byte[] key = StateNodeKey(path);
        if (rlp is null) column.Remove(key);
        else column.PutSpan(key, rlp);
    }

    /// <summary>The key of a storage trie node, laid out as <see cref="BaseTriePersistence"/> documents.</summary>
    internal static byte[] StorageNodeKey(in ValueHash256 address, TreePath path)
    {
        if (path.Length <= 15) return BaseTriePersistence.EncodeShortenedStorageNodeKey(new byte[28], address, path).ToArray();

        byte[] key = new byte[54];
        key[0] = 1;
        address.Bytes[..4].CopyTo(key.AsSpan(1));
        path.Path.Bytes.CopyTo(key.AsSpan(5));
        key[37] = (byte)path.Length;
        address.Bytes[4..20].CopyTo(key.AsSpan(38));
        return key;
    }

    /// <summary>The key of a state trie node, laid out as <see cref="BaseTriePersistence"/> documents.</summary>
    internal static byte[] StateNodeKey(TreePath path)
    {
        byte[] key;
        switch (path.Length)
        {
            case <= 5:
                key = new byte[3];
                path.EncodeWith3Byte(key);
                return key;
            case <= 15:
                key = new byte[8];
                path.EncodeWith8Byte(key);
                return key;
            default:
                key = new byte[34];
                path.Path.Bytes.CopyTo(key.AsSpan(1));
                key[33] = (byte)path.Length;
                return key;
        }
    }

    /// <summary>Read-only trie store over the trie nodes of a persistence reader, as sync verification reads them.</summary>
    internal sealed class ReaderTrieStore(IPersistence.IPersistenceReader reader, Hash256? address) : AbstractMinimalTrieStore
    {
        public override TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => new(NodeType.Unknown, hash);

        public override byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None)
        {
            byte[]? rlp = null;
            _ = address is null
                ? reader.TryLoadStateRlp(path, hash.ValueHash256, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp))
                : reader.TryLoadStorageRlp(address.ValueHash256, path, hash.ValueHash256, flags, static (value, result) => result[0] = value.ToArray(), new Span<byte[]?>(ref rlp));
            return rlp;
        }

        public override ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) => throw new NotSupportedException();

        public override ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? storageAddress) =>
            storageAddress is null ? this : new ReaderTrieStore(reader, storageAddress);
    }
}
