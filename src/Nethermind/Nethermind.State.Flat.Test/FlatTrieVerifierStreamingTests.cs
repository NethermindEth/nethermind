// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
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
using Nethermind.State.Flat.Migration;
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
/// Verifies a synced state by rebuilding its tries from flat, on a database that stores every trie node, one that stores
/// no storage leaf and a stub for each state leaf, and one that also stores no storage node with at most 16 slots under it.
/// </summary>
/// <remarks>
/// A corrupted state must be counted as the trie walk counts it on the same database, as the walk is what counts every
/// disagreement the rebuild finds.
/// </remarks>
[TestFixture(TrieNodeLayout.Full)]
[TestFixture(TrieNodeLayout.LeafElided)]
[TestFixture(TrieNodeLayout.Bucketed)]
[NonParallelizable] // The cache of nodes seen not to be buckets is process-wide.
public class FlatTrieVerifierStreamingTests(FlatTrieVerifierStreamingTests.TrieNodeLayout layout)
{
    public enum TrieNodeLayout
    {
        Full,
        LeafElided,
        Bucketed,
    }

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
        StorageTrieBuckets.ResetNotBucketCache();
        _db = new SnapshotableMemColumnsDb<FlatDbColumns>();
        BasePersistence.SetSlotEncoding(_db.GetColumnDb(FlatDbColumns.Metadata), BasePersistence.SlotEncodingRaw);
        _persistence = new RocksDbPersistence(_db, LimboLogs.Instance, NullTrieNodeLog.Instance);
    }

    [TearDown]
    public void TearDown() => _db.Dispose();

    [Test]
    public void Verify_CleanState_Succeeds()
    {
        SeedState(AccountCount, index => index == 0 ? LargeSlotCount : SlotCounts[index % SlotCounts.Length]);

        (bool isOk, FlatTrieVerifier.VerificationStats stats, TestLogger logger) = VerifyStreaming();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.True);
            Assert.That(stats, Is.EqualTo(new FlatTrieVerifier.VerificationStats(
                AccountCount: AccountCount, SlotCount: _slotCounts.Sum(), MismatchedAccount: 0, MismatchedSlot: 0,
                MissingInFlat: 0, MissingInTrie: 0, HashMismatches: 0, MissingTrieNodes: 0)));
            Assert.That(logger.GetSnapshot(), Has.Some.Contains("account ranges"), "the tries were rebuilt from flat");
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
    [TestCase(Corruption.FlatSlotChanged)]
    [TestCase(Corruption.FlatSlotAdded)]
    [TestCase(Corruption.FlatSlotRemoved)]
    [TestCase(Corruption.StorageNodeChanged)]
    [TestCase(Corruption.StorageNodeMissing)]
    [TestCase(Corruption.LargeStorageNodeChanged)]
    [TestCase(Corruption.LargeStorageNodeMissing)]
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
    /// A state trie corruption: the accounts are co-iterated with the trie, so the account and node counters equal the
    /// walk's. The storage of every flat account was verified already, while the walk skips the storage of an account it
    /// cannot match, so the slot count may be higher.
    /// </summary>
    [TestCase(Corruption.FlatAccountChanged)]
    [TestCase(Corruption.FlatAccountRemoved)]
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
            Assert.That(stats with { SlotCount = 0 }, Is.EqualTo(walkStats with { SlotCount = 0 }));
            Assert.That(stats.SlotCount, Is.GreaterThanOrEqualTo(walkStats.SlotCount));
            Assert.That(logger.GetSnapshot(), Has.Some.Contains("differs from the stored one"));
            AssertExpectedCounter(corruption, stats);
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
        FlatSlotChanged,
        FlatSlotAdded,
        FlatSlotRemoved,
        StorageNodeChanged,
        StorageNodeMissing,
        LargeStorageNodeChanged,
        LargeStorageNodeMissing,
        FlatAccountChanged,
        FlatAccountRemoved,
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
            case Corruption.FlatAccountChanged:
                WriteFlatAccount(_addresses[5], new Account(999, 999, _storageRoots[5], Keccak.OfAnEmptyString));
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
    /// reference instead of a value that differs, so a value check applies only to the layout that stores every node.
    /// </remarks>
    private void AssertExpectedCounter(Corruption corruption, FlatTrieVerifier.VerificationStats stats)
    {
        switch (corruption)
        {
            case Corruption.FlatSlotChanged when layout == TrieNodeLayout.Full:
                Assert.That(stats.MismatchedSlot, Is.EqualTo(1));
                break;
            case Corruption.FlatSlotAdded:
                Assert.That(stats.MissingInTrie, Is.GreaterThanOrEqualTo(1));
                break;
            case Corruption.FlatSlotRemoved when layout == TrieNodeLayout.Full:
                Assert.That(stats.MissingInFlat, Is.EqualTo(1));
                break;
            case Corruption.StorageNodeChanged or Corruption.LargeStorageNodeChanged or Corruption.StateNodeChanged:
                Assert.That(stats.HashMismatches, Is.GreaterThan(0));
                break;
            case Corruption.StorageNodeMissing or Corruption.LargeStorageNodeMissing or Corruption.StateNodeMissing:
                Assert.That(stats.MissingTrieNodes, Is.GreaterThan(0));
                break;
            case Corruption.FlatAccountChanged when layout == TrieNodeLayout.Full:
                Assert.That(stats.MismatchedAccount, Is.EqualTo(1));
                break;
            case Corruption.FlatAccountRemoved when layout == TrieNodeLayout.Full:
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
        StorageTrieBuckets.ResetNotBucketCache();
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader(ReaderFlags.Sync);
        using IPersistence.IPersistenceReader trieReader = _persistence.CreateReader(ReaderFlags.Sync | ReaderFlags.FullScan);
        FlatTrieVerifier verifier = new(LimboLogs.Instance);
        bool isOk = verifier.Verify(reader, new ReaderTrieStore(trieReader, null), _stateRoot, CancellationToken.None);
        return (isOk, verifier.Stats);
    }

    private void SeedState(int accounts, Func<int, int> slotCount)
    {
        _addresses = new Address[accounts];
        _slotCounts = new int[accounts];
        _storageRoots = new Hash256[accounts];
        List<(TreePath Path, byte[] Rlp)> stateNodes = [];
        List<(ValueHash256 Address, TreePath Path, byte[] Rlp)> storageNodes = [];

        using (IPersistence.IPersistenceReader syncReader = _persistence.CreateReader(ReaderFlags.Sync))
        using (IPersistence.IWriteBatch innerBatch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            NodeCapturingBatch batch = new(innerBatch, stateNodes, storageNodes);
            StateTree stateTree = new(new PersistenceTrieStoreAdapter(syncReader, batch, enableDoubleWriteCheck: false), LimboLogs.Instance);
            for (int index = 0; index < accounts; index++)
            {
                Address address = new(Keccak.Compute(index.ToString()).Bytes[..Address.Size]);
                Hash256 addressHash = Keccak.Compute(address.Bytes);
                _addresses[index] = address;
                _slotCounts[index] = slotCount(index);

                StorageTree storageTree = new(new PersistenceStorageTrieStoreAdapter(syncReader, batch, addressHash, enableDoubleWriteCheck: false), LimboLogs.Instance);
                for (int slot = 0; slot < _slotCounts[index]; slot++)
                {
                    UInt256 value = SlotValue(index, slot);
                    storageTree.Set((UInt256)slot, value.ToBigEndian().WithoutLeadingZeros());
                    batch.SetStorage(address, (UInt256)slot, value);
                }

                storageTree.Commit();
                _storageRoots[index] = storageTree.RootHash;
                Account account = new((ulong)index, (UInt256)(index + 1), storageTree.RootHash, Keccak.OfAnEmptyString);
                stateTree.Set(address, account);
                batch.SetAccount(address, account);
            }

            stateTree.Commit();
            _stateRoot = stateTree.RootHash;
        }

        if (layout == TrieNodeLayout.Full)
        {
            foreach ((TreePath path, byte[] rlp) in stateNodes) WriteStateNode(path, rlp);
            foreach ((ValueHash256 address, TreePath path, byte[] rlp) in storageNodes) WriteStorageNode(address, path, rlp);
        }
        else if (layout == TrieNodeLayout.Bucketed)
        {
            new StorageTrieBucketizer(_db, new FlatDbConfig { Layout = FlatLayout.Flat }, LimboLogs.Instance).Run();
        }

        StorageTrieBuckets.ResetNotBucketCache();
    }

    private static UInt256 SlotValue(int account, int slot) => (UInt256)(account * 100_000 + slot + 1);

    private static ValueHash256 SlotKey(UInt256 slot)
    {
        ValueHash256 key = ValueKeccak.Zero;
        StorageTree.ComputeKeyWithLookup(slot, ref key);
        return key;
    }

    private static byte[] StorageKey(Address address, UInt256 slot)
    {
        ValueHash256 addressHash = ValueKeccak.Compute(address.Bytes);
        byte[] key = new byte[52];
        addressHash.Bytes[..4].CopyTo(key);
        SlotKey(slot).Bytes.CopyTo(key.AsSpan(4));
        addressHash.Bytes[4..20].CopyTo(key.AsSpan(36));
        return key;
    }

    private byte[] ReadFlatSlot(Address address, UInt256 slot) => _db.GetColumnDb(FlatDbColumns.Storage).Get(StorageKey(address, slot))!;

    private void WriteFlatSlot(Address address, UInt256 slot, byte[]? value)
    {
        IDb storage = _db.GetColumnDb(FlatDbColumns.Storage);
        if (value is null) storage.Remove(StorageKey(address, slot));
        else storage.PutSpan(StorageKey(address, slot), value);
    }

    private void WriteFlatAccount(Address address, Account? account)
    {
        IDb accounts = _db.GetColumnDb(FlatDbColumns.Account);
        byte[] key = ValueKeccak.Compute(address.Bytes).Bytes[..20].ToArray();
        if (account is null) accounts.Remove(key);
        else accounts.PutSpan(key, AccountDecoder.Slim.Encode(account));
    }

    /// <summary>
    /// A child of the storage root stored as a branch with more slots under it than a bucket holds, so no layout
    /// rebuilds it from flat; <paramref name="skip"/> picks a later one.
    /// </summary>
    private TreePath StoredChild(Address address, int skip)
    {
        int slots = _slotCounts[Array.IndexOf(_addresses, address)];
        ValueHash256 addressHash = ValueKeccak.Compute(address.Bytes);
        IDb column = _db.GetColumnDb(FlatDbColumns.StorageNodes);
        return Enumerable.Range(0, 16).Select(i => TreePath.Empty.Append(i))
            .Where(path => SlotsUnder(path, slots) > StorageTrieBuckets.MaxSlots
                && column.Get(StorageNodeKey(addressHash, path)) is { } rlp && !StorageLeafElision.IsLeaf(rlp))
            .Skip(skip).First();
    }

    private static int SlotsUnder(TreePath path, int slots) =>
        Enumerable.Range(0, slots).Count(slot => new TreePath(SlotKey((UInt256)slot), 64).Truncate(path.Length) == path);

    private TreePath StoredStateChild(int skip)
    {
        IDb column = _db.GetColumnDb(FlatDbColumns.StateTopNodes);
        return Enumerable.Range(0, 16).Select(i => TreePath.Empty.Append(i))
            .Where(path => column.Get(StateNodeKey(path)) is { } rlp && !StorageLeafElision.IsLeaf(rlp) && !StateLeafElision.IsStub(rlp))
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

    /// <summary>Collects every trie node written, so a database that stores them all can be made after the batch.</summary>
    private sealed class NodeCapturingBatch(
        IPersistence.IWriteBatch inner,
        List<(TreePath Path, byte[] Rlp)> stateNodes,
        List<(ValueHash256 Address, TreePath Path, byte[] Rlp)> storageNodes) : IPersistence.IWriteBatch
    {
        public void SetStateTrieNode(in TreePath path, scoped ReadOnlySpan<byte> rlp)
        {
            stateNodes.Add((path, rlp.ToArray()));
            inner.SetStateTrieNode(path, rlp);
        }

        public void SetStorageTrieNode(in ValueHash256 address, in TreePath path, scoped ReadOnlySpan<byte> rlp)
        {
            storageNodes.Add((address, path, rlp.ToArray()));
            inner.SetStorageTrieNode(address, path, rlp);
        }

        public void SelfDestruct(Address addr) => inner.SelfDestruct(addr);
        public void SetAccount(Address addr, Account? account) => inner.SetAccount(addr, account);
        public void SetStorage(Address addr, in UInt256 slot, in UInt256? value) => inner.SetStorage(addr, slot, value);
        public void SetStorageRawEncoded(in ValueHash256 addrHash, in ValueHash256 slotHash, scoped ReadOnlySpan<byte> rlpValue) => inner.SetStorageRawEncoded(addrHash, slotHash, rlpValue);
        public void SetAccountRaw(in ValueHash256 addrHash, in AccountStruct account) => inner.SetAccountRaw(addrHash, account);
        public void DeleteAccountRange(in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteAccountRange(fromPath, toPath);
        public void DeleteStorageRange(in ValueHash256 addressHash, in ValueHash256 fromPath, in ValueHash256 toPath) => inner.DeleteStorageRange(addressHash, fromPath, toPath);
        public void SelfDestructRange(in ValueHash256 fromPath, in ValueHash256 toPath, in ValueHash256? keptAccount) => inner.SelfDestructRange(fromPath, toPath, keptAccount);
        public void DeleteStateTrieNodeRange(in ValueHash256 from, in ValueHash256 to) => inner.DeleteStateTrieNodeRange(from, to);
        public void DeleteStorageTrieNodeRange(in ValueHash256 addressHash, in ValueHash256 from, in ValueHash256 to) => inner.DeleteStorageTrieNodeRange(addressHash, from, to);
        public void SetMigrationCursor(in MigrationCursor? cursor) => inner.SetMigrationCursor(cursor);
        public void Dispose() { }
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
