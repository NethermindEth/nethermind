using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.P2P.Subprotocols.Snap.V1.Messages;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Synchronization.FastSync;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.SnapSync;

[TestFixture]
public class SnapStateServerTests
{
    internal interface IWriteBatch : IDisposable
    {
        void SetAccount(Address address, Account account);
        void SetAccount(Hash256 accountPath, Account account);
        void SetSlot(Hash256 storagePath, ValueHash256 slotKey, byte[] value, bool rlpEncode = true);
    }

    internal interface ISnapServerContext : IDisposable
    {
        ISnapStateServer Server { get; }
        SnapProvider SnapProvider { get; }
        Hash256 RootHash { get; }
        int PersistedNodeCount { get; }

        IWriteBatch BeginWriteBatch();
        void SetRawAccount(Hash256 accountPath, byte[] accountRlp);
        Hash256 GetStorageRoot(Hash256 storagePath);
    }

    private class TrieSnapServerContext : ISnapServerContext
    {
        private readonly TestRawTrieStore _store;
        private readonly StateTree _tree;
        private readonly SnapshotableMemDb _clientStateDb;

        public ISnapStateServer Server { get; }
        public SnapProvider SnapProvider { get; }
        public Hash256 RootHash => _tree.RootHash;
        public int PersistedNodeCount => _clientStateDb.Keys.Count;

        internal TrieSnapServerContext(ILastNStateRootTracker? lastNStateRootTracker = null)
        {
            MemDb stateDbServer = new();
            _store = new TestRawTrieStore(stateDbServer);
            _tree = new StateTree(_store, LimboLogs.Instance);
            Server = new SnapStateServer(_store.AsReadOnly(), LimboLogs.Instance, lastNStateRootTracker);

            _clientStateDb = new SnapshotableMemDb();
            INodeStorage nodeStorage = new NodeStorage(_clientStateDb);
            PatriciaSnapTrieFactory snapTrieFactory = new(nodeStorage, _clientStateDb, NullDb.Instance, LimboLogs.Instance);
            using ProgressTracker progressTracker = new(snapTrieFactory, new TestSyncConfig(), new StateSyncPivot(null!, new TestSyncConfig(), LimboLogs.Instance), LimboLogs.Instance);
            SnapProvider = new SnapProvider(progressTracker, new MemDb(), snapTrieFactory, LimboLogs.Instance);
        }

        public IWriteBatch BeginWriteBatch() => new WriteBatch(this);
        public void SetRawAccount(Hash256 accountPath, byte[] accountRlp)
        {
            _tree.Set(accountPath.Bytes, accountRlp);
            _tree.Commit();
        }
        public Hash256 GetStorageRoot(Hash256 accountPath) => _tree.Get(accountPath)!.StorageRoot;
        public void Dispose() => ((IDisposable)_store).Dispose();

        private class WriteBatch(TrieSnapServerContext ctx) : IWriteBatch
        {
            private readonly List<(Hash256 Path, Account Account)> _pendingAccounts = [];
            private readonly Dictionary<Hash256, StorageTree> _storageTrees = [];

            public void SetAccount(Address address, Account account) =>
                _pendingAccounts.Add((address.ToAccountPath.ToCommitment(), account));

            public void SetAccount(Hash256 accountPath, Account account) =>
                _pendingAccounts.Add((accountPath, account));

            public void SetSlot(Hash256 storagePath, ValueHash256 slotKey, byte[] value, bool rlpEncode = true)
            {
                if (!_storageTrees.TryGetValue(storagePath, out StorageTree? st))
                {
                    st = new StorageTree(ctx._store.GetTrieStore(storagePath), LimboLogs.Instance);
                    _storageTrees[storagePath] = st;
                }
                st.Set(slotKey, value, rlpEncode);
            }

            public void Dispose()
            {
                Dictionary<Hash256, Hash256> storageRoots = [];
                foreach ((Hash256? path, StorageTree? st) in _storageTrees)
                {
                    st.Commit();
                    storageRoots[path] = st.RootHash;
                }

                foreach ((Hash256? path, Account? account) in _pendingAccounts)
                {
                    Account finalAccount = storageRoots.TryGetValue(path, out Hash256? root)
                        ? account.WithChangedStorageRoot(root)
                        : account;
                    ctx._tree.Set(path, finalAccount);
                }

                ctx._tree.Commit();
            }
        }
    }

    private ISnapServerContext CreateContext(ILastNStateRootTracker? lastNStateRootTracker = null) =>
        new TrieSnapServerContext(lastNStateRootTracker);

    private static void FillWithTestAccounts(ISnapServerContext context)
    {
        using IWriteBatch batch = context.BeginWriteBatch();
        foreach (PathWithAccount pwa in TestItem.Tree.AccountsWithPaths)
            batch.SetAccount(pwa.Path.ToCommitment(), pwa.Account.ToAccount());
    }

    private static void FillMultipleAccounts(ISnapServerContext context, int count)
    {
        using IWriteBatch batch = context.BeginWriteBatch();
        for (int i = 0; i < count; i++)
            batch.SetAccount(Keccak.Compute(i.ToBigEndianByteArray()), Build.An.Account.WithBalance((UInt256)i).TestObject);
    }

    private static Hash256 FillAccountWithDefaultStorage(ISnapServerContext context)
    {
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            for (int i = 0; i < 6; i++)
                batch.SetSlot(TestItem.Tree.AccountAddress0, TestItem.Tree.SlotsWithPaths[i].Path, TestItem.Tree.SlotsWithPaths[i].SlotRlpValue, rlpEncode: false);
            batch.SetAccount(TestItem.Tree.AccountAddress0, Build.An.Account.WithBalance(1).TestObject);
        }
        return context.GetStorageRoot(TestItem.Tree.AccountAddress0);
    }

    private static Hash256 FillAccountWithStorage(ISnapServerContext context, int slotCount)
    {
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            for (int i = 0; i < slotCount; i++)
            {
                Hash256 key = Keccak.Compute(i.ToBigEndianByteArray());
                batch.SetSlot(TestItem.Tree.AccountAddress0, key, key.BytesToArray(), rlpEncode: false);
            }
            batch.SetAccount(TestItem.Tree.AccountAddress0, Build.An.Account.WithBalance(1).TestObject);
        }
        return context.GetStorageRoot(TestItem.Tree.AccountAddress0);
    }

    [Test]
    public void TestGetAccountRange()
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);

        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, Keccak.MaxValue, 4000, CancellationToken.None);

        AddRangeResult result = context.SnapProvider.AddAccountRange(1, context.RootHash, Keccak.Zero,
            accounts.ToArray(), proofs);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            Assert.That(context.PersistedNodeCount, Is.EqualTo(10));
        }
        accounts.Dispose();
        proofs.Dispose();
    }

    [Test]
    public void TestGetAccountRange_InvalidRange()
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);

        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.MaxValue, Keccak.Zero, 4000, CancellationToken.None);

        Assert.That(accounts.Count, Is.EqualTo(0));
        accounts.Dispose();
        proofs.Dispose();
    }

    // Refresh re-fetches a single account via GetAccountRange and verifies its storage root against the
    // state root from the proof. A correct root must verify and propagate the real storage root; a wrong
    // root must be rejected.
    [TestCase(true, AddRangeResult.OK)]
    [TestCase(false, AddRangeResult.DifferentRootHash)]
    public void TestRefreshAccount(bool useCorrectRoot, AddRangeResult expectedResult)
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);
        Hash256 storageRoot = FillAccountWithDefaultStorage(context);

        ValueHash256 path = TestItem.Tree.AccountsWithPaths[0].Path;
        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            context.Server.GetAccountRanges(context.RootHash, path, path.IncrementPath(), 4000, CancellationToken.None);
        using AccountsAndProofs response = new() { PathAndAccounts = accounts, Proofs = proofs };

        PathWithAccount stale = new(path, Build.An.Account.WithBalance(2).TestObject.ToStruct());
        using AccountsToRefreshRequest request = new()
        {
            RootHash = useCorrectRoot ? context.RootHash : TestItem.KeccakA,
            Paths = new ArrayPoolList<AccountWithStorageStartingHash>(1)
            {
                new() { PathAndAccount = stale, StorageStartingHash = ValueKeccak.Zero, StorageHashLimit = Keccak.MaxValue }
            }
        };

        AddRangeResult result = context.SnapProvider.RefreshAccounts(request, response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(expectedResult));
            Assert.That(stale.Account.StorageRoot, Is.EqualTo(Keccak.EmptyTreeHash));
            Assert.That(response.PathAndAccounts[0].Account!.StorageRoot, Is.EqualTo(storageRoot));
        }
        if (useCorrectRoot) AssertRefreshedStorage(context, stale);
    }

    // The range proof can omit the leaf node. Verification must still succeed by setting the account from the
    // returned accounts (not by hashing a proof node), then checking the reconstructed root.
    [Test]
    public void TestRefreshAccount_LeafMissingFromProof()
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);
        Hash256 storageRoot = FillAccountWithDefaultStorage(context);

        ValueHash256 path = TestItem.Tree.AccountsWithPaths[0].Path;
        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            context.Server.GetAccountRanges(context.RootHash, path, path.IncrementPath(), 4000, CancellationToken.None);

        // Drop the leaf nodes from the proof; the leaves are still present in the returned accounts.
        ArrayPoolList<byte[]> trimmedProofs = [with(proofs.Count)];
        for (int i = 0; i < proofs.Count; i++)
        {
            byte[] proof = proofs[i].ToArray();
            TrieNode node = new(NodeType.Unknown, proof);
            node.ResolveNode(null!, TreePath.Empty);
            if (!node.IsLeaf) trimmedProofs.Add(proof);
        }
        Assert.That(trimmedProofs.Count, Is.LessThan(proofs.Count), "test setup: expected at least one leaf in the proof");
        proofs.Dispose();

        using AccountsAndProofs response = new() { PathAndAccounts = accounts, Proofs = new ByteArrayListAdapter(trimmedProofs) };
        PathWithAccount stale = new(path, Build.An.Account.WithBalance(2).TestObject.ToStruct());
        using AccountsToRefreshRequest request = new()
        {
            RootHash = context.RootHash,
            Paths = new ArrayPoolList<AccountWithStorageStartingHash>(1)
            {
                new() { PathAndAccount = stale, StorageStartingHash = ValueKeccak.Zero, StorageHashLimit = Keccak.MaxValue }
            }
        };

        AddRangeResult result = context.SnapProvider.RefreshAccounts(request, response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            Assert.That(stale.Account.StorageRoot, Is.EqualTo(Keccak.EmptyTreeHash));
            Assert.That(response.PathAndAccounts[0].Account!.StorageRoot, Is.EqualTo(storageRoot));
        }
        AssertRefreshedStorage(context, stale);
    }

    private static void AssertRefreshedStorage(ISnapServerContext context, PathWithAccount account)
    {
        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) =
            context.Server.GetStorageRanges(context.RootHash, [account], ValueKeccak.Zero, ValueKeccak.MaxValue, 4000, CancellationToken.None);
        using SlotsAndProofs response = new() { PathsAndSlots = slots, Proofs = proofs };
        using StorageRange request = new()
        {
            RootHash = context.RootHash,
            StartingHash = ValueKeccak.Zero,
            Accounts = new ArrayPoolList<PathWithAccount>(1) { account }
        };
        Assert.That(context.SnapProvider.AddStorageRange(request, response), Is.EqualTo(AddRangeResult.OK));
    }

    // A non-existent account is a terminal no-op only when its absence is *proven* by the verified range -
    // the storage root must be left untouched and the refresh must not retry.
    [Test]
    public void TestRefreshAccount_VerifiedNotFound()
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);

        // A path immediately before an existing account: the account is absent, but the next account proves it.
        ValueHash256 path = TestItem.Tree.AccountsWithPaths[1].Path.DecrementPath();
        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
            context.Server.GetAccountRanges(context.RootHash, path, path.IncrementPath(), 4000, CancellationToken.None);
        using AccountsAndProofs response = new() { PathAndAccounts = accounts, Proofs = proofs };

        PathWithAccount stale = new(path, Build.An.Account.WithBalance(2).TestObject.ToStruct());
        using AccountsToRefreshRequest request = new()
        {
            RootHash = context.RootHash,
            Paths = new ArrayPoolList<AccountWithStorageStartingHash>(1)
            {
                new() { PathAndAccount = stale, StorageStartingHash = ValueKeccak.Zero, StorageHashLimit = Keccak.MaxValue }
            }
        };

        AddRangeResult result = context.SnapProvider.RefreshAccounts(request, response);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            // Absent account: nothing adopted, storage root unchanged.
            Assert.That(stale.Account.StorageRoot, Is.EqualTo(Keccak.EmptyTreeHash));
        }
    }

    [Test]
    public void TestGetTrieNode_RootAndShortAccountPath()
    {
        using ISnapServerContext context = CreateContext();
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            batch.SetAccount(new Hash256("0100000000000000000000000000000000000000000000000000000000000000"), Build.An.Account.WithBalance(0).TestObject);
            batch.SetAccount(new Hash256("0110000000000000000000000000000000000000000000000000000000000000"), Build.An.Account.WithBalance(1).TestObject);
        }

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup()
            {
                Group = [[]]
            },
            new PathGroup()
            {
                Group = [[1], []]
            }
        ]);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(ValueKeccak.Compute(result[0]), Is.EqualTo(context.RootHash));
        }
    }

    [Test]
    public void TestGetTrieNode_Storage_Root()
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup()
            {
                Group = [TestItem.Tree.AccountsWithPaths[0].Path.Bytes.ToArray(), []]
            }
        ]);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        Assert.That(result.Count, Is.EqualTo(1));
    }

    private static IEnumerable<TestCaseData> AccountPayloads()
    {
        yield return new TestCaseData(Array.Empty<byte>()).SetName("{m}: AbsentAccount");
        yield return new TestCaseData(new byte[] { 0xc1, 0x80 }).SetName("{m}: PlaceholderAccount");
        yield return new TestCaseData(AccountDecoder.Instance.Encode(Account.TotallyEmpty)).SetName("{m}: EmptyAccount");
        yield return new TestCaseData(AccountDecoder.Instance.Encode(
            new Account(1).WithChangedCodeHash(TestItem.KeccakA))).SetName("{m}: AccountWithCode");
        yield return new TestCaseData(new byte[] { 0xc4, 0x80, 0x80, 0x80, 0x80 }).SetName("{m}: NullHashes");
        yield return new TestCaseData(RlpTestHelper.EncodeSequence(Rlp.Encode(0), Rlp.Encode(0), Rlp.Encode(Keccak.EmptyTreeHash), RlpTestHelper.OfEmptyByteArray))
            .SetName("{m}: NullCodeHash");
        yield return new TestCaseData(new byte[] { 0xc4, 0x80, 0x80, 0xa0 }).SetName("{m}: TruncatedStorageHash");
        yield return new TestCaseData(AccountDecoder.Instance.Encode(Account.TotallyEmpty)[..^1]).SetName("{m}: TruncatedCodeHash");
    }

    [TestCaseSource(nameof(AccountPayloads))]
    public void GetStorageResponses_AccountPayload_PreservesDecodeBehavior(byte[] accountRlp)
    {
        using ISnapServerContext context = CreateContext();
        Hash256 accountPath = TestItem.Tree.AccountAddress0;
        context.SetRawAccount(accountPath, accountRlp);
        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList(
            [new PathGroup { Group = [accountPath.BytesToArray(), []] }]);
        PathWithAccount[] accounts = [new(accountPath, AccountStruct.TotallyEmpty)];
        RlpReaderException? expectedException = null;
        Account? expected = null;
        if (accountRlp.Length > 0)
        {
            try
            {
                expected = AccountDecoder.Instance.Decode(accountRlp);
            }
            catch (RlpReaderException exception)
            {
                expectedException = exception;
            }
        }

        if (expectedException is not null)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => context.Server.GetTrieNodes(pathSet, context.RootHash, default),
                    Throws.TypeOf(expectedException.GetType()).With.Message.EqualTo(expectedException.Message), "malformed trie payloads retain the account decoder error");
                Assert.That(() => context.Server.GetStorageRanges(context.RootHash, accounts, null, null, 4000, default),
                    Throws.TypeOf(expectedException.GetType()).With.Message.EqualTo(expectedException.Message), "malformed range payloads retain the account decoder error");
            }
            return;
        }

        using IByteArrayList nodes = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;
        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) =
            context.Server.GetStorageRanges(context.RootHash, accounts, null, null, 4000, default);
        using (slots)
        using (proofs)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nodes.Count, Is.EqualTo(expected is null ? 0 : 1), "only present accounts produce a storage trie lookup");
            Assert.That(slots, Is.Empty, "an absent account or empty storage root has no storage slots");
        }
    }

    [Test]
    public void TestGetTrieNodes_RespectsHardResponseByteLimit()
    {
        using ISnapServerContext context = CreateContext();
        FillMultipleAccounts(context, 1000);

        int requestCount = 5000;
        PathGroup[] groups = new PathGroup[requestCount];
        for (int i = 0; i < requestCount; i++)
            groups[i] = new PathGroup { Group = [[]] };

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList(groups);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        // Below the lookup cap too, so this asserts the byte limit rather than that cap.
        Assert.That(result.Count, Is.LessThan(ISnapStateServer.MaxTrieNodeLookups));
    }

    [Test]
    public void TestGetTrieNodes_BoundsLookupsForPathsThatResolveToNothing()
    {
        using ISnapServerContext context = CreateContext();
        FillAccountWithDefaultStorage(context);

        // Nibbles a,b,c,d in compact form. The storage trie is only two levels deep, so every one
        // of these resolves to no node at all and contributes nothing to the response size.
        byte[] absentStoragePath = [0x00, 0xab, 0xcd];

        const int requestCount = 5000;
        byte[][] group = new byte[requestCount + 1][];
        group[0] = TestItem.Tree.AccountAddress0.BytesToArray();
        for (int i = 1; i <= requestCount; i++) group[i] = absentStoragePath;

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([new PathGroup { Group = group }]);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        using (Assert.EnterMultipleScope())
        {
            // The account lookup takes the first of the budget, the storage lookups the rest.
            Assert.That(result.Count, Is.EqualTo(ISnapStateServer.MaxTrieNodeLookups - 1));
            Assert.That(result[0].Length, Is.Zero);
        }
    }

    [Test]
    public void TestGetTrieNodes_RespectsRequestedResponseByteLimit()
    {
        using ISnapServerContext context = CreateContext();
        FillMultipleAccounts(context, 1000);

        int requestCount = 5000;
        PathGroup[] groups = new PathGroup[requestCount];
        for (int i = 0; i < requestCount; i++)
            groups[i] = new PathGroup { Group = [[]] };

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList(groups);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, 1, default)!;

        Assert.That(result.Count, Is.EqualTo(1));
    }

    private static IEnumerable<TestCaseData> PathsNoNodeCanSitAt()
    {
        byte[] tooLongByOne = new byte[33];
        tooLongByOne[0] = 0x1a;
        yield return new TestCaseData(tooLongByOne).SetName("{m}: 65 nibbles");
        yield return new TestCaseData(new byte[34]).SetName("{m}: 66 nibbles");
        yield return new TestCaseData(GethLongPath).SetName("{m}: 108 nibbles");
        yield return new TestCaseData(new byte[] { 0x20 }).SetName("{m}: Leaf flag");
        yield return new TestCaseData(new byte[] { 0x3a }).SetName("{m}: Odd leaf flag");
        yield return new TestCaseData(new byte[] { 0x40, 0x00 }).SetName("{m}: Unknown flag");
        yield return new TestCaseData(new byte[1 << 20]).SetName("{m}: 1 MB");
    }

    /// <summary>The path of geth's devp2p snap-test "nonsensically long path" GetTrieNodes case.</summary>
    private static readonly byte[] GethLongPath =
    [
        0, 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 2, 3, 4, 5, 6, 7, 8,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 2, 3, 4, 5, 6, 7, 8, 0, 1, 2, 3, 4, 5, 6, 7, 8
    ];

    [TestCaseSource(nameof(PathsNoNodeCanSitAt))]
    public void TestGetTrieNodes_PathNoNodeCanSitAt_IsAnsweredWithEmptySlot(byte[] path)
    {
        using ISnapServerContext context = CreateContext();
        Hash256 storageRoot = FillAccountWithDefaultStorage(context);
        byte[] accountPath = TestItem.Tree.AccountAddress0.BytesToArray();

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [[]] },
            new PathGroup { Group = [path] },
            new PathGroup { Group = [accountPath, [], path, []] },
            new PathGroup { Group = [[]] }
        ]);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(6), "every path keeps its slot");
            Assert.That(ValueKeccak.Compute(result[0]), Is.EqualTo(context.RootHash.ValueHash256));
            Assert.That(result[1].Length, Is.Zero);
            Assert.That(ValueKeccak.Compute(result[2]), Is.EqualTo(storageRoot.ValueHash256));
            Assert.That(result[3].Length, Is.Zero);
            Assert.That(ValueKeccak.Compute(result[4]), Is.EqualTo(storageRoot.ValueHash256));
            Assert.That(ValueKeccak.Compute(result[5]), Is.EqualTo(context.RootHash.ValueHash256));
        }
    }

    /// <summary>
    /// A path with a leaf or unknown compact flag names no node, even where the walk meets a branch, whose children it
    /// must not index with the flag's terminator nibble: it is answered with an empty slot, as account and storage path.
    /// </summary>
    [TestCase("0x20")]
    [TestCase("0x3a")]
    [TestCase("0x4000")]
    public void TestGetTrieNodes_FlaggedPathAtBranch_IsAnsweredWithEmptySlot(string pathHex)
    {
        byte[] path = Bytes.FromHexString(pathHex);
        using ISnapServerContext context = CreateContext();
        FillMultipleAccounts(context, 256);
        Hash256 storageRoot = FillAccountWithStorage(context, 256);
        byte[] accountPath = TestItem.Tree.AccountAddress0.BytesToArray();

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [path] },
            new PathGroup { Group = [accountPath, path, []] },
            new PathGroup { Group = [[]] }
        ]);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(4), "every path keeps its slot");
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.Zero);
            Assert.That(ValueKeccak.Compute(result[2]), Is.EqualTo(storageRoot.ValueHash256));
            Assert.That(ValueKeccak.Compute(result[3]), Is.EqualTo(context.RootHash.ValueHash256));
        }
    }

    [Test]
    public void TestGetTrieNodes_GethLongPath_IsAnsweredWithEmptySlot()
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([new PathGroup { Group = [GethLongPath] }]);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0].Length, Is.Zero);
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(1 << 20)]
    public void TestGetTrieNodes_AccountKeyLongerThanHash_IsAnsweredLikeMissingAccount(int extraBytes)
    {
        using ISnapServerContext context = CreateContext();
        FillAccountWithDefaultStorage(context);

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [[.. new byte[extraBytes], .. TestItem.Tree.AccountAddress0.Bytes], [], [0x00, 0x01]] },
            new PathGroup { Group = [[]] }
        ]);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(ValueKeccak.Compute(result[0]), Is.EqualTo(context.RootHash.ValueHash256));
        }
    }

    /// <summary>
    /// A path too long for any trie is answered like a missing node, or a missing account as an account key, without the
    /// request decoding, copying or hex-expanding it.
    /// </summary>
    [Test]
    public void TestGetTrieNodes_MegabytePaths_AreAnsweredWithoutCopies()
    {
        using ISnapServerContext context = CreateContext();
        Hash256 storageRoot = FillAccountWithDefaultStorage(context);
        byte[] accountPath = TestItem.Tree.AccountAddress0.BytesToArray();
        byte[] huge = new byte[1 << 20];

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [huge] },
            new PathGroup { Group = [accountPath, huge, []] },
            new PathGroup { Group = [huge, [], huge] },
            new PathGroup { Group = [[]] }
        ]);
        // Served once first, so the measured request allocates nothing the first one does.
        context.Server.GetTrieNodes(pathSet, context.RootHash, default)!.Dispose();

        long before = GC.GetAllocatedBytesForCurrentThread();
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, default)!;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(4), "every path keeps its slot, and the missing account's group has none");
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.Zero);
            Assert.That(ValueKeccak.Compute(result[2]), Is.EqualTo(storageRoot.ValueHash256));
            Assert.That(ValueKeccak.Compute(result[3]), Is.EqualTo(context.RootHash.ValueHash256));
            Assert.That(allocated, Is.LessThan(huge.Length / 4), "no path of a megabyte is copied");
        }
    }

    /// <summary>
    /// The shape of geth's devp2p snap-test "known accounts" GetTrieNodes case: every prefix of an account key, 1 to 65
    /// nibbles long, with its last nibble zeroed. Here the key's leaf sits two levels down, so the first two paths name
    /// nodes and the rest, the 65-nibble one included, are empty.
    /// </summary>
    [Test]
    public void TestGetTrieNodes_GethAccountPathPrefixes()
    {
        using ISnapServerContext context = CreateContext();
        Hash256 key = TestItem.Tree.AccountAddress0;
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            batch.SetAccount(key, Build.An.Account.WithBalance(1).TestObject);
            batch.SetAccount(new Hash256("0x0100000000000000000000000000000000000000000000000000000000000000"), Build.An.Account.WithBalance(2).TestObject);
            batch.SetAccount(new Hash256("0x1000000000000000000000000000000000000000000000000000000000000000"), Build.An.Account.WithBalance(3).TestObject);
        }

        PathGroup[] groups = new PathGroup[65];
        for (int length = 1; length <= groups.Length; length++)
            groups[length - 1] = new PathGroup { Group = [MakeGethSnapPath(key, length)] };
        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList(groups);
        using IByteArrayList result = context.Server.GetTrieNodes(pathSet, context.RootHash, 5000, default)!;
        using RlpPathGroupList rootPath = PathGroup.EncodeToRlpPathGroupList([new PathGroup { Group = [[]] }]);
        using IByteArrayList root = context.Server.GetTrieNodes(rootPath, context.RootHash, default)!;
        ValueHash256 firstHash = ValueKeccak.Compute(result[0]);
        ValueHash256 secondHash = ValueKeccak.Compute(result[1]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(65));
            Assert.That(root[0].IndexOf(firstHash.Bytes), Is.Not.Negative, "the first path names a child of the root");
            Assert.That(result[0].IndexOf(secondHash.Bytes), Is.Not.Negative, "the second path names a child of the first");
            for (int i = 2; i < result.Count; i++)
                Assert.That(result[i].Length, Is.Zero, $"path of {i + 1} nibbles");
        }
    }

    /// <summary>geth's devp2p snap-test makeSnapPath: the first <paramref name="length"/> nibbles of the key and its terminator, the last one zeroed, compact-encoded.</summary>
    private static byte[] MakeGethSnapPath(Hash256 key, int length)
    {
        byte[] nibbles = [.. Nibbles.BytesToNibbleBytes(key.Bytes), 16];
        nibbles = nibbles[..length];
        nibbles[^1] = 0;
        return Nibbles.ToCompactHexEncoding(nibbles);
    }

    private sealed class CountingNodeStorage(INodeStorage inner) : INodeStorage
    {
        public int StateReads { get; private set; }
        public int StorageReads { get; private set; }

        public void ResetCounts()
        {
            StateReads = 0;
            StorageReads = 0;
        }

        public INodeStorage.KeyScheme Scheme { get => inner.Scheme; set => inner.Scheme = value; }
        public bool RequirePath => inner.RequirePath;

        public byte[]? Get(Hash256? address, in TreePath path, in ValueHash256 keccak, ReadFlags readFlags = ReadFlags.None)
        {
            if (address is null) StateReads++;
            else StorageReads++;
            return inner.Get(address, in path, in keccak, readFlags);
        }

        public void Set(Hash256? address, in TreePath path, in ValueHash256 hash, ReadOnlySpan<byte> data, WriteFlags writeFlags = WriteFlags.None) =>
            inner.Set(address, in path, in hash, data, writeFlags);

        public INodeStorage.IWriteBatch StartWriteBatch() => inner.StartWriteBatch();
        public bool KeyExists(in ValueHash256? address, in TreePath path, in ValueHash256 hash) => inner.KeyExists(in address, in path, in hash);
        public void Flush(bool onlyWal) => inner.Flush(onlyWal);
        public void Compact() => inner.Compact();
    }

    [Test]
    public void TestGetTrieNodes_MalformedCompactPaths_ReturnEmptyWithoutThrowing()
    {
        // Two accounts and two storage slots with distinct leading nibbles (0 and 1) so both
        // the state root and the storage root are branch nodes, exercising branch-nibble bounds
        // and distinguishing skipped overlong lookups from ordinary trie misses.
        Hash256 account0 = new("0000000000000000000000000000000000000000000000000000000000000001");
        Hash256 account1 = new("1000000000000000000000000000000000000000000000000000000000000001");
        Hash256 slot0 = new("0000000000000000000000000000000000000000000000000000000000000001");
        Hash256 slot1 = new("1000000000000000000000000000000000000000000000000000000000000001");

        using MemDb db = new();
        CountingNodeStorage nodeStorage = new(new NodeStorage(db));
        TestRawTrieStore store = new(nodeStorage);

        StorageTree storageTree = new(store.GetTrieStore(account0), LimboLogs.Instance);
        storageTree.Set(slot0, Rlp.Encode((UInt256)1), rlpEncode: false);
        storageTree.Set(slot1, Rlp.Encode((UInt256)2), rlpEncode: false);
        storageTree.Commit();

        StateTree stateTree = new(store, LimboLogs.Instance);
        stateTree.Set(account0, Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject);
        stateTree.Set(account1, Build.An.Account.WithBalance(2).TestObject);
        stateTree.Commit();

        ISnapStateServer server = new SnapStateServer(store.AsReadOnly(), LimboLogs.Instance);
        Hash256 rootHash = stateTree.RootHash;
        byte[] account0Bytes = account0.BytesToArray();
        byte[] overlongBoundaryPath = new byte[Hash256.Size + 2];
        byte[] overlongPath = new byte[128];
        byte[] validMaxLengthMissPath = new byte[Hash256.Size + 1];
        validMaxLengthMissPath[1] = 0xFF; // Leading nibble 0xF is absent on both branch roots.
        byte[] leafTerminatorPath = [0x20];

        // 1. Account loop: overlong paths skip trie traversal altogether (0 state reads).
        nodeStorage.ResetCounts();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [overlongBoundaryPath] },
            new PathGroup { Group = [overlongPath] }
        ]))
        using (IByteArrayList result = server.GetTrieNodes(pathSet, rootHash, default)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.Zero);
            Assert.That(nodeStorage.StateReads, Is.Zero, "overlong account paths must skip state trie lookups");
            Assert.That(nodeStorage.StorageReads, Is.Zero);
        }

        // 2. Account loop: max-length (33-byte) absent path performs a real lookup and misses.
        nodeStorage.ResetCounts();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [validMaxLengthMissPath] }
        ]))
        using (IByteArrayList result = server.GetTrieNodes(pathSet, rootHash, default)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(nodeStorage.StateReads, Is.GreaterThan(0), "valid-length absent account path must traverse the state trie");
        }

        // 3. Account loop: leaf-terminator nibble (16) on a branch root returns empty without throwing or aborting.
        nodeStorage.ResetCounts();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [leafTerminatorPath] },
            new PathGroup { Group = [[]] }
        ]))
        using (IByteArrayList result = server.GetTrieNodes(pathSet, rootHash, default)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.GreaterThan(0), "subsequent valid account path must still be served");
            Assert.That(nodeStorage.StateReads, Is.GreaterThan(0));
        }

        // 4. Storage loop: overlong storage paths resolve the account but skip storage trie lookups.
        nodeStorage.ResetCounts();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [account0Bytes, overlongBoundaryPath, overlongPath] }
        ]))
        using (IByteArrayList result = server.GetTrieNodes(pathSet, rootHash, default)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.Zero);
            Assert.That(nodeStorage.StateReads, Is.GreaterThan(0), "account storage root must be resolved before entering the storage loop");
            Assert.That(nodeStorage.StorageReads, Is.Zero, "overlong storage paths must skip storage trie lookups");
        }

        // 5. Storage loop: max-length (33-byte) absent storage path performs a real storage lookup and misses.
        nodeStorage.ResetCounts();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [account0Bytes, validMaxLengthMissPath] }
        ]))
        using (IByteArrayList result = server.GetTrieNodes(pathSet, rootHash, default)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(nodeStorage.StorageReads, Is.GreaterThan(0), "valid-length absent storage path must traverse the storage trie");
        }

        // 6. Storage loop: leaf-terminator nibble (16) on a storage branch root returns empty without throwing or aborting.
        nodeStorage.ResetCounts();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [account0Bytes, leafTerminatorPath, []] }
        ]))
        using (IByteArrayList result = server.GetTrieNodes(pathSet, rootHash, default)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.GreaterThan(0), "subsequent valid storage path must still be served");
            Assert.That(nodeStorage.StorageReads, Is.GreaterThan(0));
        }
    }

    [Test]
    public void TestNoState([Values] bool withLastNStateTracker)
    {
        ILastNStateRootTracker? lastNStateTracker = null;
        if (withLastNStateTracker)
        {
            lastNStateTracker = Substitute.For<ILastNStateRootTracker>();
            lastNStateTracker.HasStateRoot(Arg.Any<Hash256>()).Returns(false);
        }

        using ISnapServerContext context = CreateContext(lastNStateRootTracker: lastNStateTracker);

        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList accountProofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, Keccak.MaxValue, 4000, CancellationToken.None);

        Assert.That(accounts.Count, Is.EqualTo(0));

        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> storageSlots, IByteArrayList? proofs) =
            context.Server.GetStorageRanges(context.RootHash, [TestItem.Tree.AccountsWithPaths[0]],
                ValueKeccak.Zero, ValueKeccak.MaxValue, 10, CancellationToken.None);

        Assert.That(storageSlots.Count, Is.EqualTo(0));

        accounts.Dispose();
        accountProofs.Dispose();
        proofs?.Dispose();
        storageSlots.DisposeRecursive();
    }

    private static readonly Account[] AccountShapes =
    [
        new(0, 1),
        new(0x7f, 0x80),
        new(ulong.MaxValue, UInt256.MaxValue),
        new(5, 10, TestItem.KeccakA, Keccak.OfAnEmptyString),
        new(5, 10, Keccak.EmptyTreeHash, TestItem.KeccakB),
        new(5, 10, TestItem.KeccakA, TestItem.KeccakB)
    ];

    [Test]
    public void AccountCollector_CountsPathAndSlimAccountBytes([ValueSource(nameof(AccountShapes))] Account account)
    {
        AccountCollector collector = new();
        using EncodedSnapEntries<PathWithAccount> accounts = collector.Accounts;

        int size = collector.Collect(TestItem.KeccakC.ValueHash256, AccountDecoder.Instance.Encode(account));

        Assert.That(size, Is.EqualTo(Hash256.Size + AccountDecoder.Slim.GetLength(account)));
    }

    [Test]
    public void AccountCollector_RejectsEmptyLeaf()
    {
        AccountCollector collector = new();
        using EncodedSnapEntries<PathWithAccount> accounts = collector.Accounts;

        Assert.That(() => collector.Collect(TestItem.KeccakC.ValueHash256, ReadOnlySpan<byte>.Empty), Throws.TypeOf<TrieException>());
        Assert.That(accounts, Is.Empty);
    }

    [Test]
    public void EncodedSnapEntries_AreEmptyAfterDispose()
    {
        AccountCollector collector = new();
        EncodedSnapEntries<PathWithAccount> accounts = collector.Accounts;
        collector.Collect(TestItem.KeccakC.ValueHash256, AccountDecoder.Instance.Encode(AccountShapes[0]));
        Assert.That(accounts.AsSpan().Length, Is.EqualTo(1));

        accounts.Dispose();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(accounts.Count, Is.Zero);
            Assert.That(accounts.Encoded.Length, Is.Zero);
            Assert.That(accounts.AsSpan().Length, Is.Zero);
        }
    }

    [Test]
    public void GetStorageRanges_OfManyAccounts_UseOneBufferThatDisposeReturns()
    {
        const int accountCount = 100;
        using ISnapServerContext context = CreateContext();
        PathWithAccount[] accounts = new PathWithAccount[accountCount];
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            for (int i = 0; i < accountCount; i++)
            {
                Hash256 path = Keccak.Compute(i.ToBigEndianByteArray());
                batch.SetSlot(path, TestItem.KeccakA, [(byte)(i + 1)]);
                batch.SetAccount(path, Build.An.Account.WithBalance(1).TestObject);
                accounts[i] = new PathWithAccount(path, default);
            }
        }

        using SharedByteBufferRentals rentals = new(minimumLength: 0);
        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> served, IByteArrayList? proofs) =
            context.Server.GetStorageRanges(context.RootHash, accounts, null, null, ISnapStateServer.HardResponseByteLimit, CancellationToken.None);
        proofs?.Dispose();
        byte[][] values = [.. served.Select(static slots => slots.Single().SlotRlpValue)];
        bool adjacent = AreAdjacent(served);
        served.DisposeRecursive();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(values, Is.EqualTo(Enumerable.Range(1, accountCount).Select(static i => Rlp.Encode(new[] { (byte)i }))));
            Assert.That(adjacent, Is.True, "the accounts share the buffer of the response");
            Assert.That(rentals.Outstanding, Is.Empty, "the buffer goes back to the pool");
        }

        static bool AreAdjacent(IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> lists)
        {
            for (int i = 1; i < lists.Count; i++)
            {
                ReadOnlySpan<byte> previous = ((EncodedSnapEntries<PathWithStorageSlot>)lists[i - 1]).Encoded;
                ReadOnlySpan<byte> next = ((EncodedSnapEntries<PathWithStorageSlot>)lists[i]).Encoded;
                if (!Unsafe.AreSame(ref Unsafe.Add(ref MemoryMarshal.GetReference(previous), previous.Length), ref MemoryMarshal.GetReference(next))) return false;
            }

            return true;
        }
    }

    [Test]
    public void EncodedStorageRanges_SlotListsAreEmptyAfterDispose([Values] bool recursive)
    {
        EncodedStorageRanges ranges = new(2);
        foreach (Hash256 path in (Hash256[])[TestItem.KeccakA, TestItem.KeccakB])
        {
            ranges.Collector.Collect(path.ValueHash256, [1]);
            ranges.TryCompleteAccount();
        }

        IOwnedReadOnlyList<PathWithStorageSlot>[] slotLists = [.. ranges];
        if (recursive) ranges.DisposeRecursive();
        else ranges.Dispose();

        Assert.That(slotLists.Select(static slots => (slots.Count, ((EncodedSnapEntries<PathWithStorageSlot>)slots).Encoded.Length, slots.AsSpan().Length)),
            Is.All.EqualTo((0, 0, 0)));
    }

    [Test]
    public void GetAccountRanges_SerializesAsDecodedAccounts([Values(1, 2000, 10_000_000)] int byteLimit)
    {
        using ISnapServerContext context = CreateContext();
        List<PathWithAccount> expected = [];
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            for (int i = 0; i < 100; i++)
            {
                Hash256 path = Keccak.Compute(i.ToBigEndianByteArray());
                batch.SetAccount(path, AccountShapes[i % AccountShapes.Length]);
                expected.Add(new PathWithAccount(path, AccountShapes[i % AccountShapes.Length].ToStruct()));
            }
        }

        expected.Sort(static (a, b) => a.Path.CompareTo(b.Path));
        (IOwnedReadOnlyList<PathWithAccount> served, IByteArrayList proofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, null, byteLimit, CancellationToken.None);
        using IByteArrayList servedProofs = proofs;
        using AccountRangeMessage servedMessage = new() { RequestId = 1, PathsWithAccounts = served, Proofs = EmptyByteArrayList.Instance };
        using AccountRangeMessage decodedMessage = new()
        {
            RequestId = 1,
            PathsWithAccounts = new ArrayPoolList<PathWithAccount>(served.Count, expected.Take(served.Count)),
            Proofs = EmptyByteArrayList.Instance
        };
        AccountRangeMessageSerializer serializer = new();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(served, Is.TypeOf<EncodedSnapEntries<PathWithAccount>>().And.Not.Empty, "the serializer copies only encoded entries as they are");
            Assert.That(Serialize(serializer, servedMessage), Is.EqualTo(Serialize(serializer, decodedMessage)));
            Assert.That(served.Select(static a => (a.Path, a.Account)), Is.EqualTo(decodedMessage.PathsWithAccounts.Select(static a => (a.Path, a.Account))));
        }
    }

    // The first account has about 2,500 bytes of slots and the second about 25,000. The second account is served only
    // when at least 10,000 bytes of the limit remain.
    [TestCase(1, 1, true)]
    [TestCase(2000, 1, true)]
    [TestCase(20_000, 2, true)]
    [TestCase(10_000_000, 2, false)]
    public void GetStorageRanges_SerializesAsDecodedSlots(int byteLimit, int servedAccounts, bool lastPartial)
    {
        using ISnapServerContext context = CreateContext();
        Hash256[] accountPaths = [TestItem.Tree.AccountAddress0, TestItem.KeccakH];
        int[] slotCounts = [50, 500];
        List<PathWithStorageSlot>[] expected = [[], []];
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            for (int account = 0; account < accountPaths.Length; account++)
            {
                for (int i = 0; i < slotCounts[account]; i++)
                {
                    Hash256 slot = Keccak.Compute((account * 1000 + i).ToBigEndianByteArray());
                    byte[] value = slot.Bytes[..(i % Hash256.Size + 1)].ToArray();
                    value[0] = i % 2 == 0 ? (byte)0x01 : (byte)0x80;
                    batch.SetSlot(accountPaths[account], slot, value);
                    expected[account].Add(new PathWithStorageSlot(slot, Rlp.Encode(value)));
                }

                batch.SetAccount(accountPaths[account], Build.An.Account.WithBalance(1).TestObject);
                expected[account].Sort(static (a, b) => a.Path.CompareTo(b.Path));
            }
        }

        PathWithAccount[] accounts = [.. accountPaths.Select(static path => new PathWithAccount(path, default))];
        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> served, IByteArrayList? proofs) =
            context.Server.GetStorageRanges(context.RootHash, accounts, null, null, byteLimit, CancellationToken.None);
        using IByteArrayList? servedProofs = proofs;
        using StorageRangeMessage servedMessage = new() { RequestId = 1, Slots = served, Proofs = EmptyByteArrayList.Instance };
        ArrayPoolList<IOwnedReadOnlyList<PathWithStorageSlot>> decoded = [with(served.Count)];
        for (int i = 0; i < served.Count; i++) decoded.Add(new ArrayPoolList<PathWithStorageSlot>(served[i].Count, expected[i].Take(served[i].Count)));
        using StorageRangeMessage decodedMessage = new() { RequestId = 1, Slots = decoded, Proofs = EmptyByteArrayList.Instance };
        StorageRangesMessageSerializer serializer = new();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(served, Has.Count.EqualTo(servedAccounts).And.All.TypeOf<EncodedSnapEntries<PathWithStorageSlot>>(), "the serializer copies only encoded entries as they are");
            for (int i = 0; i < served.Count - 1; i++) Assert.That(served[i], Has.Count.EqualTo(slotCounts[i]), $"account {i}");
            Assert.That(served[^1], lastPartial ? Has.Count.InRange(1, slotCounts[served.Count - 1] - 1) : Has.Count.EqualTo(slotCounts[served.Count - 1]), "last account");
            Assert.That(Serialize(serializer, servedMessage), Is.EqualTo(Serialize(serializer, decodedMessage)));
            Assert.That(served.SelectMany(static s => s).Select(static s => (s.Path, s.SlotRlpValue)),
                Is.EqualTo(decoded.SelectMany(static s => s).Select(static s => (s.Path, s.SlotRlpValue))));
        }
    }

    private static byte[] Serialize<T>(IMessageSerializer<T> serializer, T message) where T : MessageBase
    {
        byte[] bytes = new byte[serializer.GetLength(message)];
        return bytes[..serializer.Serialize(bytes, message)];
    }

    [Test]
    public void TestGetAccountRangeMultiple()
    {
        using ISnapServerContext context = CreateContext();
        FillWithTestAccounts(context);

        Hash256 startRange = Keccak.Zero;
        while (true)
        {
            (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
                context.Server.GetAccountRanges(context.RootHash, startRange, Keccak.MaxValue, 100, CancellationToken.None);

            try
            {
                AddRangeResult result = context.SnapProvider.AddAccountRange(1, context.RootHash, startRange,
                    accounts, proofs);

                Assert.That(result, Is.EqualTo(AddRangeResult.OK));
                startRange = accounts[^1].Path.ToCommitment();
                if (startRange.Bytes.SequenceEqual(TestItem.Tree.AccountsWithPaths[^1].Path.Bytes))
                {
                    break;
                }
            }
            finally
            {
                accounts.Dispose();
                proofs.Dispose();
            }
        }
        Assert.That(context.PersistedNodeCount, Is.EqualTo(10));
    }

    [TestCase(10, 10)]
    [TestCase(10000, 1000)]
    [TestCase(10000, 10000000)]
    [TestCase(10000, 10000)]
    public void TestGetAccountRangeMultipleLarger(int stateSize, int byteLimit)
    {
        using ISnapServerContext context = CreateContext();
        FillMultipleAccounts(context, stateSize);

        Hash256 startRange = Keccak.Zero;
        while (true)
        {
            (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
                context.Server.GetAccountRanges(context.RootHash, startRange, Keccak.MaxValue, byteLimit, CancellationToken.None);

            try
            {
                AddRangeResult result = context.SnapProvider.AddAccountRange(1, context.RootHash, startRange,
                    accounts, proofs);

                Assert.That(result, Is.EqualTo(AddRangeResult.OK));
                if (startRange == accounts[^1].Path.ToCommitment())
                {
                    break;
                }

                startRange = accounts[^1].Path.ToCommitment();
            }
            finally
            {
                accounts.Dispose();
                proofs.Dispose();
            }
        }
    }

    [TestCase(10, 10)]
    [TestCase(10000, 10)]
    [TestCase(100, 100)]
    [TestCase(10000, 10000000)]
    public void TestGetAccountRangeArtificialLimit(int stateSize, int byteLimit)
    {
        using ISnapServerContext context = CreateContext();
        FillMultipleAccounts(context, stateSize);
        Hash256 startRange = Keccak.Zero;

        ValueHash256 limit = new("0x8000000000000000000000000000000000000000000000000000000000000000");
        while (true)
        {
            (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) = context.Server
                .GetAccountRanges(context.RootHash, startRange, limit, byteLimit, CancellationToken.None);

            try
            {
                AddRangeResult result = context.SnapProvider.AddAccountRange(1, context.RootHash, startRange,
                    accounts, proofs);

                Assert.That(result, Is.EqualTo(AddRangeResult.OK));
                if (startRange == accounts[^1].Path.ToCommitment())
                {
                    break;
                }

                startRange = accounts[^1].Path.ToCommitment();
            }
            finally
            {
                accounts.Dispose();
                proofs.Dispose();
            }
        }
    }

    [Test]
    public void TestGetStorageRange()
    {
        using ISnapServerContext context = CreateContext();
        Hash256 storageRoot = FillAccountWithDefaultStorage(context);

        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> storageSlots, IByteArrayList? proofs) =
            context.Server.GetStorageRanges(context.RootHash, [TestItem.Tree.AccountsWithPaths[0]],
                ValueKeccak.Zero, ValueKeccak.MaxValue, 10, CancellationToken.None);

        try
        {
            StorageRange storageRangeRequest = new()
            {
                StartingHash = Keccak.Zero,
                Accounts = new ArrayPoolList<PathWithAccount>(1) { new(TestItem.Tree.AccountsWithPaths[0].Path, new Account(UInt256.Zero).WithChangedStorageRoot(storageRoot).ToStruct()) }
            };
            AddRangeResult result = context.SnapProvider.AddStorageRangeForAccount(storageRangeRequest, 0, storageSlots[0], proofs);

            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
        }
        finally
        {
            storageSlots.DisposeRecursive();
            proofs?.Dispose();
        }
    }

    [Test]
    public void TestGetStorageRange_NoSlotsForAccount()
    {
        using ISnapServerContext context = CreateContext();
        FillAccountWithDefaultStorage(context);

        ValueHash256 lastStorageHash = TestItem.Tree.SlotsWithPaths[^1].Path;
        UInt256 asInt = lastStorageHash.ToUInt256();
        ValueHash256 beyondLast = new((++asInt).ToBigEndian());

        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> storageSlots, IByteArrayList? proofs) =
            context.Server.GetStorageRanges(context.RootHash, [TestItem.Tree.AccountsWithPaths[0]],
                beyondLast, ValueKeccak.MaxValue, 10, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(storageSlots.Count, Is.EqualTo(0));
            Assert.That(proofs?.Count, Is.GreaterThan(0)); //in worst case should get at least root node
        }

        storageSlots.DisposeRecursive();
        proofs?.Dispose();
    }

    [Test]
    public void TestGetStorageRangeMulti()
    {
        using ISnapServerContext context = CreateContext();
        Hash256 storageRoot = FillAccountWithStorage(context, 10000);

        Hash256 startRange = Keccak.Zero;
        while (true)
        {
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> storageSlots, IByteArrayList? proofs) =
                context.Server.GetStorageRanges(context.RootHash, [TestItem.Tree.AccountsWithPaths[0]],
                    startRange, ValueKeccak.MaxValue, 10000, CancellationToken.None);

            try
            {
                StorageRange storageRangeRequest = new()
                {
                    StartingHash = startRange,
                    Accounts = new ArrayPoolList<PathWithAccount>(1) { new(TestItem.Tree.AccountsWithPaths[0].Path, new Account(UInt256.Zero).WithChangedStorageRoot(storageRoot).ToStruct()) }
                };
                AddRangeResult result = context.SnapProvider.AddStorageRangeForAccount(storageRangeRequest, 0, storageSlots[0], proofs);

                Assert.That(result, Is.EqualTo(AddRangeResult.OK));
                if (startRange == storageSlots[0][^1].Path.ToCommitment())
                {
                    break;
                }

                startRange = storageSlots[0][^1].Path.ToCommitment();
            }
            finally
            {
                storageSlots.DisposeRecursive();
                proofs?.Dispose();
            }
        }
    }

    [Test]
    public void TestWithHugeTree()
    {
        using ISnapServerContext context = CreateContext();

        // generate Remote Tree
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            for (int accountIndex = 0; accountIndex < 10000; accountIndex++)
                batch.SetAccount(TestItem.GetRandomAddress(), TestItem.GenerateRandomAccount());
        }

        List<PathWithAccount> accountWithStorage = [];
        using (IWriteBatch batch = context.BeginWriteBatch())
        {
            for (int i = 1000; i < 10000; i += 1000)
            {
                Address address = TestItem.GetRandomAddress();
                Hash256 storagePath = address.ToAccountPath.ToCommitment();
                for (int j = 0; j < i; j += 1)
                    batch.SetSlot(storagePath, TestItem.GetRandomKeccak(), TestItem.GetRandomKeccak().Bytes.ToArray());
                batch.SetAccount(address, TestItem.GenerateRandomAccount());
                accountWithStorage.Add(new PathWithAccount(address.ToAccountPath, new AccountStruct(0)));
            }
        }

        // size of one PathWithAccount ranges from 39 -> 72
        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList accountProofs)
            = context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, Keccak.MaxValue, 10, CancellationToken.None);
        Assert.That(accounts.Count, Is.EqualTo(1));
        accounts.Dispose();
        accountProofs.Dispose();

        (accounts, accountProofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, Keccak.MaxValue, 100, CancellationToken.None);
        Assert.That(accounts.Count, Is.GreaterThan(2));
        accounts.Dispose();
        accountProofs.Dispose();

        (accounts, accountProofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, Keccak.MaxValue, 10000, CancellationToken.None);
        Assert.That(accounts.Count, Is.GreaterThan(138));
        accounts.Dispose();
        accountProofs.Dispose();

        // TODO: Double check the threshold
        (accounts, accountProofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, Keccak.MaxValue, 720000, CancellationToken.None);
        Assert.That(accounts.Count, Is.EqualTo(10009));

        accounts.Dispose();
        accountProofs.Dispose();

        (accounts, accountProofs) =
            context.Server.GetAccountRanges(context.RootHash, Keccak.Zero, Keccak.MaxValue, 10000000, CancellationToken.None);
        Assert.That(accounts.Count, Is.EqualTo(10009));
        accounts.Dispose();
        accountProofs.Dispose();

        PathWithAccount[] accountWithStorageArray = accountWithStorage.ToArray();

        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) = context.Server.GetStorageRanges(context.RootHash, accountWithStorageArray[..1], ValueKeccak.Zero, ValueKeccak.MaxValue, 10, CancellationToken.None);
        Assert.That(slots.Count, Is.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots[0].Count, Is.EqualTo(1));
            Assert.That(proofs, Is.Not.Null);
        }

        slots.DisposeRecursive();
        proofs?.Dispose();

        (slots, proofs) = context.Server.GetStorageRanges(context.RootHash, accountWithStorageArray[..1], ValueKeccak.Zero, ValueKeccak.MaxValue, 1000000, CancellationToken.None);
        Assert.That(slots.Count, Is.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots[0].Count, Is.EqualTo(1000));
            Assert.That(proofs?.Count, Is.EqualTo(0));
        }

        slots.DisposeRecursive();
        proofs?.Dispose();

        (slots, proofs) = context.Server.GetStorageRanges(context.RootHash, accountWithStorageArray[..2], ValueKeccak.Zero, ValueKeccak.MaxValue, 10, CancellationToken.None);
        Assert.That(slots.Count, Is.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots[0].Count, Is.EqualTo(1));
            Assert.That(proofs, Is.Not.Null);
        }
        slots.DisposeRecursive();
        proofs?.Dispose();

        (slots, proofs) = context.Server.GetStorageRanges(context.RootHash, accountWithStorageArray[..2], ValueKeccak.Zero, ValueKeccak.MaxValue, 100000, CancellationToken.None);
        Assert.That(slots.Count, Is.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots[0].Count, Is.EqualTo(1000));
            Assert.That(slots[1].Count, Is.EqualTo(539));
            Assert.That(proofs, Is.Not.Null);
        }
        slots.DisposeRecursive();
        proofs?.Dispose();


        // incomplete tree will be returned as the hard limit is 2000000
        (slots, proofs) = context.Server.GetStorageRanges(context.RootHash, accountWithStorageArray, ValueKeccak.Zero, ValueKeccak.MaxValue, 3000000, CancellationToken.None);
        Assert.That(slots.Count, Is.EqualTo(8));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(slots[^1].Count, Is.LessThan(8000));
            Assert.That(proofs?.Count, Is.GreaterThan(0));
        }

        slots.DisposeRecursive();
        proofs?.Dispose();
    }

    [Test]
    public async Task TestGetAccountRange_AtSnapServingDepthBoundary_IsServable()
    {
        const int chainLength = 200;

        using BasicTestBlockchain chain = await BasicTestBlockchain.Create(builder => builder
            .AddSingleton<IFlatDbConfig>(new FlatDbConfig { Enabled = true })
            .AddSingleton<ISyncConfig>(new SyncConfig { SnapServingEnabled = true }));

        await chain.BuildSomeBlocks(chainLength);

        ISyncConfig syncConfig = chain.Container.Resolve<ISyncConfig>();
        ISnapStateServer server = chain.Container.Resolve<ISnapStateServer>();

        ulong depth = syncConfig.SnapServingMaxDepth - 1;
        ulong boundaryNumber = chain.BlockTree.Head!.Number - depth;
        BlockHeader boundary = chain.BlockTree.FindHeader(boundaryNumber, BlockTreeLookupOptions.None)!;

        (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) = server.GetAccountRanges(
            boundary.StateRoot!, Keccak.Zero, Keccak.MaxValue, 4000, CancellationToken.None);

        using (accounts)
        using (proofs)
        {
            Assert.That(accounts, Is.Not.Empty,
                $"state root of block {boundaryNumber} (head-{depth}) was not servable");
        }
    }
}
