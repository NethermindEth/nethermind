// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Init.Modules;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync;
using Nethermind.Synchronization.FastSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Sync;

/// <summary>
/// The store over each flat layout, through the persistence <see cref="FlatWorldStateModule"/> builds over it: the reader
/// cache, and the carry-forward cache when enabled.
/// </summary>
[TestFixtureSource(nameof(Configurations))]
public class FlatTreeSyncStoreTests(FlatLayout layout, bool carryForwardCache)
{
    private SnapshotableMemColumnsDb<FlatDbColumns> _columnsDb = null!;
    private FlatTestContainer _persistenceContainer = null!;
    private IPersistence _persistence = null!;

    public static IEnumerable<TestFixtureData> Configurations()
    {
        foreach (FlatLayout layout in (FlatLayout[])[FlatLayout.Flat, FlatLayout.FlatInTrie])
        {
            foreach (bool carryForwardCache in (bool[])[false, true])
            {
                yield return new TestFixtureData(layout, carryForwardCache).SetArgDisplayNames(layout.ToString(), carryForwardCache ? "carry-forward cache" : "no carry-forward cache");
            }
        }
    }

    [SetUp]
    public void SetUp()
    {
        _columnsDb = new SnapshotableMemColumnsDb<FlatDbColumns>();
        _persistenceContainer = new FlatTestContainer(new FlatDbConfig { Layout = layout, EnableCarryForwardCache = carryForwardCache, ElideTrieLeaves = false }, loadPersistedTier: false, configure: builder => builder
            .AddSingleton<IColumnsDb<FlatDbColumns>>(_columnsDb)
            .AddSingleton<ITrieNodeLog>(NullTrieNodeLog.Instance)
            .AddSingleton<IPersistenceManager>(Substitute.For<IPersistenceManager>()));
        _persistence = _persistenceContainer.Resolve<IPersistence>();
    }

    [TearDown]
    public void TearDown()
    {
        _persistenceContainer.Dispose();
        _columnsDb.Dispose();
    }

    private static FlatTestContainer CreateContainer(IPersistence persistence, IHistoryPivotSeeder? seeder = null) =>
        new(loadPersistedTier: false, configure: builder =>
        {
            builder
                .AddSingleton<IPersistence>(persistence)
                .AddSingleton<IPersistenceManager>(Substitute.For<IPersistenceManager>());
            if (seeder is not null) builder.AddSingleton<IHistoryPivotSeeder>(seeder);
        });

    /// <summary>Writes the slots as healing does, through a sync batch of the persistence under test.</summary>
    private void WriteSlots(params (Address Address, UInt256 Slot, byte[] Value)[] slots)
    {
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        foreach ((Address address, UInt256 slot, byte[] value) in slots) batch.SetStorage(address, slot, new UInt256(value, isBigEndian: true));
    }

    /// <summary>Writes the slots of hashed owners and slot paths as healing does, as the RLP of the value without leading zeros.</summary>
    private void WriteHashedSlots(params (ValueHash256 Owner, ValueHash256 Slot, byte[] Value)[] slots)
    {
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        foreach ((ValueHash256 owner, ValueHash256 slot, byte[] value) in slots) batch.SetStorageRawEncoded(owner, slot, Rlp.Encode(value));
    }

    private static ValueHash256 SlotPath(in UInt256 slot)
    {
        Span<byte> slotBytes = stackalloc byte[32];
        slot.ToBigEndian(slotBytes);
        return ValueKeccak.Compute(slotBytes);
    }

    private static UInt256 SlotWithFirstNibble(int nibble)
    {
        UInt256 slot = 0;
        while (SlotPath(slot).Bytes[0] >> 4 != nibble) slot++;
        return slot;
    }

    /// <summary>Whether a new reader of the persistence under test finds the slot.</summary>
    private bool HasSlot(Address address, in UInt256 slot) => HasSlot(ValueKeccak.Compute(address.Bytes), SlotPath(slot));

    /// <inheritdoc cref="HasSlot(Address, in UInt256)"/>
    private bool HasSlot(in ValueHash256 owner, in ValueHash256 slot)
    {
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        UInt256 value = default;
        return reader.TryGetStorageRaw(owner, slot, ref value);
    }

    [Test]
    public void NodeExists_reports_only_present_mismatched_nodes()
    {
        using FlatTestContainer container = CreateContainer(_persistence);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        (TreePath path, byte[] data) = LeafAt(TestItem.KeccakA, depth: 2, Rlp.Encode(new Account(1, 1)));
        ValueHash256 hash = ValueKeccak.Compute(data);
        ValueHash256 staleHash = ValueKeccak.Compute([0xc0]);

        bool exists = store.NodeExists(null, path, hash, out bool mayHaveMismatchedNode);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.False);
            Assert.That(mayHaveMismatchedNode, Is.False);
        }

        store.SaveNode(null, path, hash, data);

        exists = store.NodeExists(null, path, hash, out mayHaveMismatchedNode);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.True);
            Assert.That(mayHaveMismatchedNode, Is.False);
        }

        exists = store.NodeExists(null, path, staleHash, out mayHaveMismatchedNode);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.False);
            Assert.That(mayHaveMismatchedNode, Is.True);
        }
    }

    [Test]
    public void NodeExistsOrRemoveMismatchedNode_rechecks_and_removes_only_a_persistent_mismatch()
    {
        (TreePath path, byte[] data) = LeafAt(TestItem.KeccakA, depth: 2, Rlp.Encode(new Account(1, 1)));
        ValueHash256 hash = ValueKeccak.Compute(data);
        ValueHash256 staleHash = ValueKeccak.Compute([0xc0]);
        using (FlatTestContainer container = CreateContainer(_persistence))
        {
            container.Resolve<FlatTreeSyncStore>().SaveNode(null, path, hash, data);
        }

        FakeWriteBatch batch = new();
        BatchRecordingPersistence recordingPersistence = new(_persistence, batch);
        using FlatTestContainer recording = CreateContainer(recordingPersistence);
        FlatTreeSyncStore store = recording.Resolve<FlatTreeSyncStore>();

        bool matchingNodeExists = store.NodeExistsOrRemoveMismatchedNode(null, path, hash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(matchingNodeExists, Is.True);
            Assert.That(recordingPersistence.ReaderCount, Is.EqualTo(1));
            Assert.That(recordingPersistence.WriteBatchCount, Is.Zero);
            Assert.That(batch.SetStateTrieNodeCalls, Is.Empty, "a matching node must not open a write");
        }

        bool mismatchRemoved = store.NodeExistsOrRemoveMismatchedNode(null, path, staleHash);
        Assert.That(batch.SetStateTrieNodeCalls, Has.Count.EqualTo(1));
        (TreePath Path, byte[] Rlp) removal = batch.SetStateTrieNodeCalls.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mismatchRemoved, Is.False);
            Assert.That(recordingPersistence.ReaderCount, Is.EqualTo(2));
            Assert.That(recordingPersistence.WriteBatchCount, Is.EqualTo(1));
            Assert.That(removal.Path, Is.EqualTo(path));
            Assert.That(removal.Rlp, Is.Empty);
        }

        TreePath absentPath = path.Append(0);
        bool absentNode = store.NodeExistsOrRemoveMismatchedNode(null, absentPath, staleHash);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(absentNode, Is.False);
            Assert.That(recordingPersistence.ReaderCount, Is.EqualTo(3));
            Assert.That(recordingPersistence.WriteBatchCount, Is.EqualTo(1));
            Assert.That(batch.SetStateTrieNodeCalls, Has.Count.EqualTo(1), "an absent node must not be written");
        }
    }

    [Test]
    public void DefaultNodeExists_overload_is_conservative_for_legacy_stores()
    {
        LegacyTreeSyncStore legacy = new();
        ITreeSyncStore store = legacy;

        bool exists = store.NodeExists(null, TreePath.Empty, TestItem.KeccakA.ValueHash256, out bool mayHaveMismatchedNode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exists, Is.False);
            Assert.That(mayHaveMismatchedNode, Is.True);
        }

        bool removedMismatchedNode = store.NodeExistsOrRemoveMismatchedNode(null, TreePath.Empty, TestItem.KeccakA.ValueHash256);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(removedMismatchedNode, Is.False);
            Assert.That(legacy.RemoveMismatchedNodeCalls, Is.EqualTo(1));
        }
    }

    [Test]
    public void EnsureStorageEmpty_deletes_all_storage_entries()
    {
        Address address = TestItem.AddressA;
        UInt256[] slots = [0, 1, 42];
        WriteSlots((address, slots[0], [0x01, 0x15, 0xe8]), (address, slots[1], [0xab, 0xcd]), (address, slots[2], [0xff]), (TestItem.AddressB, slots[0], [0x01]));

        Assert.That(slots.Select(slot => HasSlot(address, slot)), Is.All.True, "Storage entries should exist before cleanup");

        using FlatTestContainer container = CreateContainer(_persistence);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        store.EnsureStorageEmpty(Keccak.Compute(address.Bytes));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots.Select(slot => HasSlot(address, slot)), Is.All.False, "Storage entries should be deleted after EnsureStorageEmpty");
            Assert.That(HasSlot(TestItem.AddressB, slots[0]), Is.True, "Storage of another account");
        }
    }

    /// <summary>
    /// A reader that read a slot before, through the caches of the persistence, does not keep the cleared slot for the
    /// readers after it: a new reader finds neither the slot nor the node, and a sync reader, which bypasses the caches,
    /// shows that the store itself no longer has them.
    /// </summary>
    /// <remarks>
    /// The carry-forward cache serves readers at the state it was last committed to, and a sync batch commits it to
    /// <see cref="StateId.Sync"/> while the persisted state stays where it was, so an empty batch at the persisted state
    /// brings ordinary readers back onto the cache before each read.
    /// </remarks>
    [Test]
    public void EnsureStorageEmpty_leaves_no_slot_for_a_reader_after_one_that_read_it()
    {
        Address address = TestItem.AddressA;
        Hash256 owner = Keccak.Compute(address.Bytes);
        UInt256 slot = 7;
        TreePath nodePath = TreePath.FromHexString("1");
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            batch.SetAccount(address, new Account(1, 1));
            batch.SetStorage(address, slot, 42);
            batch.SetStorageTrieNode(owner, nodePath, StorageNodeRlp);
        }

        CommitCacheAtPersistedState();
        using (IPersistence.IPersistenceReader primed = _persistence.CreateReader())
        {
            UInt256 value = default;
            Assert.That(primed.TryGetSlot(address, slot, ref value) ? value : (UInt256?)null, Is.EqualTo((UInt256)42), "the slot before cleanup");
        }

        using FlatTestContainer container = CreateContainer(_persistence);
        container.Resolve<FlatTreeSyncStore>().EnsureStorageEmpty(owner);

        CommitCacheAtPersistedState();
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using IPersistence.IPersistenceReader syncReader = _persistence.CreateReader(ReaderFlags.Sync);
        using (Assert.EnterMultipleScope())
        {
            UInt256 value = default;
            Assert.That(reader.TryGetSlot(address, slot, ref value), Is.False, "slot through a new reader");
            Assert.That(syncReader.TryGetStorageRaw(owner, SlotPath(slot), ref value), Is.False, "slot through a sync reader");
            Assert.That(reader.LoadStorageRlp(owner, nodePath, ReadFlags.None), Is.Null, "storage node through a new reader");
            Assert.That(syncReader.LoadStorageRlp(owner, nodePath, ReadFlags.None), Is.Null, "storage node through a sync reader");
            Assert.That(reader.GetAccount(address), Is.Not.Null, "the account");
        }

        void CommitCacheAtPersistedState()
        {
            using (_persistence.CreateWriteBatch(StateId.PreGenesis, StateId.PreGenesis))
            {
            }
        }
    }

    /// <summary>
    /// Storage is keyed by the first 20 bytes of the account path, split into a four-byte prefix and 16 bytes after the
    /// slot or node path, so the bounds take in every account whose first 20 bytes are within them, whatever its last 12.
    /// Six accounts share 19 bytes and differ in the 20th; the range covers the middle four, with bounds whose last bytes
    /// are past those of the account at the bound, and keeps one of them when <paramref name="keepInterior"/>.
    /// </summary>
    [Test]
    public void SelfDestructRange_deletes_the_storage_of_accounts_within_its_inclusive_20_byte_bounds([Values] bool keepInterior)
    {
        ValueHash256[] owners =
        [
            Owner(0x50, 0xaa), Owner(0x51, 0x00), Owner(0x52, 0x33), Owner(0x53, 0x11), Owner(0x54, 0xff), Owner(0x55, 0xbb),
            // Another four-byte prefix, past the one of the range.
            Owner(0x52, 0x33, fourthByte: 0x79),
        ];
        ValueHash256 from = Owner(0x51, 0xff);
        ValueHash256 to = Owner(0x54, 0x00);
        ValueHash256? kept = keepInterior ? Owner(0x53, 0x22) : null;
        bool[] deleted = [false, true, true, !keepInterior, true, false, false];
        ValueHash256[] slots = [ValueKeccak.Zero, ValueKeccak.MaxValue];
        // The second is past the paths the storage node column holds.
        TreePath[] nodePaths = [TreePath.FromHexString("1"), TreePath.FromHexString("1111111111111111")];
        TreePath stateNodePath = TreePath.FromHexString("12");
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            for (int i = 0; i < owners.Length; i++)
            {
                for (int j = 0; j < slots.Length; j++) batch.SetStorageRawEncoded(owners[i], slots[j], Rlp.Encode(SlotValue(i, j)));
                foreach (TreePath nodePath in nodePaths) batch.SetStorageTrieNode(owners[i], nodePath, NodeRlp(i));
            }

            batch.SetAccountRaw(owners[2], new AccountStruct(1, 1));
            batch.SetStateTrieNode(stateNodePath, StorageNodeRlp);
        }

        AssertStorage(static _ => true, "before the range is deleted");

        // The range is deleted over what its batch sees when it opens, so the rows are written by an earlier one.
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            batch.SelfDestructRange(from, to, kept);
        }

        AssertStorage(i => !deleted[i], "after the range is deleted");
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(reader.GetAccountRaw(owners[2]), Is.Not.Null, "account in the range");
            Assert.That(reader.LoadStateRlp(stateNodePath, ReadFlags.None), Is.EqualTo(StorageNodeRlp), "state node");
        }

        void AssertStorage(Func<int, bool> present, string when)
        {
            using IPersistence.IPersistenceReader storageReader = _persistence.CreateReader();
            using (Assert.EnterMultipleScope())
            {
                for (int i = 0; i < owners.Length; i++)
                {
                    for (int j = 0; j < slots.Length; j++)
                    {
                        UInt256 value = default;
                        Assert.That(storageReader.TryGetStorageRaw(owners[i], slots[j], ref value) ? value : (UInt256?)null,
                            present(i) ? Is.EqualTo(new UInt256(SlotValue(i, j), isBigEndian: true)) : Is.Null, $"{when}: slot {j} of account {i}");
                    }

                    foreach (TreePath nodePath in nodePaths)
                    {
                        Assert.That(storageReader.LoadStorageRlp(owners[i].ToCommitment(), nodePath, ReadFlags.None), present(i) ? Is.EqualTo(NodeRlp(i)) : Is.Null,
                            $"{when}: storage node {nodePath} of account {i}");
                    }
                }
            }
        }

        static ValueHash256 Owner(byte twentiethByte, byte lastBytes, byte fourthByte = 0x78)
        {
            byte[] path = new byte[32];
            Bytes.FromHexString("0x123456789a9a9a9a9a9a9a9a9a9a9a9a9a9a9a").CopyTo(path, 0);
            path[3] = fourthByte;
            path[19] = twentiethByte;
            path.AsSpan(20).Fill(lastBytes);
            return new ValueHash256(path);
        }

        static byte[] SlotValue(int owner, int slot) => [(byte)(0x50 + owner), (byte)(slot + 1)];

        static byte[] NodeRlp(int owner) => [0xc2, 0x80, (byte)(0x10 + owner)];
    }

    /// <summary>
    /// Healing finds a storage trie node stored at a path with the hash it expects saved with its subtree, so the nodes
    /// have to go with the slots, whether or not the root is among them, in both columns, and for that account only.
    /// </summary>
    [Test]
    public void EnsureStorageEmpty_deletes_the_storage_trie_nodes_of_that_account_only([Values] bool withRootNode)
    {
        // The second account shares the first four bytes of the cleared one, which storage keys start with.
        Hash256 cleared = new("0x1234567811111111111111111111111111111111111111111111111111111111");
        Hash256 samePrefix = new("0x1234567822222222222222222222222222222222222222222222222222222222");
        Hash256 other = TestItem.KeccakB;
        Hash256[] accounts = [cleared, samePrefix, other];
        ValueHash256 slot = TestItem.KeccakC;
        // The deepest of these is past the paths the storage node column holds.
        TreePath[] nodePaths = [TreePath.Empty, TreePath.FromHexString("1"), TreePath.FromHexString("f"), TreePath.FromHexString("fffffffffffffff"), TreePath.FromHexString("1111111111111111")];
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            foreach (Hash256 account in accounts)
            {
                foreach (TreePath nodePath in nodePaths)
                {
                    if (withRootNode || account != cleared || nodePath.Length > 0) batch.SetStorageTrieNode(account, nodePath, StorageNodeRlp);
                }
            }
        }

        WriteHashedSlots([.. accounts.Select(account => ((ValueHash256)account, slot, (byte[])[0x01, 0x02]))]);

        using FlatTestContainer container = CreateContainer(_persistence);
        container.Resolve<FlatTreeSyncStore>().EnsureStorageEmpty(cleared);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            foreach (Hash256 account in accounts)
            {
                bool kept = account != cleared;
                UInt256 value = default;
                Assert.That(reader.TryGetStorageRaw(account, slot, ref value), Is.EqualTo(kept), $"slot of {account}");
                foreach (TreePath nodePath in nodePaths)
                {
                    Assert.That(reader.LoadStorageRlp(account, nodePath, ReadFlags.None), kept ? Is.EqualTo(StorageNodeRlp) : Is.Null, $"storage node {nodePath} of {account}");
                }
            }
        }
    }

    private static readonly byte[] Leaf = Bytes.FromHexString("f838a120290decd9548b62a8d60345a988386fc84ba6bc95484008f6362f93160ef3e5639594654f75e491acf8c380d2a6906e67e2e56813665e");

    private static byte[] ExtensionWithKey123() => Bytes.FromHexString("e4821123a0" + new string('1', 64));

    private static byte[] BranchWithChildren(params int[] nibbles)
    {
        string items = string.Concat(Enumerable.Range(0, 17).Select(i => nibbles.Contains(i) ? "a0" + new string('1', 64) : "80"));
        int length = items.Length / 2;
        return Bytes.FromHexString((length < 56 ? $"{0xc0 + length:x2}" : $"f8{length:x2}") + items);
    }

    private void WriteStorageNodes(Hash256 address, params string[] paths) => WriteStorageNodes(address, Leaf, paths);

    private void WriteStorageNodes(Hash256 address, byte[] rlp, params string[] paths)
    {
        using IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync);
        foreach (string path in paths)
        {
            writeBatch.SetStorageTrieNode(address, TreePath.FromHexString(path), rlp);
        }
    }

    [Test]
    public void InvalidateNode_drops_the_stored_node_at_its_path_and_keeps_its_children()
    {
        Hash256 address = Keccak.Compute(TestItem.AddressA.Bytes);
        WriteStorageNodes(address, "", "0a");
        FlatTreeSyncStore store = NewStore(_persistence);
        ValueHash256 leafHash = ValueKeccak.Compute(Leaf);
        byte[] branch = BranchWithChildren(0, 1);

        Invalidate(store, address, "", branch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.NodeExists(address, TreePath.Empty, leafHash), Is.False);
            Assert.That(store.NodeExists(address, TreePath.FromHexString("0a"), leafHash), Is.True);
        }
    }

    [Test]
    public void InvalidateNode_keeps_the_stored_node_when_it_is_the_received_node()
    {
        Hash256 address = Keccak.Compute(TestItem.AddressA.Bytes);
        WriteStorageNodes(address, "");
        FlatTreeSyncStore store = NewStore(_persistence);
        ValueHash256 leafHash = ValueKeccak.Compute(Leaf);

        Invalidate(store, address, "", Leaf);

        Assert.That(store.NodeExists(address, TreePath.Empty, leafHash), Is.True);
    }

    [Test]
    public void SaveNode_after_InvalidateNode_deletes_only_below_children_the_replaced_node_had()
    {
        Address account = TestItem.AddressA;
        Hash256 address = Keccak.Compute(account.Bytes);
        WriteStorageNodes(address, BranchWithChildren(0, 1), "");
        UInt256 droppedSlot = SlotWithFirstNibble(1);
        UInt256 untouchedSlot = SlotWithFirstNibble(5);
        WriteSlots((account, droppedSlot, [0x01]), (account, untouchedSlot, [0x02]));
        FlatTreeSyncStore store = NewStore(_persistence);
        byte[] branch = BranchWithChildren(0);
        ValueHash256 branchHash = ValueKeccak.Compute(branch);

        Invalidate(store, address, "", branch);
        store.SaveNode(address, TreePath.Empty, branchHash, branch);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasSlot(account, droppedSlot), Is.False);
            Assert.That(HasSlot(account, untouchedSlot), Is.True);
            Assert.That(store.NodeExists(address, TreePath.Empty, branchHash), Is.True);
        }
    }

    [Test]
    public void SaveNode_after_two_different_received_nodes_deletes_below_every_empty_child()
    {
        Address account = TestItem.AddressA;
        Hash256 address = Keccak.Compute(account.Bytes);
        WriteStorageNodes(address, BranchWithChildren(0, 1), "");
        UInt256 slot = SlotWithFirstNibble(5);
        WriteSlots((account, slot, [0x02]));
        FlatTreeSyncStore store = NewStore(_persistence);
        byte[] interrupted = BranchWithChildren(0, 5);
        byte[] branch = BranchWithChildren(0);
        ValueHash256 branchHash = ValueKeccak.Compute(branch);

        Invalidate(store, address, "", interrupted);
        Invalidate(store, address, "", branch);
        store.SaveNode(address, TreePath.Empty, branchHash, branch);

        Assert.That(HasSlot(account, slot), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Extension_drops_the_stored_nodes_inside_its_key(bool invalidate)
    {
        Hash256 address = Keccak.Compute(TestItem.AddressA.Bytes);
        WriteStorageNodes(address, "1", "12", "123");
        FlatTreeSyncStore store = NewStore(_persistence);
        byte[] extension = ExtensionWithKey123();
        ValueHash256 leafHash = ValueKeccak.Compute(Leaf);

        if (invalidate) Invalidate(store, address, "", extension);
        else store.SaveNode(address, TreePath.Empty, ValueKeccak.Compute(extension), extension);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.NodeExists(address, TreePath.FromHexString("1"), leafHash), Is.False);
            Assert.That(store.NodeExists(address, TreePath.FromHexString("12"), leafHash), Is.False);
            Assert.That(store.NodeExists(address, TreePath.FromHexString("123"), leafHash), Is.True);
        }
    }

    private static readonly ValueHash256 KeyUnderP7 = new("0x17abaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");

    private static byte[] RlpList(byte[] first, byte[] second)
    {
        int contentLength = first.Length + second.Length;
        byte[] result = new byte[Rlp.LengthOfSequence(contentLength)];
        int position = Rlp.StartSequence(result, 0, contentLength);
        first.CopyTo(result, position);
        second.CopyTo(result, position + first.Length);
        return result;
    }

    private static byte[] LeafRlp(byte[] hexPrefixedKey, byte[] value) => RlpList(Rlp.Encode(hexPrefixedKey), Rlp.Encode(value));

    private static byte[] RootLeaf(in ValueHash256 key, byte[] value) => LeafRlp([0x20, .. key.Bytes], value);

    private static byte[] LeafBelow17(in ValueHash256 key, byte[] value) => LeafRlp([0x20, .. key.Bytes[1..]], value);

    private static byte[] ExtensionWithKey17(in ValueHash256 child) => RlpList(Rlp.Encode(new byte[] { 0x00, 0x17 }), Rlp.Encode(child.Bytes));

    private bool HasFlatEntry(Hash256? address, in ValueHash256 key)
    {
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        UInt256 value = default;
        return address is null ? reader.GetAccountRaw(key) is not null : reader.TryGetStorageRaw(address.ValueHash256, key, ref value);
    }

    private static void Save(FlatTreeSyncStore store, Hash256? address, string path, byte[] rlp) =>
        store.SaveNode(address, path.Length == 0 ? TreePath.Empty : TreePath.FromHexString(path), ValueKeccak.Compute(rlp), rlp);

    private static void Invalidate(FlatTreeSyncStore store, Hash256? address, string path, byte[] rlp)
    {
        TreePath treePath = path.Length == 0 ? TreePath.Empty : TreePath.FromHexString(path);
        TrieNode node = new(NodeType.Unknown, rlp);
        node.ResolveNode(NullTrieNodeResolver.Instance, treePath);
        store.InvalidateNode(address, treePath, ValueKeccak.Compute(rlp), node);
    }

    public enum StaleEntryWriter { StorageLeaf, AccountLeaf, StorageExtension }

    [Test]
    public void Received_node_seen_again_after_its_path_was_emptied_deletes_below_every_child_it_lacks([Values] StaleEntryWriter writer)
    {
        Hash256? address = writer == StaleEntryWriter.AccountLeaf ? null : Keccak.Compute(TestItem.AddressA.Bytes);
        byte[] stored = BranchWithChildren(0, 1);
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            if (address is null) writeBatch.SetStateTrieNode(TreePath.FromHexString("1"), stored);
            else writeBatch.SetStorageTrieNode(address, TreePath.FromHexString("1"), stored);
        }

        FlatTreeSyncStore store = NewStore(_persistence);
        byte[] received = BranchWithChildren(0);
        Invalidate(store, address, "1", received);

        byte[] value = address is null ? AccountDecoder.Instance.Encode(Build.An.Account.WithBalance(1).TestObject) : Rlp.Encode(new byte[] { 0x01 });
        switch (writer)
        {
            case StaleEntryWriter.StorageExtension:
                byte[] leaf = LeafBelow17(KeyUnderP7, value);
                Save(store, address, "17", leaf);
                Save(store, address, "", ExtensionWithKey17(ValueKeccak.Compute(leaf)));
                break;
            default:
                Save(store, address, "", RootLeaf(KeyUnderP7, value));
                break;
        }

        Assert.That(HasFlatEntry(address, KeyUnderP7), Is.True, "guards the premise: the interrupted round wrote the entry under 1.7");

        byte[] root = BranchWithChildren(1);
        Invalidate(store, address, "", root);
        Invalidate(store, address, "1", received);
        Save(store, address, "1", received);
        Save(store, address, "", root);

        Assert.That(HasFlatEntry(address, KeyUnderP7), Is.False);
    }

    [Test]
    public void InvalidateNode_with_a_leaf_drops_the_stored_subtree_at_its_path([Values] bool storage, [Values] bool storedIsSameLeaf)
    {
        Hash256? address = storage ? Keccak.Compute(TestItem.AddressA.Bytes) : null;
        byte[] key = [0x20, .. KeyUnderP7.Bytes[1..]];
        byte[] stored = storedIsSameLeaf ? LeafRlp(key, Rlp.Encode(new byte[] { 0x02 })) : BranchWithChildren(0xa);
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            foreach ((string path, byte[] rlp) in new[] { ("1", stored), ("1a", Leaf) })
            {
                if (address is null) writeBatch.SetStateTrieNode(TreePath.FromHexString(path), rlp);
                else writeBatch.SetStorageTrieNode(address, TreePath.FromHexString(path), rlp);
            }
        }

        FlatTreeSyncStore store = NewStore(_persistence);
        byte[] leaf = LeafRlp(key, Rlp.Encode(new byte[] { 0x01 }));
        Invalidate(store, address, "1", leaf);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.NodeExists(address, TreePath.FromHexString("1"), ValueKeccak.Compute(stored)), Is.False);
            Assert.That(store.NodeExists(address, TreePath.FromHexString("1a"), ValueKeccak.Compute(Leaf)), Is.EqualTo(storedIsSameLeaf));
        }
    }

    [Test]
    public void InvalidateNode_with_a_leaf_drops_stored_descendants_when_its_own_path_is_empty([Values] bool storage)
    {
        Hash256? address = storage ? Keccak.Compute(TestItem.AddressA.Bytes) : null;
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            if (address is null) writeBatch.SetStateTrieNode(TreePath.FromHexString("1a"), Leaf);
            else writeBatch.SetStorageTrieNode(address, TreePath.FromHexString("1a"), Leaf);
        }

        FlatTreeSyncStore store = NewStore(_persistence);
        byte[] key = [0x20, .. KeyUnderP7.Bytes[1..]];
        Invalidate(store, address, "1", LeafRlp(key, Rlp.Encode(new byte[] { 0x01 })));

        Assert.That(store.NodeExists(address, TreePath.FromHexString("1a"), ValueKeccak.Compute(Leaf)), Is.False);
    }

    [Test]
    public void Replaced_nodes_stay_bounded_over_interrupted_rounds()
    {
        Hash256 address = Keccak.Compute(TestItem.AddressA.Bytes);
        FlatTreeSyncStore store = new(_persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, null, null, new FlatSyncState()) { MaxReplacedNodes = 4 };
        byte[] stored = BranchWithChildren(0, 1);
        byte[] received = BranchWithChildren(0);

        for (int round = 0; round < 10; round++)
        {
            string path = round.ToString("x");
            WriteStorageNodes(address, stored, path);
            Invalidate(store, address, path, received);
            Assert.That(store.ReplacedNodeCount, Is.LessThanOrEqualTo(4));
        }

        ValueHash256 slot = new("0x91abaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            writeBatch.SetStorageRawEncoded(address.ValueHash256, slot, Rlp.Encode(new byte[] { 0x01 }));
        }

        Assert.That(HasFlatEntry(address, slot), Is.True, "guards the premise");
        Save(store, address, "9", received);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.ReplacedNodeCount, Is.EqualTo(4));
            Assert.That(HasFlatEntry(address, slot), Is.False, "a path past the bound falls back to deleting outside the saved children");
        }
    }

    [Test]
    public void EnsureStorageEmpty_deletes_storage_trie_nodes()
    {
        Hash256 address = Keccak.Compute(TestItem.AddressA.Bytes);
        byte[] node = [0xc2, 0x80, 0x80];
        ValueHash256 nodeHash = ValueKeccak.Compute(node);
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            writeBatch.SetStorageTrieNode(address, TreePath.Empty, node);
            writeBatch.SetStorageTrieNode(address, TreePath.FromHexString("0a"), node);
            writeBatch.SetStorageTrieNode(address, TreePath.FromHexString("0a1b2c3d4e5f60718293"), node);
        }

        FlatTreeSyncStore store = NewStore(_persistence);
        Assert.That(store.NodeExists(address, TreePath.FromHexString("0a1b2c3d4e5f60718293"), nodeHash), Is.True);

        store.EnsureStorageEmpty(address);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.NodeExists(address, TreePath.Empty, nodeHash), Is.False);
            Assert.That(store.NodeExists(address, TreePath.FromHexString("0a"), nodeHash), Is.False);
            Assert.That(store.NodeExists(address, TreePath.FromHexString("0a1b2c3d4e5f60718293"), nodeHash), Is.False);
        }
    }

    [Test]
    public void SaveNode_deletes_the_storage_of_accounts_the_new_state_node_no_longer_covers()
    {
        Address removed = TestItem.AddressA;
        Address kept = TestItem.AddressB;
        using FlatTestContainer container = CreateContainer(_persistence);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        SaveRootAccountLeaf(store, removed);
        WriteSlots((removed, 1, [0x01]), (kept, 1, [0x02]));

        SaveRootAccountLeaf(store, kept);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasSlot(removed, 1), Is.False);
            Assert.That(HasSlot(kept, 1), Is.True);
        }
    }

    [Test]
    public void SaveNode_keeps_the_storage_of_the_account_the_new_state_leaf_holds()
    {
        Address held = TestItem.AddressA;
        Address removed = TestItem.AddressB;
        using FlatTestContainer container = CreateContainer(_persistence);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        SaveRootAccountLeaf(store, removed);
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            batch.SetAccountRaw(Keccak.Compute(held.Bytes), new AccountStruct(1, 1));
            foreach (Address address in (Address[])[held, removed])
            {
                foreach (TreePath nodePath in StorageNodePaths) batch.SetStorageTrieNode(Keccak.Compute(address.Bytes), nodePath, StorageNodeRlp);
            }
        }
        WriteSlots((held, 1, [0x01]), (removed, 1, [0x02]));

        SaveRootAccountLeaf(store, held);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasSlot(held, 1), Is.True);
            Assert.That(HasSlot(removed, 1), Is.False);
            foreach (TreePath nodePath in StorageNodePaths)
            {
                Assert.That(reader.LoadStorageRlp(Keccak.Compute(held.Bytes), nodePath, ReadFlags.None), Is.EqualTo(StorageNodeRlp), $"storage node {nodePath} of the held account");
                Assert.That(reader.LoadStorageRlp(Keccak.Compute(removed.Bytes), nodePath, ReadFlags.None), Is.Null, $"storage node {nodePath} of the removed account");
            }
        }
    }

    [Test]
    public void SaveNode_deletes_storage_that_has_no_flat_account_entry()
    {
        Address orphaned = TestItem.AddressC;
        Address kept = TestItem.AddressB;
        using FlatTestContainer container = CreateContainer(_persistence);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        SaveRootAccountLeaf(store, TestItem.AddressA);
        WriteSlots((orphaned, 1, [0x01]), (kept, 1, [0x02]));

        SaveRootAccountLeaf(store, kept);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasSlot(orphaned, 1), Is.False);
            Assert.That(HasSlot(kept, 1), Is.True);
        }
    }

    [Test]
    public void SaveNode_self_destructs_each_replaced_range_once_keeping_the_leaf_account()
    {
        Address kept = TestItem.AddressB;
        using (FlatTestContainer container = CreateContainer(_persistence))
        {
            SaveRootAccountLeaf(container.Resolve<FlatTreeSyncStore>(), TestItem.AddressA);
        }

        FakeWriteBatch batch = new();
        using FlatTestContainer recording = CreateContainer(new BatchRecordingPersistence(_persistence, batch));
        SaveRootAccountLeaf(recording.Resolve<FlatTreeSyncStore>(), kept);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(batch.SelfDestructRangeCalls, Is.Not.Empty);
            Assert.That(batch.SelfDestructRangeCalls, Has.Count.EqualTo(batch.DeleteAccountRangeCalls.Count));
            Assert.That(batch.SelfDestructRangeCalls.Select(static call => call.KeptAccount), Is.All.EqualTo(Keccak.Compute(kept.Bytes).ValueHash256));
        }
    }

    private static readonly ValueHash256 KeyUnderP8 = new("0x18ccaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");

    private static byte[] AccountLeafBelow1(in ValueHash256 key, UInt256 balance) =>
        LeafRlp([(byte)(0x30 | (key.Bytes[0] & 0x0f)), .. key.Bytes[1..]], AccountDecoder.Instance.Encode(Build.An.Account.WithBalance(balance).TestObject));

    public enum WrittenUnderTheLeaf { Nothing, AnotherAccountLeaf, AnotherAccountStorage, ItsOwnStorage }

    [Test]
    public void SaveNode_compares_a_state_leaf_with_the_one_InvalidateNode_took_out_over_rounds_and_past_the_bound(
        [Values(0, 16_384)] int maxReplacedNodes, [Values] WrittenUnderTheLeaf writtenUnder)
    {
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            writeBatch.SetStateTrieNode(TreePath.FromHexString("1"), AccountLeafBelow1(KeyUnderP7, 1));
        }

        FakeWriteBatch batch = new();
        BatchRecordingPersistence persistence = new(_persistence, batch) { Recording = false };
        FlatTreeSyncStore store = new(persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, null, null, new FlatSyncState()) { MaxReplacedNodes = maxReplacedNodes };

        // A round takes out the stored leaf of the account and moves on to another root before saving the new one.
        Invalidate(store, null, "1", AccountLeafBelow1(KeyUnderP7, 2));
        byte[] slotLeaf = RootLeaf(KeyUnderP7, Rlp.Encode(new byte[] { 0x01 }));
        switch (writtenUnder)
        {
            case WrittenUnderTheLeaf.AnotherAccountLeaf:
                Save(store, null, "18", LeafRlp([0x20, .. KeyUnderP8.Bytes[1..]], AccountDecoder.Instance.Encode(Build.An.Account.WithBalance(1).TestObject)));
                break;
            case WrittenUnderTheLeaf.AnotherAccountStorage:
                Save(store, new Hash256(KeyUnderP8), "", slotLeaf);
                break;
            case WrittenUnderTheLeaf.ItsOwnStorage:
                Save(store, new Hash256(KeyUnderP7), "", slotLeaf);
                break;
        }

        // A later round receives the leaf again, with nothing stored at its path.
        byte[] leaf = AccountLeafBelow1(KeyUnderP7, 3);
        Invalidate(store, null, "1", leaf);
        persistence.Recording = true;
        Save(store, null, "1", leaf);

        bool somethingElseUnderTheLeaf = writtenUnder is WrittenUnderTheLeaf.AnotherAccountLeaf or WrittenUnderTheLeaf.AnotherAccountStorage;
        Assert.That(batch.SelfDestructRangeCalls, somethingElseUnderTheLeaf ? Is.Not.Empty : Is.Empty,
            "the storage of the leaf account is read only when the path may hold something else");
    }

    public enum SavedBeforeTheLeaf
    {
        Nothing,
        StorageOfTheLeafAccount,
        LeafOfTheLeafAccountAbove,
        StorageOfAnotherAccount,
        StateNodeBelowTheLeaf,
        LeafOfAnotherAccountAbove,
        LeafOfTheLeafAccountBelow,
    }

    [Test]
    public void SaveNode_compares_a_state_leaf_with_the_one_InvalidateNode_took_out_until_a_state_node_or_another_account_is_saved_under_it(
        [Values(0, 16_384)] int maxReplacedNodes, [Values] SavedBeforeTheLeaf saved)
    {
        bool selfDestructsTheRange = saved is SavedBeforeTheLeaf.StorageOfAnotherAccount or SavedBeforeTheLeaf.StateNodeBelowTheLeaf
            or SavedBeforeTheLeaf.LeafOfAnotherAccountAbove or SavedBeforeTheLeaf.LeafOfTheLeafAccountBelow;
        Hash256 held = new("0xa000000000000000000000000000000000000000000000000000000000000001");
        Hash256 other = new("0xa000000000000000000000000000000000000000000000000000000000000002");
        (TreePath leafPath, byte[] storedLeaf) = LeafAt(held, depth: 1, Rlp.Encode(new Account(1, 1)));
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            writeBatch.SetStateTrieNode(leafPath, storedLeaf);
        }

        FakeWriteBatch batch = new();
        BatchRecordingPersistence persistence = new(_persistence, batch) { Recording = false };
        FlatTreeSyncStore store = new(persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, null, null, new FlatSyncState()) { MaxReplacedNodes = maxReplacedNodes };
        (_, byte[] newLeaf) = LeafAt(held, depth: 1, Rlp.Encode(new Account(1, 2)));
        Invalidate(store, null, "a", newLeaf);

        switch (saved)
        {
            case SavedBeforeTheLeaf.StorageOfTheLeafAccount: SaveSlotLeaf(store, held); break;
            case SavedBeforeTheLeaf.LeafOfTheLeafAccountAbove: SaveAccountLeaf(store, held, depth: 0); break;
            case SavedBeforeTheLeaf.StorageOfAnotherAccount: SaveSlotLeaf(store, other); break;
            case SavedBeforeTheLeaf.StateNodeBelowTheLeaf: SaveAccountLeaf(store, other, depth: 2); break;
            case SavedBeforeTheLeaf.LeafOfAnotherAccountAbove: SaveAccountLeaf(store, other, depth: 0); break;
            case SavedBeforeTheLeaf.LeafOfTheLeafAccountBelow: SaveAccountLeaf(store, held, depth: 2); break;
        }

        // A later round receives the leaf again, with nothing stored at its path.
        Invalidate(store, null, "a", newLeaf);
        persistence.Recording = true;
        store.SaveNode(null, leafPath, ValueKeccak.Compute(newLeaf), newLeaf);

        Assert.That(batch.SelfDestructRangeCalls, selfDestructsTheRange ? Is.Not.Empty : Is.Empty);
    }

    [TestCase(SavedBeforeTheLeaf.Nothing, false)]
    [TestCase(SavedBeforeTheLeaf.StorageOfTheLeafAccount, false)]
    [TestCase(SavedBeforeTheLeaf.LeafOfTheLeafAccountAbove, false)]
    [TestCase(SavedBeforeTheLeaf.StorageOfAnotherAccount, true)]
    [TestCase(SavedBeforeTheLeaf.StateNodeBelowTheLeaf, true)]
    [TestCase(SavedBeforeTheLeaf.LeafOfAnotherAccountAbove, true)]
    [TestCase(SavedBeforeTheLeaf.LeafOfTheLeafAccountBelow, true)]
    public void SaveNode_compares_a_leaf_with_the_one_RemoveMismatchedNode_took_out_until_a_state_node_or_another_account_is_saved_under_it(SavedBeforeTheLeaf saved, bool selfDestructsTheRange)
    {
        // Both accounts are under the leaf's path "a".
        Hash256 held = new("0xa000000000000000000000000000000000000000000000000000000000000001");
        Hash256 other = new("0xa000000000000000000000000000000000000000000000000000000000000002");
        TreePath leafPath = TreePath.FromHexString("a");
        using (FlatTestContainer container = CreateContainer(_persistence))
        {
            SaveAccountLeaf(container.Resolve<FlatTreeSyncStore>(), held, depth: 1);
        }

        FakeWriteBatch batch = new();
        using FlatTestContainer recording = CreateContainer(new BatchRecordingPersistence(_persistence, batch));
        FlatTreeSyncStore store = recording.Resolve<FlatTreeSyncStore>();
        (_, byte[] newLeaf) = LeafAt(held, depth: 1, Rlp.Encode(new Account(1, 2)));
        store.RemoveMismatchedNode(null, leafPath, ValueKeccak.Compute(newLeaf));
        // The recording batch keeps the removal from the db.
        using (IPersistence.IWriteBatch dbBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            dbBatch.SetStateTrieNode(leafPath, default);
        }

        switch (saved)
        {
            case SavedBeforeTheLeaf.StorageOfTheLeafAccount: SaveSlotLeaf(store, held); break;
            case SavedBeforeTheLeaf.LeafOfTheLeafAccountAbove: SaveAccountLeaf(store, held, depth: 0); break;
            case SavedBeforeTheLeaf.StorageOfAnotherAccount: SaveSlotLeaf(store, other); break;
            case SavedBeforeTheLeaf.StateNodeBelowTheLeaf: SaveAccountLeaf(store, other, depth: 2); break;
            case SavedBeforeTheLeaf.LeafOfAnotherAccountAbove: SaveAccountLeaf(store, other, depth: 0); break;
            case SavedBeforeTheLeaf.LeafOfTheLeafAccountBelow: SaveAccountLeaf(store, held, depth: 2); break;
        }
        batch.SelfDestructRangeCalls.Clear();

        store.SaveNode(null, leafPath, ValueKeccak.Compute(newLeaf), newLeaf);

        Assert.That(batch.SelfDestructRangeCalls, selfDestructsTheRange ? Is.Not.Empty : Is.Empty);
    }

    [TestCase(1, true)]
    [TestCase(2, false)]
    public void SaveNode_deletes_the_whole_range_of_a_state_leaf_whose_removed_leaf_was_dropped_past_the_bound(int maxRemovedLeaves, bool oldestDropped)
    {
        FakeWriteBatch batch = new();
        BatchRecordingPersistence persistence = new(_persistence, batch) { Recording = false };
        FlatTreeSyncStore store = new(persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, null, null, new FlatSyncState()) { MaxReplacedNodes = 0, MaxRemovedLeaves = maxRemovedLeaves };
        byte[] oldest = InvalidateStoredLeaf(store, 0);
        byte[] newest = InvalidateStoredLeaf(store, 1);

        // A later round receives both leaves again, with nothing stored at their paths.
        Invalidate(store, null, LeafPaths[0], oldest);
        Invalidate(store, null, LeafPaths[1], newest);
        persistence.Recording = true;
        Save(store, null, LeafPaths[0], oldest);
        Assert.That(batch.SelfDestructRangeCalls, oldestDropped ? Is.Not.Empty : Is.Empty, "the oldest removed leaf");
        int callsAfterOldest = batch.SelfDestructRangeCalls.Count;

        Save(store, null, LeafPaths[1], newest);
        Assert.That(batch.SelfDestructRangeCalls, Has.Count.EqualTo(callsAfterOldest), "the newest removed leaf");
    }

    [Test]
    public void SaveNode_compares_a_state_leaf_with_its_removed_leaf_when_a_leaf_removed_after_it_was_saved_before_the_bound_was_reached()
    {
        FakeWriteBatch batch = new();
        BatchRecordingPersistence persistence = new(_persistence, batch) { Recording = false };
        FlatTreeSyncStore store = new(persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, null, null, new FlatSyncState()) { MaxReplacedNodes = 0, MaxRemovedLeaves = 2 };
        byte[] first = InvalidateStoredLeaf(store, 0);
        byte[] saved = InvalidateStoredLeaf(store, 1);
        Save(store, null, LeafPaths[1], saved);
        InvalidateStoredLeaf(store, 2);

        // A later round receives the first leaf again, with nothing stored at its path.
        Invalidate(store, null, LeafPaths[0], first);
        persistence.Recording = true;
        Save(store, null, LeafPaths[0], first);

        Assert.That(batch.SelfDestructRangeCalls, Is.Empty);
    }

    public enum SavedUnderRemovedBranch
    {
        Nothing,
        AccountLeafBelow,
        StorageWithoutAccountLeaf,
        AccountLeafAbove,
    }

    [TestCase("a0a0a0a0", false, SavedUnderRemovedBranch.Nothing, new[] { 2 })]
    [TestCase("a0a0a0a0", false, SavedUnderRemovedBranch.AccountLeafBelow, new[] { 2, 5 })]
    [TestCase("a0a0a0a0", false, SavedUnderRemovedBranch.StorageWithoutAccountLeaf, new[] { 2, 5 })]
    [TestCase("a0a0a0a0", false, SavedUnderRemovedBranch.AccountLeafAbove, new[] { 2, 5 })]
    [TestCase("a0a0a0a0", true, SavedUnderRemovedBranch.AccountLeafBelow, new[] { 2, 5 })]
    [TestCase("a0a0a0a", false, SavedUnderRemovedBranch.Nothing, new[] { 0, 2, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 })]
    [TestCase("a0a0a0a0a", false, SavedUnderRemovedBranch.AccountLeafBelow, new[] { 2, 5 })]
    public void SaveNode_deletes_the_children_a_node_RemoveMismatchedNode_took_out_had_or_got_since_that_the_new_branch_lacks(
        string branchPath, bool removedIsExtension, SavedUnderRemovedBranch savedUnderRemovedBranch, int[] deletedChildren)
    {
        TreePath path = TreePath.FromHexString(branchPath);
        byte[] removedBranch = removedIsExtension ? Extension(path, 2) : Branch(path, 0b0110);
        byte[] newBranch = Branch(path, 0b1010);
        using (FlatTestContainer container = CreateContainer(_persistence))
        {
            container.Resolve<FlatTreeSyncStore>().SaveNode(null, path, ValueKeccak.Compute(removedBranch), removedBranch);
        }

        FakeWriteBatch batch = new();
        using FlatTestContainer recording = CreateContainer(new BatchRecordingPersistence(_persistence, batch));
        FlatTreeSyncStore store = recording.Resolve<FlatTreeSyncStore>();
        store.RemoveMismatchedNode(null, path, ValueKeccak.Compute(newBranch));
        // The recording batch keeps the removal from the db.
        using (IPersistence.IWriteBatch dbBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            dbBatch.SetStateTrieNode(path, default);
        }

        Hash256 account = new(("0x" + branchPath + "5").PadRight(66, '0'));
        switch (savedUnderRemovedBranch)
        {
            case SavedUnderRemovedBranch.AccountLeafBelow:
                SaveAccountLeaf(store, account, depth: path.Length + 1);
                break;
            case SavedUnderRemovedBranch.StorageWithoutAccountLeaf:
                SaveSlotLeaf(store, account);
                break;
            case SavedUnderRemovedBranch.AccountLeafAbove:
                SaveAccountLeaf(store, account, depth: path.Length - 1);
                break;
        }

        batch.SelfDestructRangeCalls.Clear();

        store.SaveNode(null, path, ValueKeccak.Compute(newBranch), newBranch);

        Assert.That(batch.SelfDestructRangeCalls.SelectMany(call => ChildrenIn(path, call.FromPath, call.ToPath)), Is.EqualTo(deletedChildren));
    }

    [Test]
    public void SaveNode_uses_conservative_deletion_when_removed_branch_tracker_is_full()
    {
        using FlatTestContainer recording = CreateRemovedBranchTracker(true, out FlatTreeSyncStore store, out FakeWriteBatch batch, out TreePath[] paths);

        TreePath untrackedPath = paths[^1];
        DeleteStateNode(untrackedPath);
        batch.SelfDestructRangeCalls.Clear();

        byte[] replacement = Branch(untrackedPath, children: 0b0010);
        store.SaveNode(null, untrackedPath, ValueHash(replacement), replacement);

        int[] conservativeChildren = [.. Enumerable.Range(0, 16).Where(static child => child != 1)];
        Assert.That(batch.SelfDestructRangeCalls.SelectMany(call => ChildrenIn(untrackedPath, call.FromPath, call.ToPath)), Is.EqualTo(conservativeChildren));
    }

    [Test]
    public void SaveNode_keeps_existing_removed_branch_tracking_when_full_and_reclaims_consumed_slot()
    {
        using FlatTestContainer recording = CreateRemovedBranchTracker(false, out FlatTreeSyncStore store, out FakeWriteBatch batch, out TreePath[] paths);

        TreePath trackedPath = paths[0];
        byte[] updatedRemovedBranch = Branch(trackedPath, children: 0b0100);
        SetStateNode(trackedPath, updatedRemovedBranch);
        store.RemoveMismatchedNode(null, trackedPath, ValueHash(Branch(trackedPath, children: 0b1000)));

        Hash256 descendantAccount = new(("0x" + BranchPathText(0) + "5").PadRight(66, '0'));
        SaveAccountLeaf(store, descendantAccount, depth: trackedPath.Length + 1);

        DeleteStateNode(trackedPath);
        batch.SelfDestructRangeCalls.Clear();
        byte[] trackedReplacement = Branch(trackedPath, children: 0b0010);
        store.SaveNode(null, trackedPath, ValueHash(trackedReplacement), trackedReplacement);

        Assert.That(batch.SelfDestructRangeCalls.SelectMany(call => ChildrenIn(trackedPath, call.FromPath, call.ToPath)), Is.EqualTo(new[] { 2, 5 }));

        TreePath newlyTrackedPath = paths[^1];
        byte[] differentBranch = Branch(newlyTrackedPath, children: 0b0100);
        store.RemoveMismatchedNode(null, newlyTrackedPath, ValueHash(differentBranch));
        DeleteStateNode(newlyTrackedPath);
        batch.SelfDestructRangeCalls.Clear();

        byte[] newlyTrackedReplacement = Branch(newlyTrackedPath, children: 0b0010);
        store.SaveNode(null, newlyTrackedPath, ValueHash(newlyTrackedReplacement), newlyTrackedReplacement);

        Assert.That(batch.SelfDestructRangeCalls, Is.Empty);
    }

    [Test]
    public void InvalidateNode_compacts_the_removed_leaf_order_past_twice_the_bound_keeping_the_kept_leaves_in_order()
    {
        FakeWriteBatch batch = new();
        BatchRecordingPersistence persistence = new(_persistence, batch) { Recording = false };
        FlatTreeSyncStore store = new(persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, null, null, new FlatSyncState()) { MaxReplacedNodes = 0, MaxRemovedLeaves = 2 };
        byte[] oldest = InvalidateStoredLeaf(store, 0);
        for (int i = 1; i <= 3; i++)
        {
            Save(store, null, LeafPaths[i], InvalidateStoredLeaf(store, i));
        }

        Assert.That(store.RemovedLeafRecordCount, Is.EqualTo(4), "one record kept and three no longer kept");
        byte[] newer = InvalidateStoredLeaf(store, 4);
        Assert.That(store.RemovedLeafRecordCount, Is.EqualTo(2), "only the records of the two kept leaves");

        // Past the bound, the oldest kept leaf is dropped first, so the compacted order kept it ahead of the newer one.
        InvalidateStoredLeaf(store, 5);
        Invalidate(store, null, LeafPaths[0], oldest);
        Invalidate(store, null, LeafPaths[4], newer);
        persistence.Recording = true;
        Save(store, null, LeafPaths[0], oldest);
        Assert.That(batch.SelfDestructRangeCalls, Is.Not.Empty, "the dropped oldest leaf");
        int callsAfterOldest = batch.SelfDestructRangeCalls.Count;

        Save(store, null, LeafPaths[4], newer);
        Assert.That(batch.SelfDestructRangeCalls, Has.Count.EqualTo(callsAfterOldest), "the kept newer leaf");
    }

    private static readonly string[] LeafPaths = ["a", "b", "c", "d", "e", "f"];

    private static readonly Hash256[] LeafAccounts = LeafPaths.Select(static path => new Hash256($"0x{path}{new string('0', 62)}1")).ToArray();

    /// <summary>Stores a leaf of <see cref="LeafAccounts"/>[<paramref name="index"/>] at its path and invalidates it with a new one.</summary>
    /// <returns>The RLP of the new leaf.</returns>
    private byte[] InvalidateStoredLeaf(FlatTreeSyncStore store, int index)
    {
        (TreePath path, byte[] storedLeaf) = LeafAt(LeafAccounts[index], depth: 1, Rlp.Encode(new Account(1, 1)));
        using (IPersistence.IWriteBatch writeBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync))
        {
            writeBatch.SetStateTrieNode(path, storedLeaf);
        }

        (_, byte[] newLeaf) = LeafAt(LeafAccounts[index], depth: 1, Rlp.Encode(new Account(1, 2)));
        Invalidate(store, null, LeafPaths[index], newLeaf);
        return newLeaf;
    }

    /// <summary>The children of the branch at the path whose ranges [from, to] covers.</summary>
    private static IEnumerable<int> ChildrenIn(TreePath path, ValueHash256 from, ValueHash256 to)
    {
        for (int child = new TreePath(from, 64)[path.Length]; child <= new TreePath(to, 64)[path.Length]; child++) yield return child;
    }

    private FlatTestContainer CreateRemovedBranchTracker(bool trackOverflowPath, out FlatTreeSyncStore store, out FakeWriteBatch batch, out TreePath[] paths)
    {
        paths = [.. Enumerable.Range(0, FlatTreeSyncStore.MaxRemovedBranchCount + 1).Select(BranchPath)];
        SeedStateBranches(paths, children: 0b0010);

        batch = new FakeWriteBatch();
        FlatTestContainer recording = CreateContainer(new BatchRecordingPersistence(_persistence, batch));
        store = recording.Resolve<FlatTreeSyncStore>();
        int pathsToTrack = trackOverflowPath ? paths.Length : FlatTreeSyncStore.MaxRemovedBranchCount;
        for (int i = 0; i < pathsToTrack; i++)
        {
            TreePath path = paths[i];
            byte[] differentBranch = Branch(path, children: 0b0100);
            store.RemoveMismatchedNode(null, path, ValueHash(differentBranch));
        }

        return recording;
    }

    private void SeedStateBranches(TreePath[] paths, ushort children)
    {
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        foreach (TreePath path in paths) batch.SetStateTrieNode(path, Branch(path, children));
    }

    private void SetStateNode(in TreePath path, byte[] rlp)
    {
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        batch.SetStateTrieNode(path, rlp);
    }

    private void DeleteStateNode(in TreePath path)
    {
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        batch.SetStateTrieNode(path, default);
    }

    private static TreePath BranchPath(int index) => TreePath.FromHexString(BranchPathText(index));

    private static string BranchPathText(int index) => index.ToString("x8");

    private static ValueHash256 ValueHash(byte[] rlp) => ValueKeccak.Compute(rlp);

    /// <summary>The branch at the path with a hashed leaf under each child in the mask.</summary>
    private static byte[] Branch(TreePath path, ushort children)
    {
        TrieNode branch = TrieNodeFactory.CreateBranch();
        for (int i = 0; i < 16; i++)
        {
            if ((children & (1 << i)) != 0) branch[i] = TrieNodeFactory.CreateLeaf([0], new byte[33]);
        }

        return Encode(path, branch);
    }

    /// <summary>The extension at the path whose key starts with the nibble, over a hashed leaf.</summary>
    private static byte[] Extension(TreePath path, byte nibble) =>
        Encode(path, TrieNodeFactory.CreateExtension([nibble, 0], TrieNodeFactory.CreateLeaf([0], new byte[33])));

    private static byte[] Encode(TreePath path, TrieNode node)
    {
        node.ResolveKey(NullTrieNodeResolver.Instance, ref path);
        return node.FullRlp.ToArray()!;
    }

    private static readonly byte[] StorageNodeRlp = [0xc2, 0x80, 0x80];
    private static readonly TreePath[] StorageNodePaths = [TreePath.FromHexString("1"), TreePath.FromHexString("1111111111111111")];

    private static void SaveRootAccountLeaf(FlatTreeSyncStore store, Address address) =>
        SaveAccountLeaf(store, Keccak.Compute(address.Bytes), depth: 0);

    private static FlatTreeSyncStore NewStore(IPersistence persistence) =>
        new(persistence, Substitute.For<IPersistenceManager>(), LimboLogs.Instance, historyPivotSeeder: null, trieVerifier: null, new FlatSyncState());

    private static void SaveAccountLeaf(FlatTreeSyncStore store, Hash256 account, int depth)
    {
        (TreePath path, byte[] rlp) = LeafAt(account, depth, Rlp.Encode(new Account(1, 1)));
        store.SaveNode(null, path, ValueKeccak.Compute(rlp), rlp);
    }

    private static void SaveSlotLeaf(FlatTreeSyncStore store, Hash256 account)
    {
        (_, byte[] rlp) = LeafAt(TestItem.KeccakA, depth: 0, Rlp.Encode(new byte[] { 0x01 }));
        store.SaveNode(account, TreePath.Empty, ValueKeccak.Compute(rlp), rlp);
    }

    /// <summary>The leaf of the key at the depth, and its path.</summary>
    private static (TreePath Path, byte[] Rlp) LeafAt(Hash256 key, int depth, byte[] value)
    {
        byte[] nibbles = Nibbles.BytesToNibbleBytes(key.Bytes);
        TreePath path = TreePath.Empty.Append(nibbles.AsSpan(0, depth));
        TrieNode leaf = TrieNodeFactory.CreateLeaf(nibbles.AsSpan(depth), value);
        TreePath resolvePath = path;
        leaf.ResolveKey(NullTrieNodeResolver.Instance, ref resolvePath);
        return (path, leaf.FullRlp.ToArray()!);
    }

    private sealed class LegacyTreeSyncStore : ITreeSyncStore
    {
        public int RemoveMismatchedNodeCalls { get; private set; }

        public bool NodeExists(Hash256? address, in TreePath path, in ValueHash256 hash) => false;

        public void RemoveMismatchedNode(Hash256? address, in TreePath path, in ValueHash256 hash) => RemoveMismatchedNodeCalls++;

        public void SaveNode(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data) { }

        public void EnsureStorageEmpty(in ValueHash256 address) { }

        public void FinalizeSync(BlockHeader pivotHeader) { }

        public ITreeSyncVerificationContext CreateVerificationContext(byte[] rootNodeData) => null!;
    }

    [Test]
    public void PublishVerifiedRoot_exposes_an_immutable_read_only_state_without_advancing_the_boundary([Values] bool releaseBeforeFinalizing)
    {
        IFlatDbManager inner = Substitute.For<IFlatDbManager>();
        using FlatTestContainer container = new(loadPersistedTier: false, configure: builder => builder
            .AddSingleton<IPersistence>(_persistence)
            .AddSingleton<IFlatDbManager>(inner)
            .AddDecorator<IFlatDbManager, SyncStateFlatDbManager>());
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        IFlatDbManager manager = container.Resolve<IFlatDbManager>();
        FlatSyncState syncState = container.Resolve<FlatSyncState>();
        BlockHeader first = SaveGapRoot(1);
        StateId firstId = new(first);

        Assert.That(store.HasStagedRoot(first), Is.True);
        store.PublishVerifiedRoot(first);
        using ReadOnlySnapshotBundle firstReader = manager.GatherReadOnlySnapshotBundle(firstId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(manager.HasStateForBlock(firstId), Is.True);
            Assert.That(manager.HasStateForBlock(firstId, ResourcePool.Usage.ReadOnlyProcessingEnv), Is.True);
            Assert.That(manager.HasStateForBlock(firstId, ResourcePool.Usage.MainBlockProcessing), Is.False);
        }

        BlockHeader second = SaveGapRoot(2);
        StateId secondId = new(second);
        store.PublishVerifiedRoot(second);
        using SnapshotBundle secondReader = manager.GatherSnapshotBundle(secondId, ResourcePool.Usage.ReadOnlyProcessingEnv);
        using IPersistence.IPersistenceReader persistedReader = _persistence.CreateReader();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstReader.GetAccount(TestItem.AddressA)?.Balance, Is.EqualTo((UInt256)1));
            Assert.That(secondReader.GetAccount(TestItem.AddressA)?.Balance, Is.EqualTo((UInt256)2));
            Assert.That(manager.HasStateForBlock(firstId), Is.False);
            Assert.That(manager.HasStateForBlock(secondId), Is.True);
            Assert.That(persistedReader.CurrentState, Is.EqualTo(StateId.PreGenesis));
        }

        if (releaseBeforeFinalizing) store.ReleaseVerifiedRoot();
        else store.FinalizeSync(second);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syncState.HasState(secondId), Is.False);
            Assert.That(firstReader.GetAccount(TestItem.AddressA)?.Balance, Is.EqualTo((UInt256)1));
            Assert.That(secondReader.GetAccount(TestItem.AddressA)?.Balance, Is.EqualTo((UInt256)2));
        }

        BlockHeader SaveGapRoot(uint balance)
        {
            (TreePath path, byte[] rlp) = LeafAt(Keccak.Compute(TestItem.AddressA.Bytes), 0, Rlp.Encode(new Account(1, balance)));
            Hash256 root = Keccak.Compute(rlp);
            store.SaveNode(null, path, root, rlp);
            return Build.A.BlockHeader.WithNumber(balance).WithStateRoot(root).TestObject;
        }
    }

    [Test]
    public void PublishVerifiedRoot_rejects_a_root_that_is_not_staged()
    {
        using FlatTestContainer container = CreateContainer(_persistence);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        BlockHeader pivot = Build.A.BlockHeader.WithStateRoot(TestItem.KeccakA).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(store.HasStagedRoot(pivot), Is.False);
            Assert.Throws<InvalidOperationException>(() => store.PublishVerifiedRoot(pivot));
        }
    }

    [Test]
    public void FinalizeSync_flushes_data_before_advancing_the_state_pointer()
    {
        // #11457: the state pointer must advance only after the (DisableWAL) data is flushed.
        List<string> log = [];
        OrderRecordingPersistence spy = new(_persistence, log);
        using FlatTestContainer container = CreateContainer(spy);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(123).WithStateRoot(TestItem.KeccakA).TestObject;

        store.FinalizeSync(pivot);

        int firstFlush = log.IndexOf("flush");
        int firstAdvance = log.IndexOf("advance-pointer");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(firstFlush, Is.GreaterThanOrEqualTo(0), "data must be flushed during finalize");
            Assert.That(firstAdvance, Is.GreaterThan(firstFlush), "state pointer must advance only after the data flush");
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        Assert.That(reader.CurrentState.BlockNumber, Is.EqualTo(123), "state pointer should end at the pivot block");
    }

    [Test]
    public void FinalizeSync_seeds_the_history_pivot_with_the_pivot_block_and_root_before_advancing_the_state_pointer()
    {
        IHistoryPivotSeeder seeder = Substitute.For<IHistoryPivotSeeder>();
        List<string> log = [];
        seeder.When(s => s.SeedPivot(Arg.Any<ulong>(), Arg.Any<ValueHash256>()))
            .Do(_ => log.Add("seed-pivot"));
        OrderRecordingPersistence spy = new(_persistence, log);
        using FlatTestContainer container = CreateContainer(spy, seeder);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(123).WithStateRoot(TestItem.KeccakA).TestObject;

        store.FinalizeSync(pivot);

        using (Assert.EnterMultipleScope())
        {
            seeder.Received(1).SeedPivot(123, TestItem.KeccakA);

            int seedCallIndex = log.IndexOf("seed-pivot");
            int firstAdvance = log.IndexOf("advance-pointer");
            Assert.That(seedCallIndex, Is.GreaterThanOrEqualTo(0), "the seeder must actually be called");
            Assert.That(firstAdvance, Is.GreaterThan(seedCallIndex),
                "the pivot must be seeded while the reader still sees exactly the pivot's state, before any block is processed on top of it");
        }
    }

    [Test]
    public void FinalizeSync_withNoSeeder_neverTouchesTheHistoryPivotSeeder()
    {
        // No IHistoryPivotSeeder passed - the existing tests above already exercise this implicitly (omitting the
        // parameter), but this makes the "no-op when history capture/windowing is not configured" contract explicit.
        using FlatTestContainer container = CreateContainer(_persistence);
        FlatTreeSyncStore store = container.Resolve<FlatTreeSyncStore>();
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(123).WithStateRoot(TestItem.KeccakA).TestObject;

        Assert.DoesNotThrow(() => store.FinalizeSync(pivot));
    }

    private sealed class BatchRecordingPersistence(IPersistence inner, FakeWriteBatch batch) : IPersistence
    {
        /// <summary>Whether write batches go to the recording batch; when not, they go to the inner persistence.</summary>
        public bool Recording { get; set; } = true;

        public int ReaderCount { get; private set; }
        public int WriteBatchCount { get; private set; }

        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None)
        {
            ReaderCount++;
            return inner.CreateReader(flags);
        }

        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None)
        {
            WriteBatchCount++;
            return Recording ? batch : inner.CreateWriteBatch(from, to, flags);
        }

        public void Flush() => inner.Flush();

        public void Clear() => inner.Clear();
    }

    private sealed class OrderRecordingPersistence(IPersistence inner, List<string> log) : IPersistence
    {
        public IPersistence.IPersistenceReader CreateReader(ReaderFlags flags = ReaderFlags.None) => inner.CreateReader(flags);

        public IPersistence.IWriteBatch CreateWriteBatch(in StateId from, in StateId to, WriteFlags flags = WriteFlags.None)
        {
            if (to != StateId.Sync) log.Add("advance-pointer");
            return inner.CreateWriteBatch(from, to, flags);
        }

        public void Flush()
        {
            log.Add("flush");
            inner.Flush();
        }

        public void Clear() => inner.Clear();
    }
}
