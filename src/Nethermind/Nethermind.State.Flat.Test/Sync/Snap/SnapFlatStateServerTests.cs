// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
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
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Flat.Persistence;
using Nethermind.State.Flat.Persistence.TrieNodeLog;
using Nethermind.State.Flat.PersistedSnapshots;
using Nethermind.State.Flat.Sync.Snap;
using Nethermind.State.Snap;
using Nethermind.State.SnapServer;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test.Sync.Snap;

[TestFixture]
public class SnapFlatStateServerTests
{
    private const int RequestCount = 5000;

    private SnapshotableMemColumnsDb<FlatDbColumns> _columnsDb = null!;
    private IPersistence _persistence = null!;
    private IFlatDbManager _flatDbManager = null!;
    private IFlatStateRootIndex _stateRootIndex = null!;
    private SnapFlatStateServer _server = null!;
    private Hash256 _rootHash = null!;
    private StateId _stateId;

    [SetUp]
    public void SetUp()
    {
        _columnsDb = new SnapshotableMemColumnsDb<FlatDbColumns>();
        _persistence = new RocksDbPersistence(_columnsDb, LimboLogs.Instance, NullTrieNodeLog.Instance);

        byte[] rootRlp = BuildRootRlp(out _rootHash);
        _stateId = new StateId(0, _rootHash.ValueHash256);
        WriteStateTrieRoot(rootRlp);

        _flatDbManager = Substitute.For<IFlatDbManager>();
        _flatDbManager.GatherReadOnlySnapshotBundle(_stateId, Arg.Any<ReaderFlags>())
            .Returns(_ => new ReadOnlySnapshotBundle(new SnapshotPooledList(0), _persistence.CreateReader(), recordDetailedMetrics: false, PersistedSnapshotStack.Empty(), bufferPin: null));

        _stateRootIndex = Substitute.For<IFlatStateRootIndex>();
        _stateRootIndex.TryGetStateId(Arg.Any<Hash256>(), out Arg.Any<StateId>())
            .Returns(callInfo =>
            {
                callInfo[1] = _stateId;
                return true;
            });

        _server = new SnapFlatStateServer(_flatDbManager, _stateRootIndex, LimboLogs.Instance);
    }

    [TearDown]
    public void TearDown() => _columnsDb.Dispose();

    [Test]
    public void GetTrieNodes_RespectsHardResponseByteLimit()
    {
        PathGroup[] groups = new PathGroup[RequestCount];
        for (int i = 0; i < RequestCount; i++)
        {
            groups[i] = new PathGroup { Group = [[]] };
        }

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList(groups);
        using IByteArrayList result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!;

        // Below the lookup cap too, so this asserts the byte limit rather than that cap.
        Assert.That(result.Count, Is.LessThan(ISnapStateServer.MaxTrieNodeLookups));
    }

    [Test]
    public void GetTrieNodes_RespectsHardResponseByteLimitInStorageLoop()
    {
        // Single PathGroup with one account path followed by RequestCount empty storage paths.
        // Each iteration returns the (non-empty) storage root, so the inner reqStorage loop
        // must hit the byte limit before completing.
        using IByteArrayList result = RequestStoragePaths(slotCount: 256, storagePath: []);

        // Below the lookup cap too, so this asserts the byte limit rather than that cap.
        Assert.That(result.Count, Is.LessThan(ISnapStateServer.MaxTrieNodeLookups - 1));
    }

    [Test]
    public void GetTrieNodes_BoundsLookupsForPathsThatResolveToNothing()
    {
        // Nibbles a,b,c,d in compact form, against a storage trie that is a single leaf: every
        // one of them resolves to no node at all and contributes nothing to the response size.
        using IByteArrayList result = RequestStoragePaths(slotCount: 1, storagePath: [0x00, 0xab, 0xcd]);

        using (Assert.EnterMultipleScope())
        {
            // The account lookup takes the first of the budget, the storage lookups the rest.
            Assert.That(result.Count, Is.EqualTo(ISnapStateServer.MaxTrieNodeLookups - 1));
            Assert.That(result[0].Length, Is.Zero);
        }
    }

    [Test]
    public void GetTrieNodes_EmptyPathGroup_ReturnsNull()
    {
        // A path group with no paths is a malformed request; the whole response must be null.
        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([new PathGroup { Group = [] }]);

        IByteArrayList? result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None);

        Assert.That(result, Is.Null);
    }

    /// <summary>
    /// Paths no node can sit at, such as geth's devp2p snap-test sends (a 65-nibble account key prefix, a 55-byte path),
    /// are answered with empty slots in their positions, as the trie server answers them.
    /// </summary>
    [Test]
    public void GetTrieNodes_AnswersPathsNoNodeCanSitAtWithEmptySlots()
    {
        TestRawTrieStore trieStore = new(new MemDb());
        StateTree stateTree = new(trieStore, LimboLogs.Instance);
        Hash256 addressHash = new("0x0000000000000000000000000000000000000000000000000000000001101234");
        StorageTree storageTree = new(trieStore.GetTrieStore(addressHash), LimboLogs.Instance);
        for (int i = 0; i < 16; i++)
        {
            storageTree.Set(Keccak.Compute(i.ToBigEndianByteArray()).Bytes, Rlp.Encode((UInt256)i + 1));
        }
        storageTree.Commit();
        stateTree.Set(addressHash, Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject);
        stateTree.Set(new Hash256("0x0100000000000000000000000000000000000000000000000000000000000000"), Build.An.Account.WithBalance(2).TestObject);
        stateTree.Set(new Hash256("0x1000000000000000000000000000000000000000000000000000000000000000"), Build.An.Account.WithBalance(3).TestObject);
        stateTree.Commit();
        ServeFlatTrieState(stateTree, addressHash, storageTree);
        ISnapStateServer trieServer = new TestTrieSnapStateServer(trieStore, LimboLogs.Instance);

        // geth's makeSnapPath: the first 1 to 65 nibbles of the key and its terminator, the last one zeroed. The key's
        // leaf sits two levels down, so only the first two name nodes.
        byte[] keyNibbles = [.. Nibbles.BytesToNibbleBytes(addressHash.Bytes), 16];
        PathGroup[] groups = new PathGroup[68];
        for (int length = 1; length <= 65; length++)
        {
            byte[] nibbles = keyNibbles[..length];
            nibbles[^1] = 0;
            groups[length - 1] = new PathGroup { Group = [Nibbles.ToCompactHexEncoding(nibbles)] };
        }
        byte[] longPath = new byte[55];
        byte[] megabytePath = new byte[1 << 20];
        byte[] pathOf65Nibbles = groups[64].Group[0];
        groups[65] = new PathGroup { Group = [longPath] };
        groups[66] = new PathGroup { Group = [addressHash.BytesToArray(), [], longPath, pathOf65Nibbles, megabytePath, []] };
        // An account key too long for any account: the group gets no slots.
        groups[67] = new PathGroup { Group = [megabytePath, [], []] };

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList(groups);
        using IByteArrayList flat = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!;
        using IByteArrayList trie = trieServer.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!;
        byte[][] flatNodes = Enumerable.Range(0, flat.Count).Select(i => flat[i].ToArray()).ToArray();
        byte[] storageRootNode = storageTree.GetNodeByPath([], storageTree.RootHash)!;
        byte[][] expectedStorageNodes = [storageRootNode, [], [], [], storageRootNode];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(flatNodes, Is.EqualTo(Enumerable.Range(0, trie.Count).Select(i => trie[i].ToArray()).ToArray()));
            Assert.That(flatNodes, Has.Length.EqualTo(71), "every path keeps its slot");
            Assert.That(flatNodes[..2], Has.All.Not.Empty, "the first two key prefixes name nodes");
            Assert.That(flatNodes[2..66], Has.All.Empty);
            Assert.That(flatNodes[66..], Is.EqualTo(expectedStorageNodes), "storage paths keep their slots");
        }
    }

    /// <summary>
    /// A path with a leaf or unknown compact flag names no node, even where the walk meets a branch, whose children it
    /// must not index with the flag's terminator nibble: both servers answer it with an empty slot, as account and
    /// storage path.
    /// </summary>
    [TestCase("0x20")]
    [TestCase("0x3a")]
    [TestCase("0x4000")]
    public void GetTrieNodes_AnswersFlaggedPathsAtBranchesWithEmptySlots(string pathHex)
    {
        byte[] path = Bytes.FromHexString(pathHex);
        TestRawTrieStore trieStore = new(new MemDb());
        StateTree stateTree = new(trieStore, LimboLogs.Instance);
        Hash256 addressHash = Keccak.Compute(TestItem.AddressA.Bytes);
        StorageTree storageTree = new(trieStore.GetTrieStore(addressHash), LimboLogs.Instance);
        for (int i = 0; i < 256; i++)
        {
            storageTree.Set(Keccak.Compute(i.ToBigEndianByteArray()).Bytes, Rlp.Encode((UInt256)i + 1));
            stateTree.Set(Keccak.Compute((i + 256).ToBigEndianByteArray()), Build.An.Account.WithBalance((UInt256)i + 1).TestObject);
        }
        storageTree.Commit();
        stateTree.Set(addressHash, Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject);
        stateTree.Commit();
        ServeFlatTrieState(stateTree, addressHash, storageTree);
        ISnapStateServer trieServer = new TestTrieSnapStateServer(trieStore, LimboLogs.Instance);

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [path] },
            new PathGroup { Group = [addressHash.BytesToArray(), path, []] },
            new PathGroup { Group = [[]] }
        ]);
        using IByteArrayList flat = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!;
        using IByteArrayList trie = trieServer.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!;
        byte[][] expected = [[], [], storageTree.GetNodeByPath([], storageTree.RootHash)!, stateTree.GetNodeByPath([], stateTree.RootHash)!];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Enumerable.Range(0, flat.Count).Select(i => flat[i].ToArray()).ToArray(), Is.EqualTo(expected));
            Assert.That(Enumerable.Range(0, trie.Count).Select(i => trie[i].ToArray()).ToArray(), Is.EqualTo(expected));
        }
    }

    [Test]
    public void GetTrieNodes_MalformedCompactPaths_ReturnEmptyWithoutThrowing()
    {
        // Two accounts and two storage slots with distinct leading nibbles (0 and 1) so both
        // the state root and the storage root are branch nodes, exercising branch-nibble bounds
        // and distinguishing skipped overlong lookups from ordinary trie misses in both loops.
        Hash256 account0 = new("0000000000000000000000000000000000000000000000000000000000000001");
        Hash256 account1 = new("1000000000000000000000000000000000000000000000000000000000000001");
        Hash256 slot0 = new("0000000000000000000000000000000000000000000000000000000000000001");
        Hash256 slot1 = new("1000000000000000000000000000000000000000000000000000000000000001");

        using MemDb trieDb = new();
        TestRawTrieStore trieStore = new(trieDb);
        StorageTree storageTree = new(trieStore.GetTrieStore(account0), LimboLogs.Instance);
        storageTree.Set(slot0, Rlp.Encode((UInt256)1), rlpEncode: false);
        storageTree.Set(slot1, Rlp.Encode((UInt256)2), rlpEncode: false);
        storageTree.Commit();

        StateTree stateTree = new(trieStore, LimboLogs.Instance);
        stateTree.Set(account0, Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject);
        stateTree.Set(account1, Build.An.Account.WithBalance(2).TestObject);
        stateTree.Commit();

        _rootHash = stateTree.RootHash;
        _stateId = new StateId(0, _rootHash.ValueHash256);
        SubstitutablePersistenceReader reader = Substitute.For<SubstitutablePersistenceReader>();
        reader.TryLoadStateRlp(Arg.Any<TreePath>(), Arg.Any<ReadFlags>())
            .Returns(ci => stateTree.GetNodeByPath(((TreePath)ci[0]).ToNibble()));
        reader.TryLoadStorageRlp(Arg.Any<Hash256>(), Arg.Any<TreePath>(), Arg.Any<ReadFlags>())
            .Returns(ci => account0.Equals(ci[0]) ? storageTree.GetNodeByPath(((TreePath)ci[1]).ToNibble()) : null);
        _flatDbManager.GatherReadOnlySnapshotBundle(_stateId, Arg.Any<ReaderFlags>())
            .Returns(_ => new ReadOnlySnapshotBundle(new SnapshotPooledList(0), reader, recordDetailedMetrics: false, PersistedSnapshotStack.Empty(), bufferPin: null));

        byte[] account0Bytes = account0.BytesToArray();
        byte[] overlongBoundaryPath = new byte[Hash256.Size + 2];
        byte[] overlongPath = new byte[128];
        byte[] validMaxLengthMissPath = new byte[Hash256.Size + 1];
        validMaxLengthMissPath[1] = 0xFF; // Leading nibble 0xF is absent on both branch roots.
        byte[] leafTerminatorPath = [0x20];

        // 1. Account loop: overlong paths skip state trie lookups altogether.
        reader.ClearReceivedCalls();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [overlongBoundaryPath] },
            new PathGroup { Group = [overlongPath] }
        ]))
        using (IByteArrayList result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.Zero);
            reader.DidNotReceive().TryLoadStateRlp(Arg.Any<TreePath>(), Arg.Any<ReadFlags>());
            reader.DidNotReceive().TryLoadStorageRlp(Arg.Any<Hash256>(), Arg.Any<TreePath>(), Arg.Any<ReadFlags>());
        }

        // 2. Account loop: max-length (33-byte) absent path performs a real state trie lookup and misses.
        reader.ClearReceivedCalls();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [validMaxLengthMissPath] }
        ]))
        using (IByteArrayList result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0].Length, Is.Zero);
            reader.Received().TryLoadStateRlp(TreePath.Empty, Arg.Any<ReadFlags>());
        }

        // 3. Account loop: leaf-terminator nibble (16) on a branch root returns empty without throwing or aborting.
        reader.ClearReceivedCalls();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [leafTerminatorPath] },
            new PathGroup { Group = [[]] }
        ]))
        using (IByteArrayList result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.GreaterThan(0));
            reader.Received().TryLoadStateRlp(TreePath.Empty, Arg.Any<ReadFlags>());
        }

        // 4. Storage loop: overlong storage paths resolve the account but skip storage trie lookups.
        reader.ClearReceivedCalls();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [account0Bytes, overlongBoundaryPath, overlongPath] }
        ]))
        using (IByteArrayList result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.Zero);
            reader.Received().TryLoadStateRlp(TreePath.Empty, Arg.Any<ReadFlags>());
            reader.DidNotReceive().TryLoadStorageRlp(Arg.Any<Hash256>(), Arg.Any<TreePath>(), Arg.Any<ReadFlags>());
        }

        // 5. Storage loop: max-length (33-byte) absent storage path performs a real storage lookup and misses.
        reader.ClearReceivedCalls();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [account0Bytes, validMaxLengthMissPath] }
        ]))
        using (IByteArrayList result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(1));
            Assert.That(result[0].Length, Is.Zero);
            reader.Received().TryLoadStorageRlp(account0, TreePath.Empty, Arg.Any<ReadFlags>());
        }

        // 6. Storage loop: leaf-terminator nibble (16) on a storage branch root returns empty without throwing or aborting.
        reader.ClearReceivedCalls();
        using (RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([
            new PathGroup { Group = [account0Bytes, leafTerminatorPath, []] }
        ]))
        using (IByteArrayList result = _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!)
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(2));
            Assert.That(result[0].Length, Is.Zero);
            Assert.That(result[1].Length, Is.GreaterThan(0));
            reader.Received().TryLoadStorageRlp(account0, TreePath.Empty, Arg.Any<ReadFlags>());
        }
    }

    [Test]
    public void GetStorageRanges_ReturnsEmpty_WhenIndexedStateIsConcurrentlyRemoved()
    {
        _flatDbManager.GatherReadOnlySnapshotBundle(_stateId, Arg.Any<ReaderFlags>())
            .Returns(_ => throw new StateNotRetainedException($"State {_stateId} no longer exists; concurrently removed."));

        (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) =
            _server.GetStorageRanges(_rootHash, [], null, null, 1, CancellationToken.None);
        using (slots)
        using (proofs)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(slots, Is.Empty);
                Assert.That(proofs, Is.Empty);
            }
        }
    }

    [Test]
    public void GetTrieNodes_AccountWithCode_PreservesStorageRoot([Values] bool hasCode)
    {
        using IByteArrayList result = RequestStoragePaths(slotCount: 1, storagePath: [], hasCode: hasCode);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(ISnapStateServer.MaxTrieNodeLookups - 1), "the account code hash does not change storage trie lookups");
            Assert.That(result[0].Length, Is.GreaterThan(0), "a present storage root returns its persisted trie node");
        }
    }

    [Test]
    public void GetStorageResponses_MalformedAccount_PreservesDecodeError([Values] bool truncateCodeHash)
    {
        Hash256 accountPath = TestItem.AddressA.ToAccountPath.ToCommitment();
        byte[] accountRlp = truncateCodeHash
            ? AccountDecoder.Instance.Encode(Account.TotallyEmpty)[..^1]
            : [0xc4, 0x80, 0x80, 0xa0];
        byte[] stateRootRlp = BuildSingleAccountStateRoot(accountPath, accountRlp, out _rootHash);
        _stateId = new StateId(0, _rootHash.ValueHash256);
        _flatDbManager.GatherReadOnlySnapshotBundle(_stateId, Arg.Any<ReaderFlags>())
            .Returns(_ => new ReadOnlySnapshotBundle(new SnapshotPooledList(0), _persistence.CreateReader(), recordDetailedMetrics: false, PersistedSnapshotStack.Empty(), bufferPin: null));
        WriteStateTrieRoot(stateRootRlp);
        RlpReaderException expected = Assert.Throws<RlpReaderException>(() => AccountDecoder.Instance.Decode(accountRlp))!;
        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList(
            [new PathGroup { Group = [accountPath.BytesToArray(), []] }]);
        PathWithAccount[] accounts = [new(accountPath, AccountStruct.TotallyEmpty)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None),
                Throws.TypeOf<RlpReaderException>().With.Message.EqualTo(expected.Message), "malformed trie payloads retain the account decoder error");
            Assert.That(() => _server.GetStorageRanges(_rootHash, accounts, null, null, 4000, CancellationToken.None),
                Throws.TypeOf<RlpReaderException>().With.Message.EqualTo(expected.Message), "malformed range payloads retain the account decoder error");
        }
    }

    [Test]
    public void RangeRequests_ReadTrieNodesAheadFromFullScanBundle([Values] bool storageRanges)
    {
        Hash256 addressHash = Keccak.Compute(TestItem.AddressA.Bytes);
        Hash256 storageRoot = BuildAndPersistStorageRoot(addressHash, slotCount: 1, out byte[] storageRootRlp);
        Account account = Build.An.Account.WithBalance(1).WithStorageRoot(storageRoot).TestObject;
        byte[] stateRootRlp = BuildSingleAccountStateRoot(addressHash, AccountDecoder.Instance.Encode(account), out _rootHash);
        _stateId = new StateId(0, _rootHash.ValueHash256);
        WriteState(stateRootRlp, addressHash, storageRootRlp);

        using IPersistence.IPersistenceReader inner = _persistence.CreateReader();
        SubstitutablePersistenceReader reader = Substitute.For<SubstitutablePersistenceReader>();
        reader.TryLoadStateRlp(Arg.Any<TreePath>(), Arg.Any<ReadFlags>())
            .Returns(ci => inner.LoadStateRlp((TreePath)ci[0], (ReadFlags)ci[1]));
        reader.TryLoadStorageRlp(Arg.Any<Hash256>(), Arg.Any<TreePath>(), Arg.Any<ReadFlags>())
            .Returns(ci => inner.LoadStorageRlp((Hash256)ci[0], (TreePath)ci[1], (ReadFlags)ci[2]));
        _flatDbManager.GatherReadOnlySnapshotBundle(_stateId, Arg.Any<ReaderFlags>())
            .Returns(_ => new ReadOnlySnapshotBundle(new SnapshotPooledList(0), reader, recordDetailedMetrics: false, PersistedSnapshotStack.Empty(), bufferPin: null));

        if (storageRanges)
        {
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> slots, IByteArrayList? proofs) =
                _server.GetStorageRanges(_rootHash, [new PathWithAccount(addressHash, account.ToStruct())], null, null, 4000, CancellationToken.None);
            using (proofs)
            {
                Assert.That(slots, Has.Count.EqualTo(1));
            }

            slots.DisposeRecursive();

            reader.Received().TryLoadStorageRlp(addressHash, Arg.Any<TreePath>(), ReadFlags.HintReadAhead | ReadFlags.HintCacheMiss);
        }
        else
        {
            (IOwnedReadOnlyList<PathWithAccount> accounts, IByteArrayList proofs) =
                _server.GetAccountRanges(_rootHash, ValueKeccak.Zero, null, 4000, CancellationToken.None);
            using (accounts)
            using (proofs)
            {
                Assert.That(accounts, Has.Count.EqualTo(1));
            }

            reader.Received().TryLoadStateRlp(Arg.Any<TreePath>(), ReadFlags.HintReadAhead | ReadFlags.HintCacheMiss);
        }

        _flatDbManager.Received(1).GatherReadOnlySnapshotBundle(_stateId, ReaderFlags.FullScan);
    }

    [Test]
    public void RangeRequests_MatchDirectTrieTraversal([Values] bool storageRanges)
    {
        TestRawTrieStore trieStore = new(new MemDb());
        StateTree stateTree = new(trieStore, LimboLogs.Instance);
        Hash256 addressHash = Keccak.Compute(TestItem.AddressA.Bytes);
        StorageTree storageTree = new(trieStore.GetTrieStore(addressHash), LimboLogs.Instance);
        for (int i = 0; i < 1000; i++)
        {
            Hash256 key = Keccak.Compute(i.ToBigEndianByteArray());
            stateTree.Set(key, Build.An.Account.WithBalance((UInt256)i).TestObject);
            storageTree.Set(key.Bytes, Rlp.Encode((UInt256)i + 1));
        }
        storageTree.Commit();
        Account account = Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject;
        stateTree.Set(addressHash, account);
        stateTree.Commit();

        ServeFlatTrieState(stateTree, addressHash, storageTree);

        // Starting mid-range and stopping at the byte limit, so both boundaries need proofs.
        ValueHash256 startingHash = new("0x4000000000000000000000000000000000000000000000000000000000000000");
        if (storageRanges)
        {
            PathWithAccount[] accounts = [new(addressHash, account.ToStruct())];
            (IOwnedReadOnlyList<IOwnedReadOnlyList<PathWithStorageSlot>> flatSlots, IByteArrayList? flatProofs) =
                _server.GetStorageRanges(_rootHash, accounts, startingHash, null, 4000, CancellationToken.None);
            using EncodedStorageRanges trieSlots = new(1);
            using IOwnedReadOnlyList<byte[]> trieProofs = CollectRange(trieSlots.Collector, addressHash, storageTree.RootHash);
            Assert.That(trieSlots.TryCompleteAccount(), Is.True);
            using (flatProofs)
            using (Assert.EnterMultipleScope())
            {
                Assert.That(flatSlots.Single().Select(static s => (s.Path, s.SlotRlpValue)), Is.EqualTo(trieSlots.Single().Select(static s => (s.Path, s.SlotRlpValue))));
                Assert.That(ToArrays(flatProofs!), Is.EqualTo(trieProofs.ToArray()).And.Not.Empty);
            }

            flatSlots.DisposeRecursive();
        }
        else
        {
            (IOwnedReadOnlyList<PathWithAccount> flatAccounts, IByteArrayList flatProofs) =
                _server.GetAccountRanges(_rootHash, startingHash, null, 4000, CancellationToken.None);
            AccountCollector collector = new(4000);
            using IOwnedReadOnlyList<byte[]> trieProofs = CollectRange(collector);
            using EncodedSnapEntries<PathWithAccount> trieAccounts = collector.Accounts;
            using (flatAccounts)
            using (flatProofs)
            using (Assert.EnterMultipleScope())
            {
                Assert.That(flatAccounts.Select(static a => (a.Path, a.Account.Balance)), Is.EqualTo(trieAccounts.Select(static a => (a.Path, a.Account.Balance))).And.Not.Empty);
                Assert.That(ToArrays(flatProofs), Is.EqualTo(trieProofs.ToArray()).And.Not.Empty);
            }
        }

        IOwnedReadOnlyList<byte[]> CollectRange(RangeQueryVisitor.ILeafValueCollector collector, Hash256? storage = null, Hash256? root = null)
        {
            PatriciaTree tree = new(trieStore, LimboLogs.Instance);
            using RangeQueryVisitor visitor = new(startingHash, ValueKeccak.MaxValue, collector, 4000,
                ISnapStateServer.HardResponseNodeLimit, ReadFlags.HintCacheMiss, CancellationToken.None);
            tree.Accept(new NodeRecordVisitorAdapter<TreePathContext>(visitor), stateTree.RootHash, new VisitingOptions(), storageAddr: storage, storageRoot: root);
            return visitor.GetProofs();
        }

        static byte[][] ToArrays(IByteArrayList list) => Enumerable.Range(0, list.Count).Select(i => list[i].ToArray()).ToArray();
    }

    public enum RangeFailure
    {
        MalformedAccountLeaf,
        MissingStorageTrie,
        MalformedStorageAccount
    }

    [Test]
    public void RangeRequests_ReturnPooledEntries_WhenTraversalThrows([Values] RangeFailure failure)
    {
        TestRawTrieStore trieStore = new(new MemDb());
        StateTree stateTree = new(trieStore, LimboLogs.Instance);
        Hash256 addressHash = TestItem.KeccakA;
        StorageTree storageTree = new(trieStore.GetTrieStore(addressHash), LimboLogs.Instance);
        for (int i = 0; i < 10_000; i++)
        {
            Hash256 key = Keccak.Compute(i.ToBigEndianByteArray());
            stateTree.Set(key, Build.An.Account.WithBalance((UInt256)i).TestObject);
            storageTree.Set(key.Bytes, Rlp.Encode(key.BytesToArray()));
        }
        storageTree.Commit();
        stateTree.Set(addressHash, Build.An.Account.WithBalance(1).WithStorageRoot(storageTree.RootHash).TestObject);

        // The first account fills a large slot buffer, and the request then fails at the second account.
        Hash256 failingPath = Keccak.MaxValue;
        byte[] failingLeaf = failure switch
        {
            RangeFailure.MalformedAccountLeaf => [0xc0],
            RangeFailure.MissingStorageTrie => AccountDecoder.Instance.Encode(Build.An.Account.WithBalance(1).WithStorageRoot(TestItem.KeccakB).TestObject),
            _ => [0xc4, 0x80, 0x80, 0xa0]
        };
        stateTree.Set(failingPath.Bytes, failingLeaf);
        stateTree.Commit();
        ServeFlatTrieState(stateTree, addressHash, storageTree);
        ISnapStateServer server = _server;
        PathWithAccount[] accounts = [new(addressHash, default), new(failingPath, default)];

        using SharedByteBufferRentals rentals = new(minimumLength: 1 << 19);
        Action request = failure == RangeFailure.MalformedAccountLeaf
            ? () => server.GetAccountRanges(_rootHash, Keccak.Zero, null, ISnapStateServer.HardResponseByteLimit, CancellationToken.None)
            : () => server.GetStorageRanges(_rootHash, accounts, null, null, ISnapStateServer.HardResponseByteLimit, CancellationToken.None);
        Type expected = failure == RangeFailure.MissingStorageTrie ? typeof(TrieException) : typeof(RlpReaderException);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => request(), Throws.TypeOf(expected));
            Assert.That(rentals.RentCount, Is.Positive, "the collector rents a large buffer");
            Assert.That(rentals.Outstanding, Is.Empty, "the collected entries go back to the pool");
        }
    }

    /// <summary>
    /// Serves the trie state from the flat server as well: its persistence reader reads the nodes from the trie, and the
    /// storage nodes of <paramref name="addressHash"/> only.
    /// </summary>
    private void ServeFlatTrieState(StateTree stateTree, Hash256 addressHash, StorageTree storageTree)
    {
        _rootHash = stateTree.RootHash;
        _stateId = new StateId(0, _rootHash.ValueHash256);
        SubstitutablePersistenceReader reader = Substitute.For<SubstitutablePersistenceReader>();
        reader.TryLoadStateRlp(Arg.Any<TreePath>(), Arg.Any<ReadFlags>())
            .Returns(ci => stateTree.GetNodeByPath(((TreePath)ci[0]).ToNibble()));
        reader.TryLoadStorageRlp(Arg.Any<Hash256>(), Arg.Any<TreePath>(), Arg.Any<ReadFlags>())
            .Returns(ci => addressHash.Equals(ci[0]) ? storageTree.GetNodeByPath(((TreePath)ci[1]).ToNibble()) : null);
        _flatDbManager.GatherReadOnlySnapshotBundle(_stateId, Arg.Any<ReaderFlags>())
            .Returns(_ => new ReadOnlySnapshotBundle(new SnapshotPooledList(0), reader, recordDetailedMetrics: false, PersistedSnapshotStack.Empty(), bufferPin: null));
    }

    /// <summary>
    /// Rebuilds the state with a single account whose storage root is persisted, so the storage
    /// inner loop is actually reached (state-tree navigation needs the leaf, not just the root),
    /// then asks for <see cref="RequestCount"/> copies of <paramref name="storagePath"/>.
    /// </summary>
    private IByteArrayList RequestStoragePaths(int slotCount, byte[] storagePath, bool hasCode = false)
    {
        Hash256 addressHash = Keccak.Compute(TestItem.AddressA.Bytes);
        Hash256 storageRoot = BuildAndPersistStorageRoot(addressHash, slotCount, out byte[] storageRootRlp);
        Account account = Build.An.Account.WithBalance(1).WithStorageRoot(storageRoot).TestObject;
        if (hasCode)
        {
            account = account.WithChangedCodeHash(TestItem.KeccakA);
        }
        byte[] stateRootRlp = BuildSingleAccountStateRoot(addressHash, AccountDecoder.Instance.Encode(account), out _rootHash);
        _stateId = new StateId(0, _rootHash.ValueHash256);

        _flatDbManager.GatherReadOnlySnapshotBundle(_stateId, Arg.Any<ReaderFlags>())
            .Returns(_ => new ReadOnlySnapshotBundle(new SnapshotPooledList(0), _persistence.CreateReader(), recordDetailedMetrics: false, PersistedSnapshotStack.Empty(), bufferPin: null));

        WriteState(stateRootRlp, addressHash, storageRootRlp);

        byte[][] group = new byte[RequestCount + 1][];
        group[0] = addressHash.Bytes.ToArray();
        for (int i = 1; i <= RequestCount; i++) group[i] = storagePath;

        using RlpPathGroupList pathSet = PathGroup.EncodeToRlpPathGroupList([new PathGroup { Group = group }]);
        return _server.GetTrieNodes(pathSet, _rootHash, CancellationToken.None)!;
    }

    private static byte[] BuildRootRlp(out Hash256 rootHash)
    {
        MemoryNodeStorage trieDb = new();
        RawScopedTrieStore trieStore = new(trieDb);
        StateTree tree = new(trieStore, LimboLogs.Instance);

        for (int i = 0; i < 1000; i++)
        {
            tree.Set(Keccak.Compute(i.ToBigEndianByteArray()), Build.An.Account.WithBalance((UInt256)i).TestObject);
        }

        tree.Commit();
        rootHash = tree.RootHash;
        return tree.GetNodeByPath([], rootHash)!;
    }

    private static Hash256 BuildAndPersistStorageRoot(Hash256 addressHash, int slotCount, out byte[] rootRlp)
    {
        MemoryNodeStorage storageDb = new();
        RawScopedTrieStore storageStore = new(storageDb, addressHash);
        StorageTree storageTree = new(storageStore, Keccak.EmptyTreeHash, LimboLogs.Instance);

        // Enough slots gives a root branch whose 16 children are all hash references, the widest
        // node the loop can repeat; a single slot gives a leaf root that any non-empty path
        // misses without touching a child node.
        for (int i = 0; i < slotCount; i++)
        {
            storageTree.Set(Keccak.Compute(i.ToBigEndianByteArray()).Bytes, Rlp.Encode((UInt256)i + 1));
        }

        storageTree.Commit();
        rootRlp = storageTree.GetNodeByPath([], storageTree.RootHash)!;
        return storageTree.RootHash;
    }

    private static byte[] BuildSingleAccountStateRoot(Hash256 addressHash, byte[] accountRlp, out Hash256 rootHash)
    {
        MemoryNodeStorage trieDb = new();
        RawScopedTrieStore trieStore = new(trieDb);
        StateTree tree = new(trieStore, LimboLogs.Instance);

        tree.Set(addressHash.Bytes, accountRlp);

        tree.Commit();
        rootHash = tree.RootHash;
        return tree.GetNodeByPath([], rootHash)!;
    }

    private void WriteStateTrieRoot(byte[] rootRlp)
    {
        StateId currentState;
        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
        {
            currentState = reader.CurrentState;
        }

        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(currentState, _stateId, WriteFlags.DisableWAL);
        batch.SetStateTrieNode(TreePath.Empty, rootRlp);
    }

    private void WriteState(byte[] stateRootRlp, Hash256 storageAddressHash, byte[] storageRootRlp)
    {
        StateId currentState;
        using (IPersistence.IPersistenceReader reader = _persistence.CreateReader())
        {
            currentState = reader.CurrentState;
        }

        using IPersistence.IWriteBatch batch = _persistence.CreateWriteBatch(currentState, _stateId, WriteFlags.DisableWAL);
        batch.SetStateTrieNode(TreePath.Empty, stateRootRlp);
        batch.SetStorageTrieNode(storageAddressHash, TreePath.Empty, storageRootRlp);
    }
}
