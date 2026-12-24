// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Store.Test
{
    [TestFixture(true)]
    [TestFixture(false)]
    [Parallelizable(ParallelScope.All)]
    public class PatriciaTreeTests(bool useFullTrieStore)
    {
        [Test]
        public void Create_commit_change_balance_get()
        {
            Account account = new(1);
            using ITrieStore trieStore = CreateTrieStore();
            using IBlockCommitter _ = trieStore.BeginBlockCommit(0);
            StateTree stateTree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);
            stateTree.Set(TestItem.AddressA, account);
            stateTree.Commit();

            account = account.WithChangedBalance(2);
            stateTree.Set(TestItem.AddressA, account);
            stateTree.Commit();

            Account accountRestored = stateTree.Get(TestItem.AddressA)!;
            Assert.That(accountRestored.Balance, Is.EqualTo((UInt256)2));
        }

        [Test]
        public void Create_create_commit_change_balance_get()
        {
            Account account = new(1);
            using ITrieStore trieStore = CreateTrieStore();
            StateTree stateTree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);

            {
                using IBlockCommitter _ = trieStore.BeginBlockCommit(0);
                stateTree.Set(TestItem.AddressA, account);
                stateTree.Set(TestItem.AddressB, account);
                stateTree.Commit();

                account = account.WithChangedBalance(2);
                stateTree.Set(TestItem.AddressA, account);
                stateTree.Commit();
            }

            Account accountRestored = stateTree.Get(TestItem.AddressA)!;
            Assert.That(accountRestored.Balance, Is.EqualTo((UInt256)2));
        }

        [Test]
        public void Create_commit_reset_change_balance_get()
        {
            if (useFullTrieStore) Assert.Ignore("immediate key count does not work with pruning try store");

            MemDb db = new();
            Account account = new(1);
            using ITrieStore trieStore = CreateTrieStore(db);

            {
                using IBlockCommitter _ = trieStore.BeginBlockCommit(0);
                StateTree stateTree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);
                stateTree.Set(TestItem.AddressA, account);
                stateTree.Commit();

                Hash256 rootHash = stateTree.RootHash;
                stateTree.RootHash = null!;

                stateTree.RootHash = rootHash;
                stateTree.Get(TestItem.AddressA);
                account = account.WithChangedBalance(2);
                stateTree.Set(TestItem.AddressA, account);
                stateTree.Commit();
            }

            Assert.That(db.Keys.Count, Is.EqualTo(2));
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        public void Commit_with_skip_root_should_skip_root(bool skipRoot, bool hasRoot)
        {
            using ITrieStore fullTrieStore = CreateTrieStore();
            IScopedTrieStore trieStore = fullTrieStore.GetTrieStore(null);
            Account account = new(1);

            Hash256 stateRoot;
            {
                using IBlockCommitter _ = fullTrieStore.BeginBlockCommit(0);
                StateTree stateTree = new(trieStore, LimboLogs.Instance);
                stateTree.Set(TestItem.AddressA, account);
                stateTree.UpdateRootHash();
                stateRoot = stateTree.RootHash;
                stateTree.Commit(skipRoot);
            }

            Assert.That(fullTrieStore.HasRoot(stateRoot), Is.EqualTo(hasRoot));
        }


        [Test]
        public void Modify_LeafOnlyNode_And_RecalculateRoot()
        {
            using ITrieStore fullTrieStore = CreateTrieStore();
            IScopedTrieStore trieStore = fullTrieStore.GetTrieStore(null);

            PatriciaTree tree = new(trieStore, LimboLogs.Instance);
            tree.Set(new ValueHash256("2222222222222222222222222222222222222222222222222222222222222222").BytesAsSpan, [1]);
            tree.UpdateRootHash();

            Hash256 rootHash = tree.RootHash;

            tree.Set(new ValueHash256("2222222222222222222222222222222222222222222222222222222222222222").BytesAsSpan, [2]);
            tree.UpdateRootHash();

            Assert.That(tree.RootHash, Is.Not.EqualTo(rootHash));
        }

        [Test]
        public void Accept_with_nonexistent_storage([Values] bool isFullDbScan)
        {
            using ITrieStore trieStore = CreateTrieStore();
            StateTree stateTree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);
            {
                using IBlockCommitter _ = trieStore.BeginBlockCommit(0);
                stateTree.Set(TestItem.AddressA, new Account(1));
                stateTree.Commit();
            }

            ITreeVisitor<EmptyContext> visitor = Substitute.For<ITreeVisitor<EmptyContext>>();
            {
                visitor.IsFullDbScan.Returns(isFullDbScan);
            }

            stateTree.Accept(visitor, stateTree.RootHash, storageAddr: TestItem.KeccakA);
            visitor.Received(1).VisitTree(Arg.Any<EmptyContext>(), Keccak.EmptyTreeHash);
        }

        private ITrieStore CreateTrieStore(IDb? db = null)
        {
            db ??= new MemDb();
            return useFullTrieStore
                ? TestTrieStoreFactory.Build(db, LimboLogs.Instance)
                : new TestRawTrieStore(new NodeStorage(db));
        }
    }
}
