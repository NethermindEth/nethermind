// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Collections;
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
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

/// <summary>
/// Tests for FlatTrieVerifier which handles both hashed mode (single-pass co-iteration)
/// and preimage mode (two-pass verification).
/// </summary>
[TestFixture(FlatLayout.Flat)]
[TestFixture(FlatLayout.PreimageFlatV1)]
[TestFixture(FlatLayout.PreimageFlat)]
public class FlatTrieVerifierTests(FlatLayout layout)
{
    private bool IsPreimage => layout is FlatLayout.PreimageFlatV1 or FlatLayout.PreimageFlat;

    private static readonly AccountDecoder SlimAccountDecoder = AccountDecoder.Slim;
    private MemDb _trieDb = null!;
    private RawScopedTrieStore _trieStore = null!;
    private StateTree _stateTree = null!;
    private ILogManager _logManager = null!;
    private SnapshotableMemColumnsDb<FlatDbColumns> _columnsDb = null!;
    private IPersistence _persistence = null!;

    [SetUp]
    public void SetUp()
    {
        _trieDb = new MemDb();
        _trieStore = new RawScopedTrieStore(_trieDb);
        _stateTree = new StateTree(_trieStore, LimboLogs.Instance);
        _logManager = LimboLogs.Instance;

        _columnsDb = new SnapshotableMemColumnsDb<FlatDbColumns>();
        _persistence = CreatePersistence(_columnsDb);
    }

    private IPersistence CreatePersistence(SnapshotableMemColumnsDb<FlatDbColumns> columnsDb)
    {
        // These tests seed the Storage column with raw (un-wrapped) bytes after the persistence is built,
        // so slot-presence detection can't kick in — pin the raw encoding up front.
        BasePersistence.SetSlotEncoding(columnsDb.GetColumnDb(FlatDbColumns.Metadata), BasePersistence.SlotEncodingRaw);
        return IsPreimage
            ? new PreimageRocksdbPersistence(columnsDb, _logManager, layout, NullTrieNodeLog.Instance)
            : new RocksDbPersistence(columnsDb, _logManager, NullTrieNodeLog.Instance, SnapSstIngestion.Disabled);
    }

    /// <summary>
    /// A sweep of an empty state on the same verifier succeeds only if no mismatch, missing-entry or storage-trie hash
    /// count of an earlier sweep is left. The account and slot totals do not enter the result, so this does not check them.
    /// </summary>
    private void AssertCleanSweepSucceeds(FlatTrieVerifier verifier)
    {
        using SnapshotableMemColumnsDb<FlatDbColumns> emptyDb = new();
        using IPersistence.IPersistenceReader reader = CreatePersistence(emptyDb).CreateReader();
        Assert.That(verifier.Verify(reader, _trieStore, Keccak.EmptyTreeHash, CancellationToken.None), Is.True, "a clean sweep on the same verifier");
    }

    [TearDown]
    public void TearDown()
    {
        _trieDb.Dispose();
        _columnsDb.Dispose();
    }

    private StateId GetCurrentState()
    {
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        return reader.CurrentState;
    }

    private void WriteAccountToFlat(Address address, Account account, StateId toState)
    {
        StateId fromState = GetCurrentState();
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(fromState, toState, WriteFlags.DisableWAL);
        batch.SetAccount(address, account);
    }

    private void WriteAccountsToFlat((Address address, Account account)[] accounts, StateId toState)
    {
        StateId fromState = GetCurrentState();
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(fromState, toState, WriteFlags.DisableWAL);
        foreach ((Address address, Account account) in accounts)
        {
            batch.SetAccount(address, account);
        }
    }

    private void WriteStorageDirectToDb(Address address, UInt256 slot, byte[] value)
    {
        IDb storageDb = _columnsDb.GetColumnDb(FlatDbColumns.Storage);

        ValueHash256 addrHash;
        ValueHash256 slotHash;

        if (IsPreimage)
        {
            addrHash = CreatePreimageAddressKey(address);
            slotHash = ValueKeccak.Zero;
            slot.ToBigEndian(slotHash.BytesAsSpan);
        }
        else
        {
            addrHash = ValueKeccak.Compute(address.Bytes);
            Span<byte> slotBytes = stackalloc byte[32];
            slot.ToBigEndian(slotBytes);
            slotHash = ValueKeccak.Compute(slotBytes);
        }

        byte[] storageKey = new byte[52];
        if (layout == FlatLayout.PreimageFlat)
        {
            addrHash.Bytes[..20].CopyTo(storageKey.AsSpan()[..20]);
            slotHash.Bytes.CopyTo(storageKey.AsSpan()[20..52]);
        }
        else
        {
            addrHash.Bytes[..4].CopyTo(storageKey.AsSpan()[..4]);
            slotHash.Bytes.CopyTo(storageKey.AsSpan()[4..36]);
            addrHash.Bytes[4..20].CopyTo(storageKey.AsSpan()[36..52]);
        }

        storageDb.PutSpan(storageKey, ((ReadOnlySpan<byte>)value).WithoutLeadingZeros());
    }

    private void CorruptAccountInFlat(Address address, Account corruptedAccount)
    {
        IDb accountDb = _columnsDb.GetColumnDb(FlatDbColumns.Account);
        ValueHash256 addrKey = IsPreimage
            ? CreatePreimageAddressKey(address)
            : ValueKeccak.Compute(address.Bytes);

        using ArrayPoolSpan<byte> stream = SlimAccountDecoder.EncodeToArrayPoolSpan(corruptedAccount);
        accountDb.PutSpan(addrKey.BytesAsSpan[..20], (ReadOnlySpan<byte>)stream);
    }

    private static ValueHash256 CreatePreimageAddressKey(Address address)
    {
        ValueHash256 fakeHash = ValueKeccak.Zero;
        address.Bytes.CopyTo(fakeHash.BytesAsSpan);
        return fakeHash;
    }

    private static void AssertAccountStats(FlatTrieVerifier verifier, long accountCount, long mismatched, long missingInFlat, long missingInTrie)
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(accountCount));
            Assert.That(verifier.Stats.MismatchedAccount, Is.EqualTo(mismatched));
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(missingInFlat));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(missingInTrie));
        }
    }

    private StorageTree CreateStorageTree(Address address, (UInt256 slot, byte[] value)[] slots)
    {
        Hash256 addressHash = Keccak.Compute(address.Bytes);
        IScopedTrieStore storageTrieStore = (IScopedTrieStore)_trieStore.GetStorageTrieNodeResolver(addressHash);
        StorageTree storageTree = new(storageTrieStore, _logManager);

        foreach ((UInt256 slot, byte[] value) in slots)
        {
            storageTree.Set(slot, value);
        }
        storageTree.Commit();
        return storageTree;
    }

    private (Hash256 StateRoot, Hash256 CodeHash, byte[] Code) SeedContractState()
    {
        byte[] code = [1, 2, 3];
        Hash256 codeHash = Keccak.Compute(code);
        Account account = new(1, 100, Keccak.EmptyTreeHash, codeHash);

        using IPersistence.IPersistenceReader syncReader = _persistence.CreateReader(ReaderFlags.Sync);
        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
        StateTree stateTree = new(new PersistenceTrieStoreAdapter(syncReader, batch, enableDoubleWriteCheck: false), _logManager);
        stateTree.Set(TestItem.AddressA, account);
        stateTree.Commit();
        batch.SetAccount(TestItem.AddressA, account);
        return (stateTree.RootHash, codeHash, code);
    }

    [Test]
    public void Verify_EmptyState_Succeeds()
    {
        Hash256 stateRoot = Keccak.EmptyTreeHash;

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        AssertAccountStats(verifier, accountCount: 0, mismatched: 0, missingInFlat: 0, missingInTrie: 0);
    }

    [Test]
    public void Verify_SingleAccount_Matches()
    {
        Address address = TestItem.AddressA;
        Account account = new(1, 100);

        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountToFlat(address, account, toState);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        AssertAccountStats(verifier, accountCount: 1, mismatched: 0, missingInFlat: 0, missingInTrie: 0);
    }

    [Test]
    public void Verify_MultipleAccounts_AllMatch()
    {
        Address addressA = TestItem.AddressA;
        Address addressB = TestItem.AddressB;
        Address addressC = TestItem.AddressC;

        Account accountA = new(1, 100);
        Account accountB = new(2, 200);
        Account accountC = new(3, 300);

        _stateTree.Set(addressA, accountA);
        _stateTree.Set(addressB, accountB);
        _stateTree.Set(addressC, accountC);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountsToFlat([(addressA, accountA), (addressB, accountB), (addressC, accountC)], toState);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        AssertAccountStats(verifier, accountCount: 3, mismatched: 0, missingInFlat: 0, missingInTrie: 0);
    }

    [Test]
    public void Verify_AccountsAtAddressRangeEdges_Match()
    {
        // Edges of the preimage key range; the all-0xFF address sits on the iterator's exclusive upper bound.
        (Address address, Account account)[] accounts =
        [
            (new Address("0x0000000000000000000000000000000000000000"), new Account(1, 100)),
            (new Address("0xfffffffffffffffffffffffffffffffffffffffe"), new Account(2, 200)),
            (new Address("0xffffffffffffffffffffffffffffffffffffffff"), new Account(3, 300)),
        ];
        foreach ((Address address, Account account) in accounts) _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        WriteAccountsToFlat(accounts, new StateId(1, stateRoot));

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        AssertAccountStats(verifier, accountCount: 3, mismatched: 0, missingInFlat: 0, missingInTrie: 0);
    }

    [TestCase(1UL, 100UL, 1UL, 200UL, Description = "Mismatched balance")]
    [TestCase(5UL, 100UL, 10UL, 100UL, Description = "Mismatched nonce")]
    public void Verify_MismatchedAccount_DetectsMismatch(ulong trieNonce, ulong trieBalance, ulong flatNonce, ulong flatBalance)
    {
        Address address = TestItem.AddressA;
        Account trieAccount = new(trieNonce, trieBalance);
        Account flatAccount = new(flatNonce, flatBalance);

        _stateTree.Set(address, trieAccount);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountToFlat(address, trieAccount, toState);
        CorruptAccountInFlat(address, flatAccount);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(1));
            Assert.That(verifier.Stats.MismatchedAccount, Is.EqualTo(1));
        }
    }

    [Test]
    public void Verify_AccountInTrieNotInFlat_DetectsMissingInFlat()
    {
        Address address = TestItem.AddressA;
        Account account = new(1, 100);

        // Add to trie but not to flat
        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(1));
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(1));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(0));
        }

        AssertCleanSweepSucceeds(verifier);
    }

    [Test]
    public void Verify_AccountInFlatNotInTrie_DetectsMissingInTrie()
    {
        Address address = TestItem.AddressA;
        Account account = new(1, 100);

        // Empty trie
        Hash256 stateRoot = Keccak.EmptyTreeHash;

        // Add to flat only
        StateId toState = new(1, stateRoot);
        WriteAccountToFlat(address, account, toState);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(1));
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(1));
        }

        AssertCleanSweepSucceeds(verifier);
    }

    [Test]
    public void Verify_FlatHasExtraAccounts_ReportsMissing()
    {
        // Trie has 2 accounts, flat has 3 (1 extra)
        Address addressA = TestItem.AddressA;
        Address addressB = TestItem.AddressB;
        Address addressExtra = TestItem.AddressC;

        Account accountA = new(1, 100);
        Account accountB = new(2, 200);
        Account accountExtra = new(3, 300);

        _stateTree.Set(addressA, accountA);
        _stateTree.Set(addressB, accountB);
        // Note: addressExtra NOT added to trie
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountsToFlat([(addressA, accountA), (addressB, accountB), (addressExtra, accountExtra)], toState);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(3));
            Assert.That(verifier.Stats.MismatchedAccount, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(1));
        }
    }

    [Test]
    public void Verify_Storage_AllMatch()
    {
        Address address = TestItem.AddressA;
        StorageTree storageTree = CreateStorageTree(address, [((UInt256)1, [0x11]), ((UInt256)2, [0x22])]);
        Account account = new(1, 100, storageTree.RootHash, Keccak.Compute([1]));

        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountToFlat(address, account, toState);
        WriteStorageDirectToDb(address, 1, [0x11]);
        WriteStorageDirectToDb(address, 2, [0x22]);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(1));
            Assert.That(verifier.Stats.SlotCount, Is.EqualTo(2));
            Assert.That(verifier.Stats.MismatchedAccount, Is.EqualTo(0));
            Assert.That(verifier.Stats.MismatchedSlot, Is.EqualTo(0));
        }
    }

    [Test]
    public void Verify_Storage_Mismatch()
    {
        Address address = TestItem.AddressA;
        StorageTree storageTree = CreateStorageTree(address, [((UInt256)1, [0x11])]);
        Account account = new(1, 100, storageTree.RootHash, Keccak.Compute([1]));

        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountToFlat(address, account, toState);
        WriteStorageDirectToDb(address, 1, [0xFF]); // Wrong value

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(1));
            Assert.That(verifier.Stats.SlotCount, Is.EqualTo(1));
            Assert.That(verifier.Stats.MismatchedSlot, Is.EqualTo(1));
        }
    }

    [Test]
    public void Verify_AgainAfterTheFlatStateIsCorrected_CountsFromZero()
    {
        // The node keeps one verifier, so a retry must not report the mismatches of the run before it.
        Address address = TestItem.AddressA;
        StorageTree storageTree = CreateStorageTree(address, [((UInt256)1, [0x11])]);
        Account account = new(1, 100, storageTree.RootHash, Keccak.Compute([1]));

        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        WriteAccountToFlat(address, account, new StateId(1, stateRoot));
        CorruptAccountInFlat(address, new Account(1, 200, storageTree.RootHash, Keccak.Compute([1])));
        WriteStorageDirectToDb(address, 1, [0xFF]);

        FlatTrieVerifier verifier = new(_logManager);
        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
        {
            Assert.That(verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None), Is.False);
        }

        // Make flat agree with the trie again.
        CorruptAccountInFlat(address, account);
        WriteStorageDirectToDb(address, 1, [0x11]);

        using IPersistence.IPersistenceReader correctedReader = _persistence.CreateReader();
        bool isOkAgain = verifier.Verify(correctedReader, _trieStore, stateRoot, CancellationToken.None);
        FlatTrieVerifier freshVerifier = new(_logManager);
        bool isOkFresh = freshVerifier.Verify(correctedReader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOkFresh, Is.True, "the corrected state verifies on a fresh verifier");
            Assert.That(isOkAgain, Is.True);
            Assert.That(verifier.Stats, Is.EqualTo(freshVerifier.Stats));
        }
    }

    [TestCase(false, Description = "Stale account trie node")]
    [TestCase(true, Description = "Stale storage trie node")]
    public void Verify_TrieNodeRlpNotMatchingHash_Fails(bool inStorageTrie)
    {
        Address address = TestItem.AddressA;
        StorageTree storageTree = CreateStorageTree(address, [((UInt256)1, [0x11])]);
        Hash256 storageRoot = storageTree.RootHash;
        Account account = new(1, 100, storageRoot, Keccak.Compute([1]));

        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        WriteAccountToFlat(address, account, new StateId(1, stateRoot));
        WriteStorageDirectToDb(address, 1, [0x11]);

        // Store an edited root's RLP under the original root hash and make flat agree with the edit,
        // so only the hash check can tell the node is stale.
        NodeStorage nodeStorage = new(_trieDb);
        if (inStorageTrie)
        {
            storageTree.Set((UInt256)1, [0x22]);
            storageTree.Commit();
            Hash256 addressHash = Keccak.Compute(address.Bytes);
            nodeStorage.Set(addressHash, TreePath.Empty, storageRoot, nodeStorage.Get(addressHash, TreePath.Empty, storageTree.RootHash));
            WriteStorageDirectToDb(address, 1, [0x22]);
        }
        else
        {
            Account editedAccount = new(1, 200, storageRoot, Keccak.Compute([1]));
            _stateTree.Set(address, editedAccount);
            _stateTree.Commit();
            nodeStorage.Set(null, TreePath.Empty, stateRoot, nodeStorage.Get(null, TreePath.Empty, _stateTree.RootHash));
            CorruptAccountInFlat(address, editedAccount);
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        bool isOk = verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(verifier.Stats with { HashMismatches = 0 }, Is.EqualTo(new FlatTrieVerifier.VerificationStats(
                AccountCount: 1, SlotCount: 1, MismatchedAccount: 0, MismatchedSlot: 0, MissingInFlat: 0, MissingInTrie: 0, HashMismatches: 0, MissingTrieNodes: 0)));
            Assert.That(verifier.Stats.HashMismatches, Is.GreaterThan(0));
        }

        AssertCleanSweepSucceeds(verifier);
    }

    // Enough slots that the root and all 16 children are full branches, triggering the partitioned path.
    private const int LargeStorageSlotCount = 4096;

    private static (UInt256 slot, byte[] value)[] CreateLargeStorageSlots(int count = LargeStorageSlotCount)
    {
        (UInt256 slot, byte[] value)[] slots = new (UInt256, byte[])[count];
        for (int i = 0; i < slots.Length; i++)
        {
            slots[i] = ((UInt256)i, [(byte)(i % 255 + 1)]);
        }
        return slots;
    }

    private Hash256 SetUpLargeStorageAccount(Address address, (UInt256 slot, byte[] value)[] slots)
    {
        StorageTree storageTree = CreateStorageTree(address, slots);
        Account account = new(1, 100, storageTree.RootHash, Keccak.Compute([1]));

        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        WriteAccountToFlat(address, account, new StateId(1, stateRoot));
        return stateRoot;
    }

    [TestCase(4, ExpectedResult = false)]
    [TestCase(512, ExpectedResult = false)]
    [TestCase(LargeStorageSlotCount, ExpectedResult = true)]
    public bool ShouldSplitStorage_SplitsOnlyLargeTries(int slotCount)
    {
        Address address = TestItem.AddressA;
        StorageTree storageTree = CreateStorageTree(address, CreateLargeStorageSlots(slotCount));
        IScopedTrieStore storageTrieStore = (IScopedTrieStore)_trieStore.GetStorageTrieNodeResolver(Keccak.Compute(address.Bytes));
        return FlatTrieVerifier.ShouldSplitStorage(storageTrieStore, storageTree.RootHash);
    }

    [Test]
    public void Verify_Storage_LargeTrie_AllMatch()
    {
        Address address = TestItem.AddressA;
        (UInt256 slot, byte[] value)[] slots = CreateLargeStorageSlots();
        Hash256 stateRoot = SetUpLargeStorageAccount(address, slots);
        foreach ((UInt256 slot, byte[] value) in slots)
        {
            WriteStorageDirectToDb(address, slot, value);
        }

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(1));
            // Exact count also guards against double-counting at partition boundaries
            Assert.That(verifier.Stats.SlotCount, Is.EqualTo(LargeStorageSlotCount));
            Assert.That(verifier.Stats.MismatchedSlot, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(0));
        }
    }

    [Test]
    public void Verify_Storage_LargeTrie_DetectsIssues([Values] bool spillPreimageSlotsToDisk)
    {
        Address address = TestItem.AddressA;
        (UInt256 slot, byte[] value)[] slots = CreateLargeStorageSlots();
        Hash256 stateRoot = SetUpLargeStorageAccount(address, slots);
        // Slot 0 omitted from flat -> missing in flat
        for (int i = 1; i < slots.Length; i++)
        {
            WriteStorageDirectToDb(address, slots[i].slot, slots[i].value);
        }
        WriteStorageDirectToDb(address, slots[1].slot, [0xFF]); // Wrong value -> mismatched
        WriteStorageDirectToDb(address, LargeStorageSlotCount, [0xAB]); // Not in trie -> missing in trie

        // Hashed mode logs from concurrent partitions, which TestLogger does not support.
        TestLogger testLogger = new();
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(IsPreimage ? new OneLoggerLogManager(new ILogger(testLogger)) : _logManager)
        {
            PreimageSlotsInMemory = spillPreimageSlotsToDisk ? 64 : int.MaxValue
        };
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.SlotCount, Is.EqualTo(LargeStorageSlotCount + 1));
            Assert.That(verifier.Stats.MismatchedSlot, Is.EqualTo(1));
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(1));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(1));
            if (IsPreimage)
            {
                Assert.That(testLogger.LogList, Has.One.StartsWith("Storage slot in trie not in flat"));
                Assert.That(testLogger.LogList, Has.One.StartsWith("Storage slot in flat not in trie").And.EndsWith($"Slot: {new ValueHash256(((UInt256)LargeStorageSlotCount).ToBigEndian())}"));
            }
        }
    }

    [Test]
    public void Verify_EmptyStorageRoot_DetectsOrphanedFlatStorage()
    {
        Address address = TestItem.AddressA;
        // Account with EmptyTreeHash storage root (e.g. after self-destruct)
        Account account = new(1, 0, Keccak.EmptyTreeHash, Keccak.OfAnEmptyString);

        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountToFlat(address, account, toState);

        // Inject stale storage entries that should not exist
        WriteStorageDirectToDb(address, 0, [0x01, 0x15, 0xe8]);
        WriteStorageDirectToDb(address, 1, [0xab, 0xcd]);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(1));
            Assert.That(verifier.Stats.MismatchedAccount, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(2), "Should detect 2 orphaned flat storage entries");
        }
    }

    [Test]
    public void Verify_MixedScenario_DetectsAllIssues()
    {
        // Account A: in both, matches
        Address addressA = TestItem.AddressA;
        Account accountA = new(1, 100);

        // Account B: in trie only (missing in flat)
        Address addressB = TestItem.AddressB;
        Account accountB = new(2, 200);

        // Account C: mismatched
        Address addressC = TestItem.AddressC;
        Account trieAccountC = new(3, 300);
        Account flatAccountC = new(3, 999);

        _stateTree.Set(addressA, accountA);
        _stateTree.Set(addressB, accountB);
        _stateTree.Set(addressC, trieAccountC);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        StateId toState = new(1, stateRoot);
        WriteAccountsToFlat([(addressA, accountA), (addressC, trieAccountC)], toState);
        // Note: addressB not added to flat
        CorruptAccountInFlat(addressC, flatAccountC);

        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        verifier.Verify(reader, _trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.EqualTo(3));
            Assert.That(verifier.Stats.MismatchedAccount, Is.EqualTo(1)); // Account C mismatched
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(1)); // Account B missing in flat
        }
    }

    private const int StaleScenarioEntryCount = 64;

    private static byte[] ValueAt(int i) => [(byte)(i + 1)];

    /// <summary>Loads the hashed child at <paramref name="nibble"/> of the root, as a parent references it.</summary>
    private static (TreePath path, byte[] rlp) LoadRootChild(IScopedTrieStore store, Hash256 root, int nibble)
    {
        TrieNode rootNode = store.FindCachedOrUnknown(TreePath.Empty, root);
        rootNode.ResolveNode(store, TreePath.Empty);
        Hash256 childHash = rootNode.GetChildHash(nibble) ?? throw new InvalidOperationException($"Root child {nibble} is not a hashed node.");
        TreePath childPath = TreePath.Empty.Append(nibble);
        return (childPath, store.LoadRlp(childPath, childHash)!);
    }

    private static int FirstNibble(in ValueHash256 key) => key.Bytes[0] >> 4;

    private static ValueHash256 SlotKey(UInt256 slot) => ValueKeccak.Compute(slot.ToBigEndian());

    /// <summary>
    /// A storage trie whose node under the root was persisted from an older version: the parent references the current
    /// child hash while the stored node hashes to the old one. Flat holds the old values, so every leaf reachable
    /// through the stale node matches flat and the hash link is the only inconsistency.
    /// </summary>
    [Test]
    public void Verify_StaleStorageTrieNode_ReportsInvalid([Values] bool servedFromCache)
    {
        Address address = TestItem.AddressA;
        Hash256 addressHash = Keccak.Compute(address.Bytes);
        IScopedTrieStore storageStore = (IScopedTrieStore)_trieStore.GetStorageTrieNodeResolver(addressHash);

        (UInt256 slot, byte[] value)[] slots = new (UInt256, byte[])[StaleScenarioEntryCount];
        for (int i = 0; i < slots.Length; i++) slots[i] = ((UInt256)i, ValueAt(i));
        StorageTree storageTree = CreateStorageTree(address, slots);

        int nibble = FirstNibble(SlotKey(0));
        (TreePath stalePath, byte[] staleRlp) = LoadRootChild(storageStore, storageTree.RootHash, nibble);

        storageTree.Set(0, [0xEE]);
        storageTree.Commit();
        Assert.That(LoadRootChild(storageStore, storageTree.RootHash, nibble).rlp, Is.Not.EqualTo(staleRlp));

        Account account = new(1, 100, storageTree.RootHash, Keccak.Compute([1]));
        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        WriteAccountToFlat(address, account, new StateId(1, stateRoot));
        foreach ((UInt256 slot, byte[] value) in slots) WriteStorageDirectToDb(address, slot, value);

        StaleNodeTrieStore trieStore = new(_trieStore, null, addressHash, stalePath, staleRlp, servedFromCache);
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        bool isOk = verifier.Verify(reader, trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(verifier.Stats.HashMismatches, Is.GreaterThan(0));
            Assert.That(verifier.Stats.SlotCount, Is.EqualTo(StaleScenarioEntryCount));
            Assert.That(verifier.Stats.MismatchedSlot, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(0));
        }
    }

    /// <inheritdoc cref="Verify_StaleStorageTrieNode_ReportsInvalid"/>
    [Test]
    public void Verify_StaleAccountTrieNode_ReportsInvalid([Values] bool servedFromCache)
    {
        (Address address, Account account)[] accounts = new (Address, Account)[StaleScenarioEntryCount];
        for (int i = 0; i < accounts.Length; i++)
        {
            accounts[i] = (TestItem.Addresses[i], new Account((ulong)i, (UInt256)(i + 1)));
            _stateTree.Set(accounts[i].address, accounts[i].account);
        }
        _stateTree.Commit();

        int nibble = FirstNibble(ValueKeccak.Compute(accounts[0].address.Bytes));
        (TreePath stalePath, byte[] staleRlp) = LoadRootChild(_trieStore, _stateTree.RootHash, nibble);

        _stateTree.Set(accounts[0].address, new Account(0, 999));
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        WriteAccountsToFlat(accounts, new StateId(1, stateRoot));

        StaleNodeTrieStore trieStore = new(_trieStore, null, null, stalePath, staleRlp, servedFromCache);
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        bool isOk = verifier.Verify(reader, trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(verifier.Stats.HashMismatches, Is.GreaterThan(0));
        }
        AssertAccountStats(verifier, accountCount: StaleScenarioEntryCount, mismatched: 0, missingInFlat: 0, missingInTrie: 0);
    }

    /// <summary>
    /// Before finalization, snap/heal data sits in persistence while its state pointer is still unset, so verifying the
    /// pivot must walk the persisted trie from the pivot root rather than the (empty) current persisted state.
    /// </summary>
    [Test]
    public void Verify_SyncedStateBeforeFinalization_VerifiesPersistedTrieFromPivotRoot([Values] bool withStaleNode)
    {
        Address address = TestItem.AddressA;
        Hash256 addressHash = Keccak.Compute(address.Bytes);
        int nibble = FirstNibble(SlotKey(0));

        // Same slots with slot 0 changed: its node under the root is the stale version of the synced one.
        IScopedTrieStore oldStorageStore = (IScopedTrieStore)_trieStore.GetStorageTrieNodeResolver(addressHash);
        (UInt256 slot, byte[] value)[] oldSlots = new (UInt256, byte[])[StaleScenarioEntryCount];
        for (int i = 0; i < oldSlots.Length; i++) oldSlots[i] = ((UInt256)i, i == 0 ? [0xEE] : ValueAt(i));
        StorageTree oldStorageTree = CreateStorageTree(address, oldSlots);
        (TreePath stalePath, byte[] staleRlp) = LoadRootChild(oldStorageStore, oldStorageTree.RootHash, nibble);

        Hash256 stateRoot;
        using (IPersistence.IPersistenceReader syncReader = _persistence.CreateReader(ReaderFlags.Sync))
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            StorageTree storageTree = new(new PersistenceStorageTrieStoreAdapter(syncReader, batch, addressHash, enableDoubleWriteCheck: false), _logManager);
            for (int i = 0; i < StaleScenarioEntryCount; i++)
            {
                storageTree.Set((UInt256)i, ValueAt(i));
                batch.SetStorage(address, (UInt256)i, (UInt256)(i + 1));
            }
            storageTree.Commit();

            Account account = new(1, 100, storageTree.RootHash, Keccak.OfAnEmptyString);
            StateTree stateTree = new(new PersistenceTrieStoreAdapter(syncReader, batch, enableDoubleWriteCheck: false), _logManager);
            stateTree.Set(address, account);
            stateTree.Commit();
            batch.SetAccount(address, account);
            stateRoot = stateTree.RootHash;
        }

        if (withStaleNode)
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            batch.SetStorageTrieNode(addressHash, stalePath, staleRlp);
        }

        Assert.That(GetCurrentState(), Is.EqualTo(StateId.PreGenesis));

        string scratch = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject;
            FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, _logManager, scratch);
            bool isOk = verifier.VerifySyncedState(pivot, CancellationToken.None);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(isOk, Is.EqualTo(!withStaleNode));
                Assert.That(verifier.Stats.HashMismatches, withStaleNode ? Is.GreaterThan(0) : Is.Zero);
            }
            AssertAccountStats(verifier, accountCount: 1, mismatched: 0, missingInFlat: 0, missingInTrie: 0);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [TestCase(CodeVerificationCase.Missing, ExpectedResult = false)]
    [TestCase(CodeVerificationCase.Mismatched, ExpectedResult = false)]
    [TestCase(CodeVerificationCase.Valid, ExpectedResult = true)]
    public bool VerifySyncedState_VerifiesContractCode(CodeVerificationCase verificationCase)
    {
        (Hash256 stateRoot, Hash256 codeHash, byte[] code) = SeedContractState();

        using MemDb codeDb = new();
        if (verificationCase is CodeVerificationCase.Valid)
        {
            codeDb[codeHash.Bytes] = code;
        }
        else if (verificationCase is CodeVerificationCase.Mismatched)
        {
            codeDb[codeHash.Bytes] = [4, 5, 6];
        }

        string scratch = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, _logManager, scratch, codeDb);
            BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject;
            return verifier.VerifySyncedState(pivot, CancellationToken.None);
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [Test]
    public void VerifySyncedState_ReleasesCodeSpanWhenCancelled()
    {
        (Hash256 stateRoot, Hash256 codeHash, byte[] code) = SeedContractState();
        using CancellationTokenSource cancellation = new();
        using ReleaseTrackingDb codeDb = new(cancellation);
        codeDb.Set(codeHash.Bytes, code);

        string scratch = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, _logManager, scratch, codeDb);
            BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject;

            Assert.That(() => verifier.VerifySyncedState(pivot, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
            Assert.That(codeDb.ReleaseCount, Is.EqualTo(1));
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }

    [TestCase(false, Description = "Missing persisted root")]
    [TestCase(true, Description = "Persisted root hash mismatch")]
    public void VerifySyncedState_RejectsNonMatchingNonEmptyRoot(bool writeDifferentRoot)
    {
        Hash256 requestedRoot = Keccak.Compute([0x42]);
        if (writeDifferentRoot)
        {
            using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL);
            batch.SetStateTrieNode(TreePath.Empty, [0x80]);
        }

        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, _logManager, Path.GetTempPath());
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(requestedRoot).TestObject;

        Assert.That(verifier.VerifySyncedState(pivot, CancellationToken.None), Is.False);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.Stats.AccountCount, Is.Zero);
            Assert.That(verifier.Stats.SlotCount, Is.Zero);
            Assert.That(verifier.Stats.HashMismatches, Is.Zero);
            Assert.That(verifier.Stats.MissingTrieNodes, Is.Zero);
        }
    }

    [Test]
    public void VerifySyncedState_RejectsDifferentPhysicalRootForEmptyState()
    {
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            batch.SetStateTrieNode(TreePath.Empty, [0x01]);
        }

        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, _logManager, Path.GetTempPath());
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(Keccak.EmptyTreeHash).TestObject;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(verifier.VerifySyncedState(pivot, CancellationToken.None), Is.False);
            Assert.That(verifier.Stats.AccountCount, Is.Zero);
        }
    }

    [TestCase(false, Description = "Physical root absent")]
    [TestCase(true, Description = "Physical root hashes to empty root")]
    public void VerifySyncedState_EmptyRootStillSweepsFlatState(bool writeEmptyRoot)
    {
        using (IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(StateId.Sync, StateId.Sync, WriteFlags.DisableWAL))
        {
            if (writeEmptyRoot) batch.SetStateTrieNode(TreePath.Empty, [0x80]);
            batch.SetAccount(TestItem.AddressA, new Account(1, 100));
        }

        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, _logManager, Path.GetTempPath());
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(Keccak.EmptyTreeHash).TestObject;

        Assert.That(verifier.VerifySyncedState(pivot, CancellationToken.None), Is.False);
        AssertAccountStats(verifier, accountCount: 1, mismatched: 0, missingInFlat: 0, missingInTrie: 1);
    }

    [Test]
    public void VerifySyncedState_EarlyCancellation_AllowsCleanRetry()
    {
        FlatTrieVerifier verifier = new(Substitute.For<IFlatDbManager>(), _persistence, _logManager, Path.GetTempPath());
        BlockHeader pivot = Build.A.BlockHeader.WithNumber(1).WithStateRoot(Keccak.EmptyTreeHash).TestObject;
        using CancellationTokenSource cancellation = new();
        cancellation.Cancel();

        Assert.That(() => verifier.VerifySyncedState(pivot, cancellation.Token), Throws.InstanceOf<OperationCanceledException>());
        Assert.That(verifier.VerifySyncedState(pivot, CancellationToken.None), Is.True);
        AssertAccountStats(verifier, accountCount: 0, mismatched: 0, missingInFlat: 0, missingInTrie: 0);
    }

    public enum CodeVerificationCase
    {
        Missing,
        Mismatched,
        Valid
    }

    private sealed class ReleaseTrackingDb(CancellationTokenSource cancellation) : MemDb, IDb, IReadOnlyKeyValueStore
    {
        public int ReleaseCount { get; private set; }

        unsafe Span<byte> IReadOnlyKeyValueStore.GetSpan(scoped ReadOnlySpan<byte> key, ReadFlags flags)
        {
            Span<byte> value = base.GetSpan(key, flags);
            cancellation.Cancel();
            return value;
        }

        void IReadOnlyKeyValueStore.DangerousReleaseMemory(in ReadOnlySpan<byte> value) => ReleaseCount++;
    }

    /// <summary>
    /// A storage trie node missing together with the flat slots under it: flat and trie agree on every remaining leaf,
    /// so only the failed child resolution reveals the hole.
    /// </summary>
    [Test]
    public void Verify_MissingStorageTrieNode_ReportsInvalid()
    {
        Address address = TestItem.AddressA;
        Hash256 addressHash = Keccak.Compute(address.Bytes);

        (UInt256 slot, byte[] value)[] slots = new (UInt256, byte[])[StaleScenarioEntryCount];
        for (int i = 0; i < slots.Length; i++) slots[i] = ((UInt256)i, ValueAt(i));
        StorageTree storageTree = CreateStorageTree(address, slots);
        int nibble = FirstNibble(SlotKey(0));

        Account account = new(1, 100, storageTree.RootHash, Keccak.Compute([1]));
        _stateTree.Set(address, account);
        _stateTree.Commit();
        Hash256 stateRoot = _stateTree.RootHash;

        WriteAccountToFlat(address, account, new StateId(1, stateRoot));
        foreach ((UInt256 slot, byte[] value) in slots)
        {
            if (FirstNibble(SlotKey(slot)) != nibble) WriteStorageDirectToDb(address, slot, value);
        }

        StaleNodeTrieStore trieStore = new(_trieStore, null, addressHash, TreePath.Empty.Append(nibble), staleRlp: null, servedFromCache: false);
        using IPersistence.IPersistenceReader reader = _persistence.CreateReader();
        FlatTrieVerifier verifier = new(_logManager);
        bool isOk = verifier.Verify(reader, trieStore, stateRoot, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isOk, Is.False);
            Assert.That(verifier.Stats.MissingTrieNodes, Is.GreaterThan(0));
            Assert.That(verifier.Stats.MismatchedSlot, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInFlat, Is.EqualTo(0));
            Assert.That(verifier.Stats.MissingInTrie, Is.EqualTo(0));
        }
    }

    /// <summary>
    /// Path-keyed view that serves <paramref name="staleRlp"/> at one path, as a flat trie column still holding a node
    /// from an older state does; a null <paramref name="staleRlp"/> makes the node missing. Optionally serves it as an
    /// already-resolved node, as an in-memory snapshot would.
    /// </summary>
    private sealed class StaleNodeTrieStore(
        IScopedTrieStore inner,
        Hash256? address,
        Hash256? staleAddress,
        TreePath stalePath,
        byte[]? staleRlp,
        bool servedFromCache) : IScopedTrieStore
    {
        private bool IsStale(in TreePath path) => address == staleAddress && path == stalePath;

        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) =>
            servedFromCache && staleRlp is not null && IsStale(path)
                ? new TrieNode(NodeType.Unknown, Keccak.Compute(staleRlp), staleRlp)
                : inner.FindCachedOrUnknown(path, hash);

        public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
            IsStale(path)
                ? staleRlp ?? throw new TrieNodeException($"Missing trie node. {path}:{hash}", path, hash)
                : inner.LoadRlp(path, hash, flags);

        public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
            IsStale(path) ? staleRlp : inner.TryLoadRlp(path, hash, flags);

        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? storageAddress) =>
            storageAddress is null
                ? this
                : new StaleNodeTrieStore((IScopedTrieStore)inner.GetStorageTrieNodeResolver(storageAddress), storageAddress, staleAddress, stalePath, staleRlp, servedFromCache);

        public INodeStorage.KeyScheme Scheme => inner.Scheme;

        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) => inner.BeginCommit(root, writeFlags);
    }
}
