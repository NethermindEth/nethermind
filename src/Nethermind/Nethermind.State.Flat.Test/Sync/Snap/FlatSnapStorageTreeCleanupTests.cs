// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.Snap;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Sync.Snap;

/// <summary>
/// Boundary cleanup over a real flat persistence, with stale data that is only a trie node: cleanup runs only where the
/// batch's probe finds data, so these fail if the probe misses a node the walk would delete. With SST ingestion the
/// stale data is still buffered when the cleanup runs, as for a range synced again at another root in the same run.
/// </summary>
[TestFixture(false)]
[TestFixture(true)]
public class FlatSnapStorageTreeCleanupTests(bool ingest)
{
    // Storage keys keep the first four bytes of the address hash in front and the rest after the path.
    private static readonly ValueHash256 AccountA = new("0x11223344aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    private static readonly ValueHash256 SlotKey = new("0x5555555555555555555555555555555555555555555555555555555555555555");
    private static readonly byte[] StaleRlp = [0xc1, 0x11];

    // The first 20 nibbles of SlotKey, a path long enough for the fallback column.
    private static readonly TreePath LongPathOnSlotKey = TreePath.FromHexString(new string('5', 20));

    private TempPath? _directory;
    private IColumnsDb<FlatDbColumns> _db = null!;
    private SnapSstIngestion? _ingestion;
    private IPersistence _persistence = null!;

    [SetUp]
    public void SetUp()
    {
        if (ingest)
        {
            _directory = TempPath.GetTempDirectory();
            _db = SnapSstIngestionTests.Open(_directory.Path);
            _ingestion = new SnapSstIngestion(_db, ingestLeaves: true, ingestTrieNodes: true, SnapSstIngestion.BucketBytes, Substitute.For<IProcessExitSource>(), LimboLogs.Instance);
            _ingestion.Begin();
        }
        else
        {
            _db = new SnapshotableMemColumnsDb<FlatDbColumns>();
        }

        _persistence = new RocksDbPersistence(_db, LimboLogs.Instance, NullTrieNodeLog.Instance, _ingestion ?? SnapSstIngestion.Disabled);
    }

    [TearDown]
    public void TearDown()
    {
        _ingestion?.End();
        _db.Dispose();
        _directory?.Dispose();
    }

    /// <summary>Checks a premise of a test, which with ingestion holds only for buffered data and is not readable yet.</summary>
    private void AssertPremise(Func<bool> premise, string message)
    {
        if (_ingestion is null) Assert.That(premise(), Is.True, message);
    }

    [Test]
    public void DeleteOutsideChildren_OfAnExtension_DeletesAStaleNodeAtItsCompressedPath()
    {
        TreePath stale = TreePath.FromHexString("1");
        Write(batch => batch.SetStorageTrieNode(AccountA, stale, StaleRlp));
        AssertPremise(() => HasNode(AccountA, stale), "guards the premise: the stale node is stored");
        TrieNode extension = TrieNodeFactory.CreateExtension([1, 2], new TrieNode(NodeType.Unknown, Keccak.Compute("child"u8)));

        using (FlatSnapStorageTree tree = NewTree())
        {
            tree.DeleteOutsideChildren(TreePath.Empty, extension, ValueKeccak.Zero, ValueKeccak.MaxValue);
            tree.Commit(ValueKeccak.Zero, ValueKeccak.MaxValue);
        }

        Assert.That(HasNode(AccountA, stale), Is.False);
    }

    [Test]
    public void Commit_WithoutAProof_OfARootLeaf_DeletesAStaleLongPathNodeOnItsKey()
    {
        TreePath stale = LongPathOnSlotKey;
        Write(batch => batch.SetStorageTrieNode(AccountA, stale, StaleRlp));
        AssertPremise(() => HasNode(AccountA, stale), "guards the premise: the stale node is stored");

        using (FlatSnapStorageTree tree = NewTree())
        {
            tree.BulkSetAndUpdateRootHash([new PathWithStorageSlot(SlotKey, Rlp.Encode(new byte[] { 1 }))]);
            tree.SetCleanupBounds(ValueKeccak.Zero, ValueKeccak.MaxValue);
            tree.Commit(ValueKeccak.Zero, ValueKeccak.MaxValue);
        }

        Assert.That(HasNode(AccountA, stale), Is.False);
    }

    // A stored node with the hash of the proof's node says nothing of flat data written under it at another root since.
    [Test]
    public void Commit_WithAProof_CleansAProofBranchAlreadyStored_DeletingAStaleSlotUnderAnEmptyChild()
    {
        byte[] storedLeaf = LeafRlp(firstKeyNibble: 2);
        ValueHash256 rebuiltSlot = new("0x0100000000000000000000000000000000000000000000000000000000000000");
        ValueHash256 staleSlot = new("0x3333333333333333333333333333333333333333333333333333333333333333");
        Write(batch => batch.SetStorageTrieNode(AccountA, TreePath.FromHexString("5"), storedLeaf));

        CommitProofRange(storedLeaf, rebuiltSlot, cleanup: false);
        AssertPremise(() => HasNode(AccountA, TreePath.Empty), "guards the premise: the proof's root branch is stored");
        Write(batch => batch.SetStorageRawEncoded(AccountA, staleSlot, Rlp.Encode(new byte[] { 1 })));
        AssertPremise(() => HasSlot(AccountA, staleSlot), "guards the premise: the stale slot is stored");

        CommitProofRange(storedLeaf, rebuiltSlot, cleanup: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasSlot(AccountA, staleSlot), Is.False);
            Assert.That(HasSlot(AccountA, rebuiltSlot), Is.True);
            Assert.That(HasNode(AccountA, TreePath.Empty), Is.True);
            Assert.That(HasNode(AccountA, TreePath.FromHexString("5")), Is.True);
        }
    }

    // Commits a range of the one slot under child 0 of a proof root branch whose child 5 is the stored leaf.
    private void CommitProofRange(byte[] storedLeaf, in ValueHash256 slot, bool cleanup)
    {
        TrieNode branch = TrieNodeFactory.CreateBranch();
        branch.SetChild(0, new TrieNode(NodeType.Unknown, Keccak.Compute("replaced"u8)));
        branch.SetChild(5, new TrieNode(NodeType.Unknown, Keccak.Compute(storedLeaf)));
        TreePath rootPath = TreePath.Empty;
        branch.ResolveKey(NullTrieNodeResolver.Instance, ref rootPath);

        using FlatSnapStorageTree tree = NewTree();
        tree.SetRootFromProof(new ByteArrayListAdapter(new ArrayPoolList<byte[]>(1) { branch.FullRlp.ToArray()! }),
            [new SnapProofNode(ProofIndex: 0, TreePath.Empty, ParentIndex: -1, ChildIndex: 0, ClearedChildren: 1)]);
        tree.BulkSetAndUpdateRootHash([new PathWithStorageSlot(slot, Rlp.Encode(new byte[] { 1 }))]);
        if (cleanup) tree.SetCleanupBounds(ValueKeccak.Zero, ValueKeccak.MaxValue);
        Assert.That(tree.Commit(ValueKeccak.Zero, ValueKeccak.MaxValue), Is.True, "the range persists the proof's root");
    }

    private static byte[] LeafRlp(byte firstKeyNibble)
    {
        byte[] key = new byte[63];
        key[0] = firstKeyNibble;
        TrieNode leaf = TrieNodeFactory.CreateLeaf(key, new byte[] { 0x01 });
        TreePath path = TreePath.Empty;
        leaf.ResolveKey(NullTrieNodeResolver.Instance, ref path);
        return leaf.FullRlp.ToArray()!;
    }

    private bool HasSlot(in ValueHash256 account, in ValueHash256 slot)
    {
        _ingestion?.Drain();
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        UInt256 value = default;
        return reader.TryGetStorageRaw(account.ToCommitment(), slot, ref value);
    }

    // Accounts that share the first four bytes of their hash share the key prefix, so the probe must match the rest. Snap
    // sync probes through an atomic batch, so that batch must answer as the plain one does.
    [Test]
    public void IsStorageRangeEmpty_DoesNotSeeTheDataOfAnAccountSharingTheKeyPrefix([Values] bool atomic)
    {
        ValueHash256 withSlot = new("0x11223344bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb");
        ValueHash256 withShortNode = new("0x11223344cccccccccccccccccccccccccccccccccccccccccccccccccccccccc");
        ValueHash256 withLongNode = new("0x11223344dddddddddddddddddddddddddddddddddddddddddddddddddddddddd");
        Write(batch =>
        {
            batch.SetStorageRawEncoded(withSlot, SlotKey, Rlp.Encode(new byte[] { 1 }));
            batch.SetStorageTrieNode(withShortNode, TreePath.FromHexString("1"), StaleRlp);
            batch.SetStorageTrieNode(withLongNode, LongPathOnSlotKey, StaleRlp);
        });
        // The probe takes a range that may hold a buffered write as not empty, and the accounts share that key prefix.
        _ingestion?.Drain();

        using IPersistence.IWriteBatch probe = atomic
            ? _persistence.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL)
            : _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(probe.IsStorageRangeEmpty(AccountA, ValueKeccak.Zero, ValueKeccak.MaxValue), Is.True, "the account itself");
            Assert.That(probe.IsStorageRangeEmpty(withSlot, ValueKeccak.Zero, ValueKeccak.MaxValue), Is.False, "slot");
            Assert.That(probe.IsStorageRangeEmpty(withShortNode, ValueKeccak.Zero, ValueKeccak.MaxValue), Is.False, "short-path node");
            Assert.That(probe.IsStorageRangeEmpty(withLongNode, ValueKeccak.Zero, ValueKeccak.MaxValue), Is.False, "long-path node");
        }
    }

    // Commit publishes the cleanup; disposing an atomic batch without it would drop the deletes. Snap sync reads the
    // trees with a sync reader, which with ingestion sees the trie nodes still buffered.
    private FlatSnapStorageTree NewTree() =>
        new(_persistence.CreateReader(ingest ? ReaderFlags.Sync : ReaderFlags.None), _persistence.CreateAtomicWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL),
            AccountA.ToCommitment(), enableDoubleWriteCheck: false, enableNodeDoubleWriteCheck: false, LimboLogs.Instance);

    private void Write(Action<IPersistence.IWriteBatch> write)
    {
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        write(batch);
    }

    private bool HasNode(in ValueHash256 account, in TreePath path)
    {
        _ingestion?.Drain();
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        return reader.TryLoadStorageRlp(account.ToCommitment(), path, ReadFlags.None, static (_, _) => { }, 0);
    }
}
