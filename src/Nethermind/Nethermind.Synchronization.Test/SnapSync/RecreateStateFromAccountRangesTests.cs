// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable disable

using System;
using System.Collections.Generic;
using System.Linq;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.State.Proofs;
using Nethermind.State.Snap;
using Nethermind.Synchronization.SnapSync;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.Synchronization.Test.SnapSync;

[TestFixture]
public class RecreateStateFromAccountRangesTests
{
    private StateTree _inputTree;

    [OneTimeSetUp]
    public void Setup() =>
        _inputTree = TestItem.Tree.GetStateTree();

    private ContainerBuilder CreateContainerBuilder() =>
        new ContainerBuilder()
            .AddModule(new TestSynchronizerModule(new TestSyncConfig()))
            .AddSingleton<ISnapTestHelper, FlatSnapTestHelper>()
            ;

    private IContainer CreateContainer() =>
        CreateContainerBuilder().Build();

    private byte[][] CreateProofForPath(ReadOnlySpan<byte> path, StateTree tree = null)
    {
        AccountProofCollector accountProofCollector = new(path);
        tree ??= _inputTree;
        tree.Accept(accountProofCollector, tree.RootHash);
        return accountProofCollector.BuildResult().Proof;
    }

    //[Test]
    public void Test01()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        byte[][] firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[0].Path.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);

        MemDb db = new();
        IScopedTrieStore store = new RawScopedTrieStore(new TestNodeStorage(db));
        StateTree tree = new(store, LimboLogs.Instance);

        IList<TrieNode> nodes = [];
        TreePath emptyPath = TreePath.Empty;

        for (int i = 0; i < (firstProof!).Length; i++)
        {
            byte[] nodeBytes = (firstProof!)[i];
            TrieNode node = new(NodeType.Unknown, nodeBytes);
            node.ResolveKey(store, ref emptyPath);

            nodes.Add(node);
            if (i < (firstProof!).Length - 1)
            {
                //IBatch batch = store.GetOrStartNewBatch();
                //batch[node.Keccak!.Bytes] = nodeBytes;
                //db.Set(node.Keccak!, nodeBytes);
            }
        }

        for (int i = 0; i < (lastProof!).Length; i++)
        {
            byte[] nodeBytes = (lastProof!)[i];
            TrieNode node = new(NodeType.Unknown, nodeBytes);
            node.ResolveKey(store, ref emptyPath);

            nodes.Add(node);
            if (i < (lastProof!).Length - 1)
            {
                //IBatch batch = store.GetOrStartNewBatch();
                //batch[node.Keccak!.Bytes] = nodeBytes;
                //db.Set(node.Keccak!, nodeBytes);
            }
        }

        tree.RootRef = nodes[0];

        tree.Set(TestItem.Tree.AccountsWithPaths[0].Path, TestItem.Tree.AccountsWithPaths[0].Account.ToAccount());
        tree.Set(TestItem.Tree.AccountsWithPaths[1].Path, TestItem.Tree.AccountsWithPaths[1].Account.ToAccount());
        tree.Set(TestItem.Tree.AccountsWithPaths[2].Path, TestItem.Tree.AccountsWithPaths[2].Account.ToAccount());
        tree.Set(TestItem.Tree.AccountsWithPaths[3].Path, TestItem.Tree.AccountsWithPaths[3].Account.ToAccount());
        tree.Set(TestItem.Tree.AccountsWithPaths[4].Path, TestItem.Tree.AccountsWithPaths[4].Account.ToAccount());
        tree.Set(TestItem.Tree.AccountsWithPaths[5].Path, TestItem.Tree.AccountsWithPaths[5].Account.ToAccount());

        tree.Commit();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(tree.RootHash, Is.EqualTo(_inputTree.RootHash));
            Assert.That(db.Keys.Count, Is.EqualTo(6));  // we don't persist proof nodes (boundary nodes)
            Assert.That(db.KeyExists(rootHash), Is.False); // the root node is a part of the proof nodes
        }
    }

    [Test]
    public void RecreateAccountStateFromOneRangeWithNonExistenceProof()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        byte[][] firstProof = CreateProofForPath(Keccak.Zero.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);

        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        AddRangeResult result = snapProvider.AddAccountRange(1, rootHash, Keccak.Zero, TestItem.Tree.AccountsWithPaths, new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(10));  // we persist proof nodes (boundary nodes) via stitching
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False);
        }
    }

    [Test]
    public void RecreateAccountStateFromOneRangeWithExistenceProof()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        byte[][] firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[0].Path.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);

        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        AddRangeResult result = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[0].Path, TestItem.Tree.AccountsWithPaths, new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(10));  // we persist proof nodes (boundary nodes) via stitching
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False);
        }
    }

    [Test]
    public void RecreateAccountStateFromOneRangeWithoutProof()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        AddRangeResult result = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[0].Path, TestItem.Tree.AccountsWithPaths);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(10));  // we don't have the proofs so we persist all nodes
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False); // the root node is NOT a part of the proof nodes
        }
    }

    [TestCase("ffffffff", TestName = "undecodable RLP")]
    [TestCase("c28080", TestName = "valid RLP list, invalid trie node")]
    public void AddAccountRange_with_malformed_proof_is_rejected_and_does_not_throw(string corruptProofNodeHex)
    {
        Hash256 rootHash = _inputTree.RootHash;

        byte[][] firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[0].Path.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);
        firstProof[0] = Bytes.FromHexString(corruptProofNodeHex);

        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();

        AddRangeResult result = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[0].Path, TestItem.Tree.AccountsWithPaths,
            new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof.Length + lastProof.Length, firstProof.Concat(lastProof))));

        Assert.That(result, Is.EqualTo(AddRangeResult.InvalidProof));
    }

    [Test]
    public void RecreateAccountStateFromMultipleRange()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        // output state
        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        byte[][] firstProof = CreateProofForPath(Keccak.Zero.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[1].Path.Bytes);

        AddRangeResult result1 = snapProvider.AddAccountRange(1, rootHash, Keccak.Zero, TestItem.Tree.AccountsWithPaths[0..2], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(2));

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[2].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[3].Path.Bytes);

        AddRangeResult result2 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[2].Path, TestItem.Tree.AccountsWithPaths[2..4], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(4));  // we don't persist proof nodes (boundary nodes)

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[4].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);

        AddRangeResult result3 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[4].Path, TestItem.Tree.AccountsWithPaths[4..6], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result1, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result2, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result3, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(8));  // we persist proof nodes (boundary nodes) via stitching
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False);
        }
    }

    [Test]
    public void RecreateAccountStateFromMultipleRange_InReverseOrder()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        // output state
        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        byte[][] firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[4].Path.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);
        AddRangeResult result3 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[4].Path, TestItem.Tree.AccountsWithPaths[4..6], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(4));

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[2].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[3].Path.Bytes);
        AddRangeResult result2 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[2].Path, TestItem.Tree.AccountsWithPaths[2..4], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(6));  // we don't persist proof nodes (boundary nodes)

        firstProof = CreateProofForPath(Keccak.Zero.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[1].Path.Bytes);
        AddRangeResult result1 = snapProvider.AddAccountRange(1, rootHash, Keccak.Zero, TestItem.Tree.AccountsWithPaths[0..2], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result1, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result2, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result3, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(8));  // we persist proof nodes (boundary nodes) via stitching
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False);
        }
    }

    [Test]
    public void RecreateAccountStateFromMultipleRange_OutOfOrder()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        // output state
        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        byte[][] firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[4].Path.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);
        AddRangeResult result3 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[4].Path, TestItem.Tree.AccountsWithPaths[4..6], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(4));

        firstProof = CreateProofForPath(Keccak.Zero.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[1].Path.Bytes);
        AddRangeResult result1 = snapProvider.AddAccountRange(1, rootHash, Keccak.Zero, TestItem.Tree.AccountsWithPaths[0..2], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(6));  // we don't persist proof nodes (boundary nodes)

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[2].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[3].Path.Bytes);
        AddRangeResult result2 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[2].Path, TestItem.Tree.AccountsWithPaths[2..4], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result1, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result2, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result3, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(8));  // we persist proof nodes (boundary nodes) via stitching
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False);
        }
    }

    [Test]
    public void RecreateAccountStateFromMultipleOverlappingRange()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        // output state
        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        byte[][] firstProof = CreateProofForPath(Keccak.Zero.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[2].Path.Bytes);

        AddRangeResult result1 = snapProvider.AddAccountRange(1, rootHash, Keccak.Zero, TestItem.Tree.AccountsWithPaths[0..3], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(3));

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[2].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[3].Path.Bytes);

        AddRangeResult result2 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[2].Path, TestItem.Tree.AccountsWithPaths[2..4], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[3].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[4].Path.Bytes);

        AddRangeResult result3 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[3].Path, TestItem.Tree.AccountsWithPaths[3..5], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(6));  // we don't persist proof nodes (boundary nodes)

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[4].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);

        AddRangeResult result4 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[4].Path, TestItem.Tree.AccountsWithPaths[4..6], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result1, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result2, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result3, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result4, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(10));  // we persist proof nodes (boundary nodes) via stitching
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False);
        }
    }

    [Test]
    public void CorrectlyDetermineHasMoreChildren()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        // output state
        byte[][] firstProof = CreateProofForPath(Keccak.Zero.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[1].Path.Bytes);
        IByteArrayList proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof.Length + lastProof.Length, firstProof.Concat(lastProof)));

        using IContainer container = CreateContainer();
        ISnapTrieFactory factory = container.Resolve<ISnapTrieFactory>();

        PathWithAccount[] receiptAccounts = TestItem.Tree.AccountsWithPaths[0..2];

        bool HasMoreChildren(ValueHash256 limitHash)
        {
            (AddRangeResult _, bool moreChildrenToRight, ArrayPoolList<PathWithAccount> accountsWithStorage,
                ArrayPoolList<ValueHash256> codeHashes, Hash256 _) =
                SnapProviderHelper.AddAccountRange(factory, 0, rootHash, Keccak.Zero, limitHash.ToCommitment(), receiptAccounts, proofs);
            accountsWithStorage?.Dispose();
            codeHashes?.Dispose();
            return moreChildrenToRight;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasMoreChildren(TestItem.Tree.AccountsWithPaths[1].Path), Is.False);
            Assert.That(HasMoreChildren(TestItem.Tree.AccountsWithPaths[2].Path), Is.True); //expect leaves exactly at limit path to be included
            Assert.That(HasMoreChildren(TestItem.Tree.AccountsWithPaths[3].Path), Is.True);
            Assert.That(HasMoreChildren(TestItem.Tree.AccountsWithPaths[4].Path), Is.True);
        }

        UInt256 between1and2 = new(TestItem.Tree.AccountsWithPaths[1].Path.Bytes, true);
        between1and2 += 5;

        Assert.That(HasMoreChildren(new Hash256(between1and2.ToBigEndian())), Is.False);

        UInt256 between2and3 = new(TestItem.Tree.AccountsWithPaths[2].Path.Bytes, true);
        between2and3 -= 1;

        Assert.That(HasMoreChildren(new Hash256(between2and3.ToBigEndian())), Is.True);
    }

    [Test]
    public void CorrectlyDetermineMaxKeccakExist()
    {
        StateTree tree = new(new TestRawTrieStore(new MemDb()), LimboLogs.Instance);

        PathWithAccount ac1 = new(Keccak.Zero, Build.An.Account.WithBalance(1).TestObject.ToStruct());
        PathWithAccount ac2 = new(Keccak.Compute("anything"), Build.An.Account.WithBalance(2).TestObject.ToStruct());
        PathWithAccount ac3 = new(Keccak.MaxValue, Build.An.Account.WithBalance(2).TestObject.ToStruct());

        tree.Set(ac1.Path, ac1.Account.ToAccount());
        tree.Set(ac2.Path, ac2.Account.ToAccount());
        tree.Set(ac3.Path, ac3.Account.ToAccount());
        tree.Commit();

        Hash256 rootHash = tree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        // output state
        byte[][] firstProof = CreateProofForPath(ac1.Path.Bytes, tree);
        byte[][] lastProof = CreateProofForPath(ac2.Path.Bytes, tree);
        IByteArrayList proofs = new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof.Length + lastProof.Length, firstProof.Concat(lastProof)));

        using IContainer container = CreateContainer();
        ISnapTrieFactory factory = container.Resolve<ISnapTrieFactory>();

        PathWithAccount[] receiptAccounts = { ac1, ac2 };

        bool HasMoreChildren(ValueHash256 limitHash)
        {
            (AddRangeResult _, bool moreChildrenToRight, ArrayPoolList<PathWithAccount> accountsWithStorage,
                ArrayPoolList<ValueHash256> codeHashes, Hash256 _) =
                SnapProviderHelper.AddAccountRange(factory, 0, rootHash, Keccak.Zero, limitHash.ToCommitment(), receiptAccounts, proofs);
            accountsWithStorage?.Dispose();
            codeHashes?.Dispose();
            return moreChildrenToRight;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasMoreChildren(ac1.Path), Is.False);
            Assert.That(HasMoreChildren(ac2.Path), Is.False);
        }

        UInt256 between2and3 = new(ac2.Path.Bytes, true);
        between2and3 += 5;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(HasMoreChildren(new Hash256(between2and3.ToBigEndian())), Is.False);

            // The special case
            Assert.That(HasMoreChildren(Keccak.MaxValue), Is.True);
        }
    }

    [Test]
    public void LeafProofNodesAtBoundaryDoNotBreakRootHash()
    {
        // Build a tree with many accounts spread across different prefixes — this creates
        // leaf proof nodes at range boundaries. With the keccak-only leaf change, these leaves
        // are referenced by hash rather than fully added to the boundary list.
        // The root hash verification inside AddAccountRange validates correctness.
        StateTree inputTree = new(new TestRawTrieStore(new MemDb()), LimboLogs.Instance);
        TestItem.Tree.FillStateTreeMultipleAccount(inputTree, 100);
        Hash256 rootHash = inputTree.RootHash;

        List<PathWithAccount> allAccounts = [];
        for (int i = 0; i < 100; i++)
        {
            Hash256 path = Keccak.Compute(i.ToBigEndianByteArray());
            Account acc = Build.An.Account.WithBalance((UInt256)i).TestObject;
            allAccounts.Add(new PathWithAccount(path, acc.ToStruct()));
        }
        allAccounts.Sort((a, b) => a.Path.CompareTo(b.Path));

        using IContainer container = CreateContainer();
        ISnapTrieFactory factory = container.Resolve<ISnapTrieFactory>();

        // Add first half
        PathWithAccount[] firstHalf = allAccounts.GetRange(0, 50).ToArray();
        byte[][] firstProof = CreateProofForPath(Keccak.Zero.Bytes, inputTree);
        byte[][] lastProof = CreateProofForPath(firstHalf[^1].Path.Bytes, inputTree);

        (AddRangeResult result1, bool _, ArrayPoolList<PathWithAccount> accountsWithStorage,
            ArrayPoolList<ValueHash256> codeHashes, Hash256 _) =
            SnapProviderHelper.AddAccountRange(factory, 0, rootHash, Keccak.Zero, Keccak.MaxValue, firstHalf, new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof.Length + lastProof.Length, firstProof.Concat(lastProof))));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();

        // Add second half — boundary proof contains leaf nodes from first range's edge
        PathWithAccount[] secondHalf = allAccounts.GetRange(50, 50).ToArray();
        firstProof = CreateProofForPath(secondHalf[0].Path.Bytes, inputTree);
        lastProof = CreateProofForPath(secondHalf[^1].Path.Bytes, inputTree);

        (AddRangeResult result2, bool _, accountsWithStorage, codeHashes, Hash256 _) =
            SnapProviderHelper.AddAccountRange(factory, 0, rootHash, secondHalf[0].Path, Keccak.MaxValue, secondHalf, new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof.Length + lastProof.Length, firstProof.Concat(lastProof))));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();

        // Root hash verification inside AddAccountRange validates that the keccak-only leaf
        // reference produces a correct root hash — if leaves were handled incorrectly,
        // the computed root would differ from expectedRootHash
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result1, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result2, Is.EqualTo(AddRangeResult.OK));
        }
    }

    [Test]
    public void ExtensionNodeBeforeLeftBoundaryIsSkipped()
    {
        // Build tree with accounts in different nibble-prefix subtrees
        // Accounts with hashed paths give good distribution
        StateTree inputTree = new(new TestRawTrieStore(new MemDb()), LimboLogs.Instance);
        TestItem.Tree.FillStateTreeMultipleAccount(inputTree, 50);
        Hash256 rootHash = inputTree.RootHash;

        List<PathWithAccount> allAccounts = [];
        for (int i = 0; i < 50; i++)
        {
            Hash256 path = Keccak.Compute(i.ToBigEndianByteArray());
            Account acc = Build.An.Account.WithBalance((UInt256)i).TestObject;
            allAccounts.Add(new PathWithAccount(path, acc.ToStruct()));
        }
        allAccounts.Sort((a, b) => a.Path.CompareTo(b.Path));

        // Pick start hash at ~midpoint so accounts in earlier subtrees are before the boundary
        int midpoint = allAccounts.Count / 2;
        PathWithAccount[] rangeAccounts = allAccounts.GetRange(midpoint, allAccounts.Count - midpoint).ToArray();

        byte[][] firstProof = CreateProofForPath(rangeAccounts[0].Path.Bytes, inputTree);
        byte[][] lastProof = CreateProofForPath(rangeAccounts[^1].Path.Bytes, inputTree);
        byte[][] proofs = firstProof.Concat(lastProof).ToArray();

        using IContainer container = CreateContainer();
        ISnapTrieFactory factory = container.Resolve<ISnapTrieFactory>();

        // The range starts at midpoint — extension nodes for subtrees before this should be skipped
        (AddRangeResult result, bool _, ArrayPoolList<PathWithAccount> accountsWithStorage,
            ArrayPoolList<ValueHash256> codeHashes, Hash256 _) =
            SnapProviderHelper.AddAccountRange(factory, 0, rootHash, rangeAccounts[0].Path, Keccak.MaxValue, rangeAccounts, new ByteArrayListAdapter(new ArrayPoolList<byte[]>(proofs.Length, proofs)));
        accountsWithStorage?.Dispose();
        codeHashes?.Dispose();

        Assert.That(result, Is.EqualTo(AddRangeResult.OK));
    }

    [Test]
    public void MultiRangeWithLeafBoundaryProofsReconstructsCorrectRoot()
    {
        // Use a richer tree to exercise leaf boundary proof handling across multiple ranges
        StateTree inputTree = new(new TestRawTrieStore(new MemDb()), LimboLogs.Instance);
        TestItem.Tree.FillStateTreeMultipleAccount(inputTree, 80);
        Hash256 rootHash = inputTree.RootHash;

        List<PathWithAccount> allAccounts = [];
        for (int i = 0; i < 80; i++)
        {
            Hash256 path = Keccak.Compute(i.ToBigEndianByteArray());
            Account acc = Build.An.Account.WithBalance((UInt256)i).TestObject;
            allAccounts.Add(new PathWithAccount(path, acc.ToStruct()));
        }
        allAccounts.Sort((a, b) => a.Path.CompareTo(b.Path));

        using IContainer container = CreateContainer();
        ISnapTrieFactory factory = container.Resolve<ISnapTrieFactory>();

        // Split into 4 ranges
        int chunkSize = allAccounts.Count / 4;
        AddRangeResult[] results = new AddRangeResult[4];

        for (int r = 0; r < 4; r++)
        {
            int start = r * chunkSize;
            int count = r == 3 ? allAccounts.Count - start : chunkSize;
            PathWithAccount[] chunk = allAccounts.GetRange(start, count).ToArray();

            ValueHash256 startHash = r == 0 ? ValueKeccak.Zero : chunk[0].Path;
            byte[][] firstProof = CreateProofForPath(r == 0 ? Keccak.Zero.Bytes : chunk[0].Path.Bytes, inputTree);
            byte[][] lastProof = CreateProofForPath(chunk[^1].Path.Bytes, inputTree);

            (results[r], bool _, ArrayPoolList<PathWithAccount> accountsWithStorage,
                ArrayPoolList<ValueHash256> codeHashes, Hash256 _) =
                SnapProviderHelper.AddAccountRange(factory, 0, rootHash, startHash.ToCommitment(), Keccak.MaxValue, chunk, new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof.Length + lastProof.Length, firstProof.Concat(lastProof))));
            accountsWithStorage?.Dispose();
            codeHashes?.Dispose();
        }

        foreach (AddRangeResult result in results)
        {
            Assert.That(result, Is.EqualTo(AddRangeResult.OK));
        }
    }

    [Test]
    public void MissingAccountFromRange()
    {
        Hash256 rootHash = _inputTree.RootHash;   // "0x8c81279168edc449089449bc0f2136fc72c9645642845755633cf259cd97988b"

        // output state
        using IContainer container = CreateContainer();
        SnapProvider snapProvider = container.Resolve<SnapProvider>();
        ISnapTestHelper helper = container.Resolve<ISnapTestHelper>();

        byte[][] firstProof = CreateProofForPath(Keccak.Zero.Bytes);
        byte[][] lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[1].Path.Bytes);

        AddRangeResult result1 = snapProvider.AddAccountRange(1, rootHash, Keccak.Zero, TestItem.Tree.AccountsWithPaths[0..2], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(2));

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[2].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[3].Path.Bytes);

        // missing TestItem.Tree.AccountsWithHashes[2]
        AddRangeResult result2 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[2].Path, TestItem.Tree.AccountsWithPaths[3..4], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        Assert.That(helper.CountTrieNodes(), Is.EqualTo(2));

        firstProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[4].Path.Bytes);
        lastProof = CreateProofForPath(TestItem.Tree.AccountsWithPaths[5].Path.Bytes);

        AddRangeResult result3 = snapProvider.AddAccountRange(1, rootHash, TestItem.Tree.AccountsWithPaths[4].Path, TestItem.Tree.AccountsWithPaths[4..6], new ByteArrayListAdapter(new ArrayPoolList<byte[]>(firstProof!.Length + lastProof!.Length, firstProof!.Concat(lastProof!))));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result1, Is.EqualTo(AddRangeResult.OK));
            Assert.That(result2, Is.EqualTo(AddRangeResult.DifferentRootHash));
            Assert.That(result3, Is.EqualTo(AddRangeResult.OK));
            Assert.That(helper.CountTrieNodes(), Is.EqualTo(6));
            Assert.That(helper.TrieNodeKeyExists(rootHash), Is.False);
        }
    }
}
