// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Db;
using Nethermind.Db;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Serialization.Rlp;
using Nethermind.Specs;
using Nethermind.Evm.State;
using Nethermind.State;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Trie.PruningTrieStore.Test
{
    [TestFixture(INodeStorage.KeyScheme.HalfPath)]
    [TestFixture(INodeStorage.KeyScheme.Hash)]
    [Parallelizable(ParallelScope.All)]
    public class TreeStoreTests(INodeStorage.KeyScheme scheme)
    {
        private readonly ILogManager _logManager = LimboLogs.Instance;
        // new OneLoggerLogManager(new NUnitLogger(LogLevel.Trace));

        private TrieStore CreateTrieStore(
            IPruningStrategy? pruningStrategy = null,
            IKeyValueStoreWithBatching? kvStore = null,
            IPersistenceStrategy? persistenceStrategy = null,
            IPruningConfig? pruningConfig = null,
            IStateHeaderProvider? finalizedStateProvider = null
        )
        {
            pruningStrategy ??= No.Pruning;
            kvStore ??= new TestMemDb();
            persistenceStrategy ??= No.Persistence;
            pruningConfig ??= new PruningConfig()
            {
                TrackPastKeys = false // Default disable
            };

            finalizedStateProvider ??= new TestFinalizedStateProvider(pruningConfig.PruningBoundary);
            TrieStore trieStore = new(
                new NodeStorage(kvStore, scheme, requirePath: scheme == INodeStorage.KeyScheme.HalfPath),
                pruningStrategy,
                persistenceStrategy,
                finalizedStateProvider,
                pruningConfig,
                _logManager);
            if (finalizedStateProvider is TestFinalizedStateProvider testFinalizedStateProvider) testFinalizedStateProvider.TrieStore = trieStore;

            return trieStore;
        }

        [SetUp]
        public void Setup()
        {
        }

        [Test]
        public void Initial_memory_is_0()
        {
            using TrieStore trieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(true));
            Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(0));
        }

        [Test]
        public void Memory_with_one_node_is_288()
        {
            TrieNode trieNode = new(NodeType.Leaf, Keccak.Zero); // 56B

            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(true));
            TreePath emptyPath = TreePath.Empty;
            using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(1234, null))
            {
                committer.CommitNode(ref emptyPath, trieNode);
            }
            Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(trieNode.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize));
        }

        [Test]
        public async Task Flush_ShouldBeCalledOnEachPersist()
        {
            TrieNode trieNode = new(NodeType.Leaf, Keccak.Zero);

            TestMemDb testMemDb = new();
            using TrieStore fullTrieStore = CreateTrieStore(persistenceStrategy: Archive.Instance, pruningStrategy: new TestPruningStrategy(shouldPrune: true), kvStore: testMemDb, pruningConfig: new PruningConfig()
            {
                PruningBoundary = 0
            });
            PatriciaTree pt = new(fullTrieStore.GetTrieStore(null), LimboLogs.Instance);

            BlockHeader? baseBlock = null;
            for (int i = 0; i < 4; i++)
            {
                using (IDisposable _ = fullTrieStore.BeginScope(baseBlock))
                {
                    pt.Set(TestItem.KeccakA.BytesToArray(), TestItem.Keccaks[i].BytesToArray());
                    using (fullTrieStore.BeginStateBlockCommit(i + 1, trieNode))
                    {
                        pt.Commit();
                    }

                    baseBlock = Build.A.BlockHeader.WithParentOptional(baseBlock).WithStateRoot(pt.RootHash).TestObject;
                }
                await Task.Yield();
                fullTrieStore.WaitForPruning();
            }

            Assert.That(testMemDb.FlushCount, Is.EqualTo(4));
        }

        [Test]
        public void Pruning_off_cache_should_change_commit_node()
        {
            TrieNode trieNode = new(NodeType.Leaf, Keccak.Zero);
            TrieNode trieNode2 = new(NodeType.Branch, TestItem.KeccakA);
            TrieNode trieNode3 = new(NodeType.Branch, TestItem.KeccakB);

            using TrieStore fullTrieStore = CreateTrieStore();
            TreePath emptyPath = TreePath.Empty;
            using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(1234, trieNode))
            {
                committer.CommitNode(ref emptyPath, trieNode);
            }
            using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(1235, trieNode))
            {
                committer.CommitNode(ref emptyPath, trieNode2);
                committer.CommitNode(ref emptyPath, trieNode3);
            }
            fullTrieStore.WaitForPruning();
            Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(scheme == INodeStorage.KeyScheme.HalfPath ? 832 : 676));
        }

        [Test]
        public void Should_always_announce_zero_when_not_persisting()
        {
            TrieNode trieNode = new(NodeType.Leaf, Keccak.Zero);

            ulong reorgBoundaryCount = 0UL;
            using TrieStore fullTrieStore = CreateTrieStore();
            fullTrieStore.ReorgBoundaryReached += (_, e) => reorgBoundaryCount += e.BlockNumber;
            fullTrieStore.BeginStateBlockCommit(1, trieNode).Dispose();
            fullTrieStore.BeginStateBlockCommit(2, trieNode).Dispose();
            fullTrieStore.BeginStateBlockCommit(3, trieNode).Dispose();
            fullTrieStore.BeginStateBlockCommit(4, trieNode).Dispose();
            Assert.That(reorgBoundaryCount, Is.EqualTo(0UL));
        }

        [Test]
        public void Pruning_off_cache_should_find_cached_or_unknown()
        {
            using TrieStore trieStore = CreateTrieStore();
            TrieNode returnedNode = trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakA);
            TrieNode returnedNode2 = trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakB);
            TrieNode returnedNode3 = trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakC);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(returnedNode.NodeType, Is.EqualTo(NodeType.Unknown));
                Assert.That(returnedNode2.NodeType, Is.EqualTo(NodeType.Unknown));
                Assert.That(returnedNode3.NodeType, Is.EqualTo(NodeType.Unknown));
            }
            trieStore.WaitForPruning();
            Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(scheme == INodeStorage.KeyScheme.HalfPath ? 552 : 396));
        }

        [Test]
        public void FindCachedOrUnknown_CorrectlyCalculatedMemoryUsedByDirtyCache()
        {
            using TrieStore trieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(true));
            long startSize = trieStore.MemoryUsedByDirtyCache;
            trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakA);
            TrieNode trieNode = new(NodeType.Leaf, Keccak.Zero);
            long oneKeccakSize = trieNode.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize - MemorySizes.SmallObjectOverhead;
            Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(startSize + oneKeccakSize));
            trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakB);
            Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(2 * oneKeccakSize + startSize));
            trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakB);
            Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(2 * oneKeccakSize + startSize));
            trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakC);
            Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(3 * oneKeccakSize + startSize));
            trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakD, true);
            Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(3 * oneKeccakSize + startSize));
        }

        [Test]
        public void GetOrAddUnknown_counts_only_the_candidate_that_wins_the_miss()
        {
            using TrieStore trieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(true));
            TrieStoreDirtyNodesCache cache = new(trieStore, scheme == INodeStorage.KeyScheme.Hash, keepRoot: false, NullLogger.Instance);
            TrieStoreDirtyNodesCache.Key key = new(null, TreePath.Empty, TestItem.KeccakA);
            TrieNode? winner = null;
            TrieStoreDirtyNodesCache.NodeRecord result = cache.GetOrAddUnknown(key, hash =>
            {
                // Publish a competing candidate after this lookup missed and before its factory returns.
                winner = cache.FindCachedOrUnknown(key);
                return new TrieNode(NodeType.Unknown, hash);
            });

            long expectedSize = result.Node.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(result.Node, Is.SameAs(winner));
                Assert.That(cache.Count, Is.EqualTo(1));
                Assert.That(cache.DirtyCount, Is.Zero);
                Assert.That(cache.TotalMemory, Is.EqualTo(expectedSize));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.Zero);
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(expectedSize));
            }
        }

        [Test]
        public void Committed_node_replacing_a_cached_persisted_node_is_counted_in_its_place()
        {
            using TrieStore trieStore = CreateTrieStore();
            TreePath emptyPath = TreePath.Empty;
            // Reading through the cache adds a persisted Unknown node.
            trieStore.FindCachedOrUnknown(null, TreePath.Empty, TestItem.KeccakA);

            TrieNode leaf = new(NodeType.Leaf, TestItem.KeccakA);
            using (ICommitter committer = trieStore.BeginStateBlockCommit(1, null))
            {
                AssertOnlyLeafIsCounted(committer.CommitNode(ref emptyPath, leaf));
            }

            // The committed leaf is now the cached dirty node, so another node with the same hash changes nothing.
            using (ICommitter committer = trieStore.BeginStateBlockCommit(2, null))
            {
                AssertOnlyLeafIsCounted(committer.CommitNode(ref emptyPath, new TrieNode(NodeType.Leaf, TestItem.KeccakA)));
            }

            void AssertOnlyLeafIsCounted(TrieNode cached)
            {
                long leafMemory = leaf.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(cached, Is.SameAs(leaf));
                    Assert.That(trieStore.CachedNodesCount, Is.EqualTo(1));
                    Assert.That(trieStore.DirtyCachedNodesCount, Is.EqualTo(1));
                    Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(leafMemory));
                    Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(leafMemory));
                    Assert.That(trieStore.PersistedMemoryUsedByDirtyCache, Is.Zero);
                }
            }
        }

        [Test]
        public void Restoring_a_persisted_state_keeps_the_cached_node_count()
        {
            using TrieStore trieStore = CreateTrieStore(pruningConfig: new PruningConfig { PruningBoundary = 0, TrackPastKeys = false });
            PatriciaTree tree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);
            for (int i = 0; i < 64; i++)
            {
                tree.Set(Keccak.Compute(i.ToBigEndianByteArray()).Bytes, Keccak.Compute(i.ToBigEndianByteArray()).BytesToArray());
            }

            trieStore.CommitPatriciaTrie(1, tree);
            Hash256 persistedRoot = tree.RootHash;
            // Persists block 1; its nodes stay in the cache as persisted nodes.
            trieStore.PersistAndPruneDirtyCache();

            byte[] key = Keccak.Compute(0.ToBigEndianByteArray()).BytesToArray();
            tree.Set(key, TestItem.KeccakA.BytesToArray());
            trieStore.CommitPatriciaTrie(2, tree);
            long cachedNodesCount = trieStore.CachedNodesCount;

            // Restoring the value commits new nodes with the hashes and paths of the persisted nodes of block 1.
            tree.Set(key, key);
            trieStore.CommitPatriciaTrie(3, tree);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(tree.RootHash, Is.EqualTo(persistedRoot));
                Assert.That(trieStore.CachedNodesCount, Is.EqualTo(cachedNodesCount));
            }
        }

        [Test]
        public void Memory_with_two_nodes_is_correct()
        {
            TrieNode trieNode1 = new(NodeType.Leaf, TestItem.KeccakA);
            TrieNode trieNode2 = new(NodeType.Leaf, TestItem.KeccakB);

            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(true));
            TreePath emptyPath = TreePath.Empty;
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1234, null))
            {
                committer.CommitNode(ref emptyPath, trieNode1);
                committer.CommitNode(ref emptyPath, trieNode2);
            }
            Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(trieNode1.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode2.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize));
        }

        [Test]
        public void Memory_with_concurrent_commits_is_correct()
        {
            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(true));

            IScopedTrieStore trieStore = fullTrieStore.GetTrieStore(null);
            PatriciaTree tree = new(trieStore, LimboLogs.Instance);

            Random rand = new(0);

            Span<byte> key = stackalloc byte[32];
            Span<byte> value = stackalloc byte[32];
            for (int i = 0; i < 1000; i++)
            {
                rand.NextBytes(key);
                rand.NextBytes(value);

                tree.Set(key, value.ToArray());
            }

            using (fullTrieStore.BeginBlockCommit(0))
            {
                tree.Commit();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(scheme == INodeStorage.KeyScheme.Hash ? 545956 : 616104L));
                Assert.That(fullTrieStore.CommittedNodesCount, Is.EqualTo(1349));
            }
        }

        [Test]
        public void Memory_with_two_times_two_nodes_is_correct()
        {
            TrieNode trieNode1 = new(NodeType.Leaf, TestItem.KeccakA);
            TrieNode trieNode2 = new(NodeType.Leaf, TestItem.KeccakB);
            TrieNode trieNode3 = new(NodeType.Leaf, TestItem.KeccakA);
            TrieNode trieNode4 = new(NodeType.Leaf, TestItem.KeccakB);

            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(true));
            TreePath emptyPath = TreePath.Empty;
            using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(1234, trieNode2))
            {
                committer.CommitNode(ref emptyPath, trieNode1);
                committer.CommitNode(ref emptyPath, trieNode2);
            }

            using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(1235, trieNode2))
            {
                committer.CommitNode(ref emptyPath, trieNode3);
                committer.CommitNode(ref emptyPath, trieNode4);
            }

            // depending on whether the node gets resolved it gives different values here in debugging and run
            // needs some attention
            Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.LessThanOrEqualTo(trieNode1.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode2.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize));
        }

        [Test]
        public void Dispatcher_will_try_to_clear_memory()
        {
            TrieNode trieNode1 = new(NodeType.Leaf, []);
            TreePath emptyPath = TreePath.Empty;
            trieNode1.ResolveKey(null!, ref emptyPath);
            TrieNode trieNode2 = new(NodeType.Leaf, new byte[1]);
            trieNode2.ResolveKey(null!, ref emptyPath);

            TrieNode trieNode3 = new(NodeType.Leaf, new byte[2]);
            trieNode3.ResolveKey(null!, ref emptyPath);

            TrieNode trieNode4 = new(NodeType.Leaf, new byte[3]);
            trieNode4.ResolveKey(null!, ref emptyPath);

            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new MemoryLimit(640));

            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1234, trieNode2))
            {
                committer.CommitNode(ref emptyPath, trieNode1);
                committer.CommitNode(ref emptyPath, trieNode2);
            }

            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1235, trieNode2))
            {
                committer.CommitNode(ref emptyPath, trieNode3);
                committer.CommitNode(ref emptyPath, trieNode4);
            }

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(1236, trieNode2)) { }

            Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(trieNode1.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode2.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode3.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode4.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize));
        }

        [Test]
        public void Dispatcher_will_try_to_clear_memory_the_soonest_possible()
        {
            TrieNode trieNode1 = new(NodeType.Leaf, []);
            TreePath emptyPath = TreePath.Empty;
            trieNode1.ResolveKey(null!, ref emptyPath);
            TrieNode trieNode2 = new(NodeType.Leaf, new byte[1]);
            trieNode2.ResolveKey(null!, ref emptyPath);

            TrieNode trieNode3 = new(NodeType.Leaf, new byte[2]);
            trieNode3.ResolveKey(null!, ref emptyPath);

            TrieNode trieNode4 = new(NodeType.Leaf, new byte[3]);
            trieNode4.ResolveKey(null!, ref emptyPath);

            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new MemoryLimit(512));

            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1234, trieNode2))
            {
                committer.CommitNode(ref emptyPath, trieNode1);
                committer.CommitNode(ref emptyPath, trieNode2);
            }

            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1235, trieNode2))
            {
                committer.CommitNode(ref emptyPath, trieNode3);
                committer.CommitNode(ref emptyPath, trieNode4);
            }

            Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(trieNode1.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode2.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode3.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize +
                trieNode4.GetMemorySize(false) + ExpectedPerNodeKeyMemorySize));
        }

        [Test]
        public void Dispatcher_will_always_try_to_clear_memory()
        {
            TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new MemoryLimit(512));
            TreePath emptyPath = TreePath.Empty;
            for (ulong i = 0; i < 1024; i++)
            {
                TrieNode fakeRoot = new(NodeType.Leaf, []); // 192B
                fakeRoot.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);
                using ICommitter committer = fullTrieStore.BeginStateBlockCommit(i, fakeRoot);
                for (ulong j = 0; j < 1 + i % 3; j++)
                {
                    TrieNode trieNode = new(NodeType.Leaf, []); // 192B
                    trieNode.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);
                    committer.CommitNode(ref emptyPath, trieNode);
                }
            }

            Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.LessThan(512 * 2));
        }

        [Test]
        public void Dispatcher_will_save_to_db_everything_from_snapshot_blocks()
        {
            TrieNode a = new(NodeType.Leaf, []); // 192B
            TreePath emptyPath = TreePath.Empty;
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            MemDb memDb = new();
            NodeStorage storage = new(memDb);

            using TrieStore fullTrieStore = CreateTrieStore(
                pruningStrategy: new MemoryLimit(16.MB).WhenLastPersistedBlockIsTooOld(4),
                kvStore: memDb,
                persistenceStrategy: new ConstantInterval(4),
                new PruningConfig()
                {
                    PruningBoundary = 4,
                });

            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(0, a))
            {
                committer.CommitNode(ref emptyPath, a);
            }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(1, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(3, a)) { }
            // Four commit sets behind the pruning boundary of 4 trigger the snapshot.
            for (int blockNumber = 4; blockNumber <= 7; blockNumber++)
            {
                using ICommitter _ = fullTrieStore.BeginStateBlockCommit(blockNumber, a);
            }

            fullTrieStore.WaitForPruning();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.Get(null, TreePath.Empty, a.Keccak), Is.Not.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, a.Keccak), Is.True);
            }
        }

        [Test]
        public void Stays_in_memory_until_persisted()
        {
            TrieNode a = new(NodeType.Leaf, []); // 192B
            TreePath emptyPath = TreePath.Empty;
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            MemDb memDb = new();
            NodeStorage storage = new(memDb);

            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new MemoryLimit(16.MB));

            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(0, a))
            {
                committer.CommitNode(ref emptyPath, a);
            }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(1, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(3, a)) { }
            //  <- do not persist in this test

            // <- do not persist in this test
            using (Assert.EnterMultipleScope())
            {
                Assert.That(
                storage.Get(null, TreePath.Empty, a.Keccak), Is.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, a.Keccak), Is.True);
            }
        }

        [Test]
        public void Can_load_from_rlp()
        {
            MemDb memDb = new();
            NodeStorage storage = new(memDb);
            storage.Set(null, TreePath.Empty, Keccak.Zero, new byte[] { 1, 2, 3 }, WriteFlags.None);

            using TrieStore trieStore = CreateTrieStore(kvStore: memDb);
            Assert.That(trieStore.LoadRlp(null, TreePath.Empty, Keccak.Zero), Is.Not.Null);
        }

        [Test]
        public void Will_get_persisted_on_snapshot_if_referenced()
        {
            TrieNode a = new(NodeType.Leaf, []); // 192B
            TreePath emptyPath = TreePath.Empty;
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            MemDb memDb = new();
            NodeStorage storage = new(memDb);

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new TestPruningStrategy(true, true)
                {
                    ShouldPrunePersistedEnabled = false,
                }.WhenLastPersistedBlockIsTooOld(4),
                persistenceStrategy: new ConstantInterval(4),
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 0,
                }
            );

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(0, null)) { }
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1, a))
            {
                committer.CommitNode(ref emptyPath, a);
            }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, a)) { }
            fullTrieStore.WaitForPruning();
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(3, a)) { }
            fullTrieStore.WaitForPruning();
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(4, a)) { }
            fullTrieStore.WaitForPruning();
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(5, a)) { }
            fullTrieStore.WaitForPruning();
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(6, a)) { }
            fullTrieStore.WaitForPruning();
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(7, a)) { }
            fullTrieStore.WaitForPruning();
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(8, a)) { }
            fullTrieStore.WaitForPruning();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.Get(null, TreePath.Empty, a.Keccak), Is.Not.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, a.Keccak), Is.True);
            }
        }

        [Test]
        public void Will_not_get_dropped_on_snapshot_if_unreferenced_in_later_blocks()
        {
            TrieNode a = new(NodeType.Leaf, []);
            TreePath emptyPath = TreePath.Empty;
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode b = new(NodeType.Leaf, new byte[1]);
            b.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            MemDb memDb = new();
            NodeStorage nodeStorage = new(memDb);

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new MemoryLimit(16.MB).WhenLastPersistedBlockIsTooOld(4),
                persistenceStrategy: new ConstantInterval(4),
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 0
                });

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(0, null)) { }
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1, a))
            {
                committer.CommitNode(ref emptyPath, a);
            }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(3, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(4, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(5, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(6, a)) { }
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(7, a))
            {
                committer.CommitNode(ref emptyPath, b);
            }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(8, a)) { }

            fullTrieStore.WaitForPruning();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nodeStorage.Get(null, TreePath.Empty, a.Keccak), Is.Not.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, a.Keccak), Is.True);
            }
        }

        [Test]
        public void Will_get_dropped_on_snapshot_if_it_was_a_transient_node()
        {
            TrieNode a = new(NodeType.Leaf, new byte[] { 1 });
            TreePath emptyPath = TreePath.Empty;
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode b = new(NodeType.Leaf, new byte[] { 2 });
            b.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            MemDb memDb = new();

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new MemoryLimit(16.MB),
                persistenceStrategy: new ConstantInterval(4));

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(0, null)) { }
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1, a))
            {
                committer.CommitNode(ref emptyPath, a);
            }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, a)) { }
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(3, a))
            {
                committer.CommitNode(ref emptyPath, b); // <- new root
            }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(4, b)) { } // should be 'a' to test properly
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(5, b)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(6, b)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(7, b)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(8, b)) { }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(memDb[a.Keccak!.Bytes], Is.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, a.Keccak), Is.True);
            }
        }

        [Test]
        public void Trie_store_multi_threaded_scenario()
        {
            IWorldState worldState = TestWorldStateFactory.CreateForTest();
            using IDisposable _ = worldState.BeginScope(IWorldState.PreGenesis);
            worldState.CreateAccount(TestItem.AddressA, 1000);
            worldState.CreateAccount(TestItem.AddressB, 1000);
        }

        [Test]
        public void Will_store_storage_on_snapshot()
        {
            TrieNode storage1 = new(NodeType.Leaf, new byte[2]);
            TreePath emptyPath = TreePath.Empty;
            storage1.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode a = new(NodeType.Leaf);
            Account account = new(1, 1, storage1.Keccak!, Keccak.OfAnEmptyString);
            a.Value = Rlp.Encode(account);
            a.Key = Nibbles.BytesToNibbleBytes(TestItem.KeccakA.BytesToArray());
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            MemDb memDb = new();
            NodeStorage asStorage = new(memDb);

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new MemoryLimit(16.MB).WhenLastPersistedBlockIsTooOld(4),
                persistenceStrategy: new ConstantInterval(4),
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 0
                });

            using (fullTrieStore.BeginStateBlockCommit(0, null)) { }

            using (fullTrieStore.BeginBlockCommit(1))
            {
                using (ICommitter committer = fullTrieStore.GetTrieStore(TestItem.KeccakA).BeginCommit(storage1))
                {
                    committer.CommitNode(ref emptyPath, storage1);
                }

                using (ICommitter committer = fullTrieStore.GetTrieStore(null).BeginCommit(a))
                {
                    committer.CommitNode(ref emptyPath, a);
                }
            }

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(3, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(4, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(5, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(6, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(7, a)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(8, a)) { }

            fullTrieStore.WaitForPruning();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(asStorage.Get(null, TreePath.Empty, a.Keccak), Is.Not.Null);
                Assert.That(asStorage.Get(TestItem.KeccakA, TreePath.Empty, storage1.Keccak), Is.Not.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, a.Keccak), Is.True);
            }
            // Assert.That(trieStore.IsInMemory(storage1.Keccak), Is.False);
        }

        [Test]
        public void Will_drop_transient_storage()
        {
            TrieNode storage1 = new(NodeType.Leaf, new byte[2]);
            TreePath emptyPath = TreePath.Empty;
            storage1.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode a = new(NodeType.Leaf);
            Account account = new(1, 1, storage1.Keccak!, Keccak.OfAnEmptyString);
            a.Value = Rlp.Encode(account);
            a.Key = Bytes.FromHexString("abc");
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode b = new(NodeType.Leaf, new byte[1]);
            b.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            MemDb memDb = new();

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new MemoryLimit(16.MB),
                persistenceStrategy: new ConstantInterval(4));

            IScopedTrieStore trieStore = fullTrieStore.GetTrieStore(null);

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(0, null)) { }

            using (fullTrieStore.BeginBlockCommit(1))
            {
                using (ICommitter committer = fullTrieStore.GetTrieStore(null).BeginCommit(storage1))
                {
                    committer.CommitNode(ref emptyPath, a);
                    committer.CommitNode(ref emptyPath, storage1);
                }

                using ICommitter _ = trieStore.BeginCommit(a);
            }

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, a)) { }
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(2, b))
            {
                committer.CommitNode(ref emptyPath, b); // <- new root
            }

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(4, b)) { } // Should be 'a' to test properly
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(5, b)) { } // Should be 'a' to test properly
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(6, b)) { } // Should be 'a' to test properly
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(7, b)) { } // Should be 'a' to test properly
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(8, b)) { } // Should be 'a' to test properly

            using (Assert.EnterMultipleScope())
            {
                Assert.That(memDb[a.Keccak!.Bytes], Is.Null);
                Assert.That(memDb[storage1.Keccak!.Bytes], Is.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, a.Keccak), Is.True);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.Empty, storage1.Keccak), Is.True);
            }
        }

        [Test]
        public void Will_combine_same_storage()
        {
            byte[] storage1Nib = Nibbles.BytesToNibbleBytes(TestItem.KeccakA.BytesToArray());
            storage1Nib[0] = 0;
            byte[] storage2Nib = Nibbles.BytesToNibbleBytes(TestItem.KeccakA.BytesToArray());
            storage2Nib[0] = 1;

            TrieNode storage1 = new(NodeType.Leaf, new byte[32]);
            TreePath emptyPath = TreePath.Empty;
            storage1.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode a = new(NodeType.Leaf);
            Account account = new(1, 1, storage1.Keccak!, Keccak.OfAnEmptyString);
            a.Value = Rlp.Encode(account);
            a.Key = storage1Nib[1..];
            a.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode storage2 = new(NodeType.Leaf, new byte[32]);
            storage2.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode b = new(NodeType.Leaf);
            Account accountB = new(2, 1, storage2.Keccak!, Keccak.OfAnEmptyString);
            b.Value = Rlp.Encode(accountB);
            b.Key = storage2Nib[1..];
            b.ResolveKey(NullTrieNodeResolver.Instance, ref emptyPath);

            TrieNode branch = new(NodeType.Branch);
            branch.SetChild(0, a);
            branch.SetChild(1, b);
            branch.ResolveKey(NullTrieStore.Instance, ref emptyPath);

            MemDb memDb = new();
            NodeStorage storage = new(memDb);

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new MemoryLimit(16.MB).WhenLastPersistedBlockIsTooOld(4),
                persistenceStrategy: new ConstantInterval(4),
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 0
                });

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(0, null)) { }

            using (fullTrieStore.BeginBlockCommit(1))
            {
                using (ICommitter committer = fullTrieStore.GetTrieStore(new Hash256(Nibbles.ToBytes(storage1Nib))).BeginCommit(storage1))
                {
                    committer.CommitNode(ref emptyPath, storage1);
                }

                using (ICommitter committer = fullTrieStore.GetTrieStore(new Hash256(Nibbles.ToBytes(storage2Nib))).BeginCommit(storage2))
                {
                    committer.CommitNode(ref emptyPath, storage2);
                }

                using (ICommitter committer = fullTrieStore.GetTrieStore(null).BeginCommit(branch))
                {
                    committer.CommitNode(ref emptyPath, a);
                    committer.CommitNode(ref emptyPath, b);
                    committer.CommitNode(ref emptyPath, branch);
                }
            }

            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(2, branch)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(3, branch)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(4, branch)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(5, branch)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(6, branch)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(7, branch)) { }
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(8, branch)) { }

            fullTrieStore.WaitForPruning();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(storage.Get(null, TreePath.FromNibble(new byte[] { 0 }), a.Keccak), Is.Not.Null);
                Assert.That(storage.Get(new Hash256(Nibbles.ToBytes(storage1Nib)), TreePath.Empty, storage1.Keccak), Is.Not.Null);
                Assert.That(fullTrieStore.IsNodeCached(null, TreePath.FromNibble(new byte[] { 0 }), a.Keccak), Is.True);
                Assert.That(fullTrieStore.IsNodeCached(new Hash256(Nibbles.ToBytes(storage1Nib)), TreePath.Empty, storage1.Keccak), Is.True);
            }
        }

        [TestCase(true)]
        [TestCase(false, Explicit = true)]
        public async Task Read_only_trie_store_is_allowing_many_thread_to_work_with_the_same_node(bool beThreadSafe)
        {
            TrieNode trieNode = new(NodeType.Branch);
            for (int i = 0; i < 16; i++)
            {
                trieNode.SetChild(i, new TrieNode(NodeType.Unknown, TestItem.Keccaks[i]));
            }

            trieNode.Seal();

            MemDb memDb = new();
            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new MemoryLimit(10.MB),
                persistenceStrategy: new ConstantInterval(10));

            IScopedTrieStore trieStore = fullTrieStore.GetTrieStore(null);
            TreePath emptyPath = TreePath.Empty;
            trieNode.ResolveKey(trieStore, ref emptyPath);
            using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(0, trieNode))
            {
                committer.CommitNode(ref emptyPath, trieNode);
            }
            using (fullTrieStore.PrepareStableState(default)) { }

            if (beThreadSafe)
            {
                trieStore = fullTrieStore.AsReadOnly().GetTrieStore(null);
            }

            void CheckChildren()
            {
                for (int i = 0; i < 16 * 10; i++)
                {
                    try
                    {
                        Hash256? childHash = trieStore.FindCachedOrUnknown(TreePath.Empty, trieNode.Keccak!).GetChildHash(i % 16);
                        if (!TestItem.Keccaks[i % 16].Equals(childHash))
                        {
                            throw new AssertionException(i.ToString());
                        }
                    }
                    catch (Exception)
                    {
                        throw new AssertionException("Failed");
                    }
                }
            }

            List<Task> tasks = [];
            for (int i = 0; i < 2; i++)
            {
                Task task = new(CheckChildren);
                task.Start();
                tasks.Add(task);
            }

            if (beThreadSafe)
            {
                await Task.WhenAll();
            }
            else
            {
                await Assert.ThrowsAsync<AssertionException>(() => Task.WhenAll(tasks));
            }
        }

        [Test]
        public void ReadOnly_store_returns_copies([Values] bool pruning)
        {
            TrieNode node = new(NodeType.Branch);
            for (int i = 0; i < 16; i++)
            {
                node.SetChild(i, new TrieNode(NodeType.Unknown, TestItem.Keccaks[i]));
            }

            TreePath emptyPath = TreePath.Empty;

            using TrieStore fullTrieStore = CreateTrieStore(pruningStrategy: new TestPruningStrategy(pruning));
            IScopedTrieStore trieStore = fullTrieStore.GetTrieStore(null);
            node.ResolveKey(trieStore, ref emptyPath);

            using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(0, node))
            {
                committer.CommitNode(ref emptyPath, node);
            }

            TrieNode originalNode = trieStore.FindCachedOrUnknown(TreePath.Empty, node.Keccak!);

            IReadOnlyTrieStore readOnlyTrieStore = fullTrieStore.AsReadOnly();
            TrieNode readOnlyNode = readOnlyTrieStore.FindCachedOrUnknown(null, TreePath.Empty, node.Keccak!);

            Assert.That(readOnlyNode, Is.Not.EqualTo(originalNode));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(readOnlyNode.Keccak, Is.EqualTo(originalNode.Keccak));
                Assert.That(readOnlyNode.NodeType, Is.EqualTo(originalNode.NodeType));
            }

            CappedArray<byte> origRlp = originalNode.FullRlp;
            CappedArray<byte> readOnlyRlp = readOnlyNode.FullRlp;
            Assert.That(readOnlyRlp.AsSpan(), Is.SequenceEqualTo(origRlp.AsSpan()));
            Assert.That(readOnlyRlp.UnderlyingArray, Is.Not.SameAs(origRlp.UnderlyingArray));

            byte firstReadOnlyByte = readOnlyRlp[0];
            origRlp[0] ^= 1;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(readOnlyNode.GetChildHash(0), Is.EqualTo(TestItem.Keccaks[0]));
                Assert.That(readOnlyNode.FullRlp[0], Is.EqualTo(firstReadOnlyByte));
            }
        }

        private long ExpectedPerNodeKeyMemorySize => (scheme == INodeStorage.KeyScheme.Hash ? 0 : TrieStoreDirtyNodesCache.Key.MemoryUsage) + MemorySizes.ObjectHeaderMethodTable + MemorySizes.RefSize + 4 + MemorySizes.RefSize;

        [Test]
        public void After_commit_should_have_has_root()
        {
            MemDb db = new();
            TrieStore trieStore = CreateTrieStore(kvStore: db);
            Assert.That(trieStore.HasRoot(Keccak.EmptyTreeHash), Is.True);
            StateTree stateTree = new(trieStore, LimboLogs.Instance);

            Account account = new(1);
            {
                using IBlockCommitter _ = trieStore.BeginBlockCommit(0);
                stateTree.Set(TestItem.AddressA, account);
                stateTree.Commit();
            }
            Assert.That(trieStore.HasRoot(stateTree.RootHash), Is.True);

            stateTree.Get(TestItem.AddressA);
            account = account.WithChangedBalance(2);

            {
                using IBlockCommitter _ = trieStore.BeginBlockCommit(0);
                stateTree.Set(TestItem.AddressA, account);
                stateTree.Commit();
            }
            Assert.That(trieStore.HasRoot(stateTree.RootHash), Is.True);
        }

        [Test]
        public void HasRoot_with_block_number_rejects_pruned_state()
        {
            ulong pruningBoundary = 4;
            TestPruningStrategy testPruningStrategy = new(shouldPrune: false);

            TrieStore trieStore = CreateTrieStore(
                pruningStrategy: testPruningStrategy,
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = pruningBoundary,
                    TrackPastKeys = false
                });

            StateTree stateTree = new(trieStore, LimboLogs.Instance);

            // Commit blocks 0..9
            Hash256[] rootHashes = new Hash256[10];
            for (int i = 0; i < 10; i++)
            {
                ulong blockNumber = (ulong)i;
                using (trieStore.BeginBlockCommit(blockNumber))
                {
                    stateTree.Set(TestItem.AddressA, new Account(blockNumber + 1));
                    stateTree.Commit();
                }
                rootHashes[i] = stateTree.RootHash;
            }

            // Persist: sets LastPersistedBlockNumber
            testPruningStrategy.ShouldPruneEnabled = true;
            trieStore.SyncPruneQueue();
            testPruningStrategy.ShouldPruneEnabled = false;
            Assert.That(trieStore.LastPersistedBlockNumber, Is.GreaterThan(0));

            ulong lastPersisted = trieStore.LastPersistedBlockNumber;

            // Block within boundary: should return true
            Assert.That(trieStore.HasRoot(rootHashes[(int)lastPersisted], lastPersisted), Is.True);

            // Block outside boundary: should return false
            if (lastPersisted > (ulong)pruningBoundary + 1UL)
            {
                ulong oldBlock = lastPersisted - (ulong)pruningBoundary - 1UL;
                Assert.That(trieStore.HasRoot(rootHashes[(int)oldBlock], oldBlock), Is.False);
            }

            trieStore.Dispose();
        }

        [Test]
        public void HasRoot_with_block_number_allows_old_blocks_in_archive_mode([Values] bool trackPastKeys)
        {
            ulong pruningBoundary = 4;
            // Archive mode: shouldPrune always true, deleteObsoleteKeys = false
            // When TrackPastKeys is false, _deleteOldNodes is always false regardless of deleteObsoleteKeys.
            // When TrackPastKeys is true, deleteObsoleteKeys = false still prevents node deletion.
            TestPruningStrategy testPruningStrategy = new(shouldPrune: true, deleteObsoleteKeys: false);

            TrieStore trieStore = CreateTrieStore(
                pruningStrategy: testPruningStrategy,
                persistenceStrategy: Persist.EveryBlock,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = pruningBoundary,
                    TrackPastKeys = trackPastKeys
                });

            StateTree stateTree = new(trieStore, LimboLogs.Instance);

            // Start from block 1 (not genesis) to avoid special-casing block 0
            ulong startBlock = 1;
            ulong blockCount = pruningBoundary * 4;
            Hash256[] rootHashes = new Hash256[startBlock + blockCount];
            for (ulong i = startBlock; i < startBlock + blockCount; i++)
            {
                using (trieStore.BeginBlockCommit(i))
                {
                    stateTree.Set(TestItem.AddressA, new Account(i + 1));
                    stateTree.Commit();
                }
                rootHashes[i] = stateTree.RootHash;
            }

            trieStore.WaitForPruning();
            Assert.That(trieStore.LastPersistedBlockNumber, Is.GreaterThan(pruningBoundary + startBlock));

            ulong lastPersisted = trieStore.LastPersistedBlockNumber;

            // Block within boundary: should return true
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trieStore.HasRoot(rootHashes[(int)lastPersisted], lastPersisted), Is.True);

                // Block 1 is well outside the pruning boundary but should still be accessible in archive mode
                Assert.That(trieStore.HasRoot(rootHashes[startBlock], startBlock), Is.True);
            }

            trieStore.Dispose();
        }

        [Test]
        public void Snapshots_a_deep_fork_before_it_passes_the_old_head()
        {
            const ulong pruningBoundary = 8;
            const ulong canonicalTip = 400;
            const ulong forkPoint = 20;
            TestFinalizedStateProvider finalizedStateProvider = new(pruningBoundary);
            using TrieStore trieStore = CreateTrieStore(
                // A base that always asks for a snapshot, so only the block count can hold it back.
                pruningStrategy: new TestPruningStrategy(shouldPrune: true).UnlessLastPersistedBlockIsTooNew(8),
                pruningConfig: new PruningConfig { PruningBoundary = pruningBoundary, PruneDelayMilliseconds = 0 },
                finalizedStateProvider: finalizedStateProvider);
            BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).WithStateRoot(Keccak.EmptyTreeHash).TestObject;
            // No finality: the finalized block stays at genesis.
            finalizedStateProvider.SetFinalizedPoint(genesis);
            PatriciaTree tree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);

            BlockHeader head = genesis;
            BlockHeader forkHeader = genesis;
            long canonicalPeakDirtyMemory = 0;
            for (ulong number = 1; number <= canonicalTip; number++)
            {
                head = CommitRandomBlock(trieStore, tree, head, (int)number);
                if (number == forkPoint) forkHeader = head;
                if (number > pruningBoundary * 4) canonicalPeakDirtyMemory = Math.Max(canonicalPeakDirtyMemory, trieStore.DirtyMemoryUsedByDirtyCache);
            }

            Assert.That(trieStore.LastPersistedBlockNumber, Is.EqualTo(canonicalTip - pruningBoundary));

            List<BlockHeader> branch = [];
            long branchPeakDirtyMemory = 0;
            ulong persistedMidway = 0;
            head = forkHeader;
            for (ulong number = forkPoint + 1; number < canonicalTip; number++)
            {
                head = CommitRandomBlock(trieStore, tree, head, (int)number + 1_000_000);
                branch.Add(head);
                branchPeakDirtyMemory = Math.Max(branchPeakDirtyMemory, trieStore.DirtyMemoryUsedByDirtyCache);
                if (number == canonicalTip / 2) persistedMidway = trieStore.LastPersistedBlockNumber;
            }

            using (Assert.EnterMultipleScope())
            {
                // A snapshot persisted branch states while the branch was still below the old head.
                Assert.That(persistedMidway, Is.InRange(forkPoint + 1, canonicalTip / 2));
                Assert.That(branchPeakDirtyMemory, Is.LessThanOrEqualTo(canonicalPeakDirtyMemory * 2));
            }

            for (ulong number = canonicalTip; number <= canonicalTip + pruningBoundary * 5; number++)
            {
                head = CommitRandomBlock(trieStore, tree, head, (int)number + 1_000_000);
                branch.Add(head);
            }

            foreach (BlockHeader header in branch)
            {
                Assert.That(CountMissingNodes(tree, header.StateRoot!), Is.Zero, $"Missing nodes at branch block {header.Number}");
            }
        }

        [Test]
        public void Evicts_persisted_nodes_while_a_deep_fork_commit_set_is_queued()
        {
            const ulong pruningBoundary = 8;
            const ulong canonicalTip = 100;
            const ulong forkPoint = 20;
            TestFinalizedStateProvider finalizedStateProvider = new(pruningBoundary);
            TestPruningStrategy pruningStrategy = new(shouldPrune: false);
            using TrieStore trieStore = CreateTrieStore(
                pruningStrategy: pruningStrategy,
                pruningConfig: new PruningConfig { PruningBoundary = pruningBoundary, PruneDelayMilliseconds = 0 },
                finalizedStateProvider: finalizedStateProvider);
            BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).WithStateRoot(Keccak.EmptyTreeHash).TestObject;
            // No finality: the finalized block stays at genesis.
            finalizedStateProvider.SetFinalizedPoint(genesis);
            PatriciaTree tree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);

            BlockHeader head = genesis;
            BlockHeader forkHeader = genesis;
            for (ulong number = 1; number <= canonicalTip; number++)
            {
                head = CommitRandomBlock(trieStore, tree, head, (int)number);
                if (number == forkPoint) forkHeader = head;
            }

            // Persist up to the boundary; the persisted nodes stay cached.
            trieStore.PersistAndPruneDirtyCache();
            Assert.That(trieStore.LastPersistedBlockNumber, Is.EqualTo(canonicalTip - pruningBoundary));

            // One branch block queues a commit set far below the last persisted block.
            CommitRandomBlock(trieStore, tree, forkHeader, 1_000_000);
            long persistedMemoryBefore = trieStore.PersistedMemoryUsedByDirtyCache;

            pruningStrategy.ShouldPrunePersistedEnabled = true;
            trieStore.SyncPruneQueue();

            // Persisted nodes can be read back from the database, so the queued set must not keep them cached.
            Assert.That(trieStore.PersistedMemoryUsedByDirtyCache, Is.LessThan(persistedMemoryBefore / 2));
        }

        [Test]
        public void HasRoot_rejects_states_older_than_a_snapshot_that_deleted_nodes_after_a_restart()
        {
            if (scheme == INodeStorage.KeyScheme.Hash) Assert.Ignore("Past keys are tracked by path only");

            const ulong pruningBoundary = 8;
            const ulong restartBlock = 40;
            const ulong finalizedBlock = 42;
            const ulong lastBlock = 160;
            MemDb memDb = new();
            BlockHeader genesis = Build.A.BlockHeader.WithNumber(0).WithStateRoot(Keccak.EmptyTreeHash).TestObject;
            Dictionary<ulong, Hash256> roots = [];

            BlockHeader head = genesis;
            TestFinalizedStateProvider beforeRestartFinality = new(pruningBoundary);
            using (TrieStore beforeRestart = CreatePastKeyTrieStore(memDb, beforeRestartFinality, shouldPrune: false))
            {
                beforeRestartFinality.SetFinalizedPoint(genesis);
                PatriciaTree tree = new(beforeRestart.GetTrieStore(null), LimboLogs.Instance);
                for (ulong number = 1; number <= restartBlock; number++)
                {
                    head = CommitRandomBlock(beforeRestart, tree, head, (int)number);
                    roots[number] = head.StateRoot!;
                }

                beforeRestart.PersistCache(default);
            }

            TestFinalizedStateProvider finality = new(pruningBoundary);
            using TrieStore trieStore = CreatePastKeyTrieStore(memDb, finality, shouldPrune: true);
            finality.SetFinalizedPoint(genesis);
            PatriciaTree afterRestartTree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);
            for (ulong number = restartBlock + 1; number <= lastBlock; number++)
            {
                head = CommitRandomBlock(trieStore, afterRestartTree, head, (int)number);
                roots[number] = head.StateRoot!;
                // Finality stops at this block, so one snapshot tracks past keys and deletes the older nodes.
                if (number == finalizedBlock) finality.SetFinalizedPoint(head);
            }

            Assert.That(trieStore.LastPersistedBlockNumber, Is.EqualTo(lastBlock - pruningBoundary));
            for (ulong number = 1; number <= lastBlock; number++)
            {
                bool hasRoot = trieStore.HasRoot(roots[number], number);
                if (number >= finalizedBlock) Assert.That(hasRoot, Is.True, $"State {number} is kept since the last snapshot that deleted nodes");
                if (hasRoot) Assert.That(CountMissingNodes(afterRestartTree, roots[number]), Is.Zero, $"HasRoot accepts state {number}");
            }
        }

        private TrieStore CreatePastKeyTrieStore(MemDb memDb, TestFinalizedStateProvider finalizedStateProvider, bool shouldPrune) =>
            CreateTrieStore(
                // Persisted nodes stay cached, so a snapshot that tracks past keys finds the replaced ones to delete.
                pruningStrategy: new TestPruningStrategy(shouldPrune, deleteObsoleteKeys: true) { ShouldPrunePersistedEnabled = false },
                kvStore: memDb,
                pruningConfig: new PruningConfig { PruningBoundary = 8, TrackPastKeys = true, PruneDelayMilliseconds = 0 },
                finalizedStateProvider: finalizedStateProvider);

        private static BlockHeader CommitRandomBlock(TrieStore trieStore, PatriciaTree tree, BlockHeader parent, int seed)
        {
            using (trieStore.BeginScope(parent))
            {
                using (trieStore.BeginBlockCommit(parent.Number + 1))
                {
                    tree.RootHash = parent.StateRoot!;
                    tree.Set(Keccak.Compute(seed.ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                    tree.Set(Keccak.Compute((seed * 10000).ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                    // Rewritten in every block, so each snapshot replaces the nodes on its path.
                    tree.Set(TestItem.KeccakA.Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                    tree.Commit();
                }
            }

            trieStore.WaitForPruning();
            return Build.A.BlockHeader.WithParent(parent).WithStateRoot(tree.RootHash).TestObject;
        }

        private static long CountMissingNodes(PatriciaTree tree, Hash256 root)
        {
            TrieStatsCollector collector = new(new MemDb(), LimboLogs.Instance, expectAccounts: false);
            tree.Accept(new NodeRecordVisitorAdapter<TrieStatsCollector.Context>(collector), rootHash: root);
            return collector.Stats.MissingNodes;
        }

        [Test]
        [NonParallelizable]
        public void Will_RemovePastKeys_OnSnapshot()
        {
            MemDb memDb = new();

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new TestPruningStrategy(shouldPrune: true, deleteObsoleteKeys: true),
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 2,
                    TrackPastKeys = true
                });

            TreePath emptyPath = TreePath.Empty;

            for (int i = 0; i < 64; i++)
            {
                TrieNode node = new(NodeType.Leaf, TestItem.Keccaks[i], new CappedArray<byte>(new byte[2]));
                using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(i, node))
                {
                    committer.CommitNode(ref emptyPath, node);
                }

                fullTrieStore.WaitForPruning();
                fullTrieStore.SyncPruneQueue();
            }

            if (scheme == INodeStorage.KeyScheme.Hash)
            {
                Assert.That(memDb.Count, Is.Not.EqualTo(1));
            }
            else
            {
                Assert.That(memDb.Count, Is.EqualTo(1));
            }
        }

        [Test]
        public void Will_Trigger_ReorgBoundaryEvent_On_Prune()
        {
            MemDb memDb = new();

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new TestPruningStrategy(true, true),
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 3,
                    Enabled = true
                });

            long reorgBoundary = 0;
            fullTrieStore.ReorgBoundaryReached += (sender, reached) => reorgBoundary = (long)reached.BlockNumber;

            IScopedTrieStore trieStore = fullTrieStore.GetTrieStore(null);
            TreePath emptyPath = TreePath.Empty;

            for (int i = 0; i < 64; i++)
            {
                TrieNode node = new(NodeType.Leaf, TestItem.Keccaks[i], new CappedArray<byte>(new byte[2]));
                using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(i, node))
                {
                    committer.CommitNode(ref emptyPath, node);
                }

                // Prune() in FinishBlockCommit may be a no-op if the previous background
                // pruning task hasn't completed yet (_pruningTask.IsCompleted == false).
                // In that case, WaitForPruning() only waits for the previous task, and
                // the current block's commit set is never processed. Use SyncPruneQueue()
                // to deterministically process the queue after any background work finishes.
                fullTrieStore.WaitForPruning();
                fullTrieStore.SyncPruneQueue();

                if (i > 4)
                {
                    Assert.That(reorgBoundary, Is.EqualTo(i - 3));
                }
            }
        }

        [Test]
        public void Will_NotRemove_ReCommittedNode()
        {
            MemDb memDb = new();

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new TestPruningStrategy(true, true),
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 3,
                    TrackPastKeys = true
                });

            TreePath emptyPath = TreePath.Empty;

            for (int i = 0; i < 64; i++)
            {
                TrieNode node = new(NodeType.Leaf, TestItem.Keccaks[i % 4], new CappedArray<byte>(new byte[2]));
                using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(i, node))
                {
                    committer.CommitNode(ref emptyPath, node);
                }

                fullTrieStore.WaitForPruning();
            }

            Assert.That(memDb.Count, Is.EqualTo(4));
        }

        [Test]
        public void When_SomeKindOfNonResolvedNotInMainWorldState_OnPrune_DoNotDeleteNode()
        {
            IDbProvider memDbProvider = TestMemDbProvider.Init();
            Address address = TestItem.AddressA;
            UInt256 slot = 1;

            INodeStorage nodeStorage = new NodeStorage(memDbProvider.StateDb, scheme);
            (Hash256 stateRoot, ValueHash256 storageRoot) = SetupStartingState();
            Assert.That(nodeStorage.Get(address.ToAccountPath.ToCommitment(), TreePath.Empty, storageRoot), Is.Not.Null);

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDbProvider.StateDb,
                pruningStrategy: new TestPruningStrategy(true, true),
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 2,
                    TrackPastKeys = true
                });

            WorldState worldState = new(
                new TrieStoreScopeProvider(fullTrieStore, memDbProvider.CodeDb, UnavailableStateHeaderProvider.Instance, _logManager),
                LimboLogs.Instance);

            // Simulate some kind of cache access which causes unresolved node to remain.
            IScopedTrieStore storageTrieStore = fullTrieStore.GetTrieStore(address);
            storageTrieStore.FindCachedOrUnknown(TreePath.Empty, storageRoot.ToCommitment());

            using (worldState.BeginScope(Build.A.BlockHeader.WithNumber(1).WithStateRoot(stateRoot).TestObject))
            {
                worldState.IncrementNonce(address, 1);
                worldState.Commit(MainnetSpecProvider.Instance.GenesisSpec);
                worldState.CommitTree(2);
            }

            fullTrieStore.PersistCache(default);
            Assert.That(nodeStorage.Get(address.ToAccountPath.ToCommitment(), TreePath.Empty, storageRoot), Is.Not.Null);

            return;

            (Hash256, ValueHash256) SetupStartingState()
            {
                WorldState worldState = new(
                    new TrieStoreScopeProvider(new TestRawTrieStore(nodeStorage), memDbProvider.CodeDb, UnavailableStateHeaderProvider.Instance, LimboLogs.Instance), LimboLogs.Instance);
                using IDisposable _ = worldState.BeginScope(IWorldState.PreGenesis);
                worldState.CreateAccountIfNotExists(address, UInt256.One);
                worldState.Set(new StorageCell(address, slot), new UInt256(TestItem.KeccakB.BytesToArray(), isBigEndian: true));
                worldState.Commit(MainnetSpecProvider.Instance.GenesisSpec);
                worldState.CommitTree(1);

                ValueHash256 storageRoot = worldState.GetStorageRoot(address);
                Hash256 stateRoot = worldState.StateRoot;
                return (stateRoot, storageRoot);
            }

        }

        [Test]
        public Task When_Prune_ClearRecommittedPersistedNode()
        {
            MemDb memDb = new();

            IPersistenceStrategy isPruningPersistenceStrategy = Substitute.For<IPersistenceStrategy>();

            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new TestPruningStrategy(true, true),
                persistenceStrategy: isPruningPersistenceStrategy,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 64,
                    TrackPastKeys = true
                });

            TreePath emptyPath = TreePath.Empty;

            for (int i = 0; i < 64; i++)
            {
                TrieNode node = new(NodeType.Leaf, TestItem.Keccaks[i], new CappedArray<byte>(new byte[2]));
                using (ICommitter? committer = fullTrieStore.BeginStateBlockCommit(i, node))
                {
                    committer.CommitNode(ref emptyPath, node);
                }

                // Pruning is done in background
                fullTrieStore.WaitForPruning();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(memDb.Count, Is.EqualTo(1));
                Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(scheme == INodeStorage.KeyScheme.Hash ? 12032 : 15360));
            }

            fullTrieStore.PersistCache(default);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(memDb.Count, Is.EqualTo(64));
                Assert.That(fullTrieStore.MemoryUsedByDirtyCache, Is.EqualTo(0));
            }
            return Task.CompletedTask;
        }

        [Test]
        public void OnDispose_PersistAtLeastOneCommitSet()
        {
            MemDb memDb = new();

            TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new TestPruningStrategy(false, false),
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 5,
                    TrackPastKeys = true
                });

            TreePath emptyPath = TreePath.Empty;

            for (int i = 0; i < 2; i++)
            {
                TrieNode node = new(NodeType.Leaf, TestItem.Keccaks[i % 4], new CappedArray<byte>(new byte[2]));
                using ICommitter committer = fullTrieStore.BeginStateBlockCommit(i + 1, node);
                committer.CommitNode(ref emptyPath, node);
            }

            fullTrieStore.Dispose();
            Assert.That(memDb.Count, Is.EqualTo(1));
        }

        [Test]
        public void PrepareStableState_releases_its_locks_when_persisting_fails()
        {
            TestMemDb memDb = new();
            using TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: new TestPruningStrategy(false, false),
                persistenceStrategy: No.Persistence);

            TreePath emptyPath = TreePath.Empty;
            TrieNode node = new(NodeType.Leaf, TestItem.KeccakA, new CappedArray<byte>(new byte[2]));
            using (ICommitter committer = fullTrieStore.BeginStateBlockCommit(1, node))
            {
                committer.CommitNode(ref emptyPath, node);
            }

            memDb.WriteFunc = (_, _) => throw new IOException("disk full");
            Assert.That(() => fullTrieStore.PrepareStableState(default), Throws.InstanceOf<IOException>());

            memDb.WriteFunc = null;
            Task retry = Task.Run(() => { using (fullTrieStore.PrepareStableState(default)) { } });
            Assert.That(retry.Wait(TimeSpan.FromSeconds(10)), Is.True, "the failed attempt must not keep the locks");
        }

        [Test]
        public void Will_NotPruneTopLevelNode()
        {
            if (scheme == INodeStorage.KeyScheme.Hash) Assert.Ignore("Not applicable for hash");

            MemDb memDb = new();
            TestPruningStrategy testPruningStrategy = new(
                shouldPrune: false,
                deleteObsoleteKeys: true
            );

            TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: testPruningStrategy,
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 4,
                    PrunePersistedNodePortion = 1.0,
                    DirtyNodeShardBit = 4,
                    MaxBufferedCommitCount = 0,
                    TrackPastKeys = true
                });

            PatriciaTree ptree = new(fullTrieStore.GetTrieStore(null), LimboLogs.Instance);

            void WriteRandomData(int seed)
            {
                ptree.Set(Keccak.Compute(seed.ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Commit();
            }

            for (int i = 0; i < 10; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    if (i == 0)
                    {
                        ptree.Set(Keccak.Compute(10000.ToBigEndianByteArray()).Bytes, Keccak.Compute(i.ToBigEndianByteArray()).BytesToArray());
                    }
                    WriteRandomData(i);
                }
            }
            fullTrieStore.PersistAndPruneDirtyCache();

            for (int i = 10; i < 15; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    WriteRandomData(i);
                }
            }
            // Do a branch
            for (int i = 10; i < 15; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    WriteRandomData(i * 10);
                }
            }
            fullTrieStore.PersistAndPruneDirtyCache();

            for (int i = 15; i < 20; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    WriteRandomData(i);
                }
            }
            fullTrieStore.WaitForPruning();

            fullTrieStore.PrunePersistedNodes();
            Assert.That(fullTrieStore.CachedNodesCount, Is.EqualTo(65));

            fullTrieStore.PersistAndPruneDirtyCache();
            fullTrieStore.PrunePersistedNodes();
            Assert.That(fullTrieStore.CachedNodesCount, Is.EqualTo(36));
        }

        [Test]
        public void Can_Prune_StorageTreeRoot()
        {
            if (scheme == INodeStorage.KeyScheme.Hash) Assert.Ignore("Not applicable for hash");

            MemDb memDb = new();
            TestPruningStrategy testPruningStrategy = new(
                shouldPrune: false,
                deleteObsoleteKeys: true
            );

            TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: testPruningStrategy,
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 4,
                    PrunePersistedNodePortion = 1.0,
                    DirtyNodeShardBit = 4,
                    MaxBufferedCommitCount = 0,
                    TrackPastKeys = true
                });

            StateTree ptree = new(fullTrieStore.GetTrieStore(null), LimboLogs.Instance);

            void WriteRandomData(int seed)
            {
                Hash256 address = Keccak.Compute(seed.ToBigEndianByteArray());
                StorageTree storageTree = new(fullTrieStore.GetTrieStore(address), LimboLogs.Instance);
                storageTree.Set(Keccak.Compute((seed * 2).ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                storageTree.Commit();

                ptree.Set(address, new Account(0, 0, storageTree.RootHash, Keccak.OfAnEmptyString));
                ptree.Commit();
            }

            for (int i = 0; i < 16; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    WriteRandomData(i);
                }
                fullTrieStore.PersistAndPruneDirtyCache();
                fullTrieStore.PrunePersistedNodes();
            }
            Assert.That(fullTrieStore.CachedNodesCount, Is.EqualTo(19));
        }

        [TestCase(27, 1000, 31, 7)]
        [TestCase(27, 1000, 2, 2)]
        public void Will_HaveConsistentState_AfterPrune(int possibleSeed, int totalBlock, int snapshotInterval, int prunePersistedInterval)
        {
            MemDb memDb = new(writeDelay: 5, readDelay: 0);
            TestPruningStrategy testPruningStrategy = new(
                shouldPrune: false,
                deleteObsoleteKeys: true
            );

            TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: testPruningStrategy,
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = 4,
                    PrunePersistedNodePortion = 0.1,
                    DirtyNodeShardBit = 8, // More shard this time
                    MaxBufferedCommitCount = 20,
                    PrunePersistedNodeMinimumTarget = 0,
                    TrackPastKeys = true
                });

            PatriciaTree ptree = new(fullTrieStore.GetTrieStore(null), LimboLogs.Instance);

            void WriteRandomData(int seed)
            {
                ptree.Set(Keccak.Compute(seed.ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Set(Keccak.Compute((seed * 10000).ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Set(TestItem.KeccakA.Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Commit();
            }

            HashSet<Hash256> rootsToTests = [];
            void VerifyAllTrie()
            {
                PatriciaTree readOnlyPTree = new(fullTrieStore.AsReadOnly().GetTrieStore(null), LimboLogs.Instance);
                MemDb stubCodeDb = new();
                foreach (Hash256 rootsToTest in rootsToTests)
                {
                    if (!fullTrieStore.HasRoot(rootsToTest)) continue;
                    TrieStatsCollector collector = new(stubCodeDb, LimboLogs.Instance, expectAccounts: false);
                    ptree.Accept(new NodeRecordVisitorAdapter<TrieStatsCollector.Context>(collector), rootHash: rootsToTest);
                    Assert.That(collector.Stats.MissingNodes, Is.EqualTo(0));

                    collector = new TrieStatsCollector(stubCodeDb, LimboLogs.Instance, expectAccounts: false);
                    readOnlyPTree.Accept(new NodeRecordVisitorAdapter<TrieStatsCollector.Context>(collector), rootHash: rootsToTest);
                    Assert.That(collector.Stats.MissingNodes, Is.EqualTo(0));
                }
            }

            BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(Keccak.EmptyTreeHash).TestObject;
            for (int i = 0; i < totalBlock; i++)
            {
                int seed = i % possibleSeed;
                Hash256 parentRoot = ptree.RootHash ?? Keccak.EmptyTreeHash;
                using (fullTrieStore.BeginScope(baseBlock))
                {
                    using (fullTrieStore.BeginBlockCommit(i))
                    {
                        ptree.RootHash = parentRoot;
                        WriteRandomData(seed);
                        rootsToTests.Add(ptree.RootHash);
                    }
                }

                // Branches sometimes
                if ((i / 20) % 2 == 0)
                {
                    using (fullTrieStore.BeginScope(baseBlock))
                    {
                        using (fullTrieStore.BeginBlockCommit(i))
                        {
                            ptree.RootHash = parentRoot;
                            WriteRandomData(seed * 10);
                            rootsToTests.Add(ptree.RootHash);
                        }
                    }
                }

                // Persist sometimes
                testPruningStrategy.ShouldPruneEnabled = i % snapshotInterval == 0;
                testPruningStrategy.ShouldPrunePersistedEnabled = i % prunePersistedInterval == 0;
                fullTrieStore.SyncPruneQueue();
                testPruningStrategy.ShouldPruneEnabled = false;
                testPruningStrategy.ShouldPrunePersistedEnabled = false;

                VerifyAllTrie();
                baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(ptree.RootHash).TestObject;
            }
        }

        [Test]
        public async Task Will_Persist_ReCommittedPersistedNode_FromCommitBuffer()
        {
            ulong pruningBoundary = 4;

            ManualResetEvent writeBlocker = new(true);
            ManualResetEventSlim writeReached = new(false);
            TestMemDb memDb = new();
            memDb.WriteFunc = (k, v) =>
            {
                writeReached.Set();
                writeBlocker.WaitOne();
                return true;
            };
            TestPruningStrategy testPruningStrategy = new(
                shouldPrune: false,
                deleteObsoleteKeys: true
            );

            TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: testPruningStrategy,
                persistenceStrategy: No.Persistence,
                pruningConfig: new PruningConfig()
                {
                    PruningBoundary = pruningBoundary,
                    PrunePersistedNodePortion = 1.0,
                    DirtyNodeShardBit = 4,
                    MaxBufferedCommitCount = 1,
                    TrackPastKeys = true
                });

            PatriciaTree ptree = new(fullTrieStore.GetTrieStore(null), LimboLogs.Instance);

            void WriteRandomData(int seed)
            {
                ptree.Set(TestItem.KeccakA.Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Commit();
            }

            Hash256? persistedRootHash = null;
            int persistedBlockNumber = 5;

            for (int i = 0; i < 10; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    if (i == 0)
                    {
                        ptree.Set(Keccak.Compute(10000.ToBigEndianByteArray()).Bytes, Keccak.Compute(i.ToBigEndianByteArray()).BytesToArray());
                    }
                    WriteRandomData(i);

                    if (i == persistedBlockNumber)
                    {
                        persistedRootHash = ptree.RootHash;
                    }
                }
            }

            // Persisted nodes should be from block 5
            fullTrieStore.PersistAndPruneDirtyCache();
            Assert.That(fullTrieStore.LastPersistedBlockNumber, Is.EqualTo(persistedBlockNumber));

            // Write a bit more
            for (int i = 10; i < 12; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    WriteRandomData(i);
                }
            }

            // Block writes
            writeBlocker.Reset();
            writeReached.Reset();

            // Background pruning
            Task persistTask = Task.Run(() =>
            {
                testPruningStrategy.ShouldPruneEnabled = true;
                fullTrieStore.SyncPruneQueue();
                testPruningStrategy.ShouldPruneEnabled = false;
            });
            try
            {
                // Wake on the task ending too, so a pruning failure surfaces instead of waiting out the timeout.
                int signalled = WaitHandle.WaitAny([writeReached.WaitHandle, ((IAsyncResult)persistTask).AsyncWaitHandle], TimeSpan.FromSeconds(30));
                Assert.That(signalled, Is.Zero, () => $"Pruning task did not reach database write: {persistTask.Status} {persistTask.Exception}");

                // Bring block 5's node to block 12
                // This is done in commit buffer.
                using (fullTrieStore.BeginScope(Build.A.BlockHeader.WithStateRoot(ptree.RootHash).TestObject))
                {
                    Assert.That(fullTrieStore.IsInCommitBufferMode, Is.True);
                    using (fullTrieStore.BeginBlockCommit(12UL))
                    {
                        WriteRandomData(5);
                        Assert.That(ptree.RootHash, Is.EqualTo(persistedRootHash));
                    }
                }
            }
            finally
            {
                // A failed assert must not leave the pruning thread blocked on the write forever.
                writeBlocker.Set();
            }

            await persistTask;

            // The fire-and-forget flush from BeginScope's dispose can lose the lock race; force it
            // here so block 12 leaves the commit buffer before the follow-up commits.
            fullTrieStore.FlushNonBlockingBuffer();

            // Write a bit more
            for (int i = 13; i < 13 + (int)pruningBoundary; i++)
            {
                using (fullTrieStore.BeginBlockCommit(i))
                {
                    WriteRandomData(i);
                }
            }

            // Persisted nodes should be from block 12
            testPruningStrategy.ShouldPruneEnabled = true;
            fullTrieStore.SyncPruneQueue();
            testPruningStrategy.ShouldPruneEnabled = false;
            Assert.That(fullTrieStore.LastPersistedBlockNumber, Is.EqualTo(12));

            fullTrieStore.PrunePersistedNodes();

            TrieStatsCollector collector = new(new MemDb(), SimpleConsoleLogManager.Instance, expectAccounts: false);
            ptree.Accept(new NodeRecordVisitorAdapter<TrieStatsCollector.Context>(collector), rootHash: persistedRootHash!);
            Assert.That(collector.Stats.MissingNodes, Is.EqualTo(0));
        }

        [Test]
        public void Will_KeepAllState_IfFinalizedLagsBehind()
        {
            MemDb memDb = new(writeDelay: 5, readDelay: 0);
            TestPruningStrategy testPruningStrategy = new(
                shouldPrune: true,
                deleteObsoleteKeys: true
            );

            ulong pruningBoundary = 4;
            IPruningConfig pruningConfig = new PruningConfig()
            {
                PruningBoundary = pruningBoundary,
                DirtyNodeShardBit = 4,
                MaxBufferedCommitCount = 20,
                TrackPastKeys = true
            };

            TestFinalizedStateProvider finalizedStateProvider = new(pruningConfig.PruningBoundary);

            TrieStore fullTrieStore = CreateTrieStore(
                kvStore: memDb,
                pruningStrategy: testPruningStrategy,
                persistenceStrategy: No.Persistence,
                pruningConfig: pruningConfig,
                finalizedStateProvider: finalizedStateProvider);
            testPruningStrategy.ShouldPruneEnabled = false;
            testPruningStrategy.ShouldPrunePersistedEnabled = false;

            PatriciaTree ptree = new(fullTrieStore.GetTrieStore(null), LimboLogs.Instance);

            void WriteRandomData(int seed)
            {
                ptree.Set(Keccak.Compute(seed.ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Set(Keccak.Compute((seed * 10000).ToBigEndianByteArray()).Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Set(TestItem.KeccakA.Bytes, Keccak.Compute(seed.ToBigEndianByteArray()).BytesToArray());
                ptree.Commit();
            }

            List<Hash256> rootsToTests = [];
            void VerifyAllTrieExceptGenesis()
            {
                PatriciaTree readOnlyPTree = new(fullTrieStore.AsReadOnly().GetTrieStore(null), LimboLogs.Instance);
                MemDb stubCodeDb = new();
                for (int i = 1; i < rootsToTests.Count; i++)
                {
                    Console.Error.WriteLine($"Verify {i}");
                    Hash256 rootsToTest = rootsToTests[i];
                    TrieStatsCollector collector = new(stubCodeDb, LimboLogs.Instance, expectAccounts: false);
                    ptree.Accept(new NodeRecordVisitorAdapter<TrieStatsCollector.Context>(collector), rootHash: rootsToTest);
                    Assert.That(collector.Stats.MissingNodes, Is.EqualTo(0));

                    collector = new TrieStatsCollector(stubCodeDb, LimboLogs.Instance, expectAccounts: false);
                    readOnlyPTree.Accept(new NodeRecordVisitorAdapter<TrieStatsCollector.Context>(collector), rootHash: rootsToTest);
                    Assert.That(collector.Stats.MissingNodes, Is.EqualTo(0));
                }
            }

            // Start from genesis for simplicity
            BlockHeader baseBlock = Build.A.BlockHeader.WithStateRoot(Keccak.EmptyTreeHash).TestObject;
            int blockNum = 100;
            int lastNRoots = 0;
            for (int i = 1; i < blockNum; i++)
            {
                int seed = i;
                Hash256 parentRoot = ptree.RootHash ?? Keccak.EmptyTreeHash;
                using (fullTrieStore.BeginScope(baseBlock))
                {
                    using (fullTrieStore.BeginBlockCommit(i))
                    {
                        ptree.RootHash = parentRoot;
                        WriteRandomData(seed);
                        rootsToTests.Add(ptree.RootHash);
                        if (i >= blockNum - (int)pruningBoundary) lastNRoots++;
                    }
                }

                // Branches sometimes
                if ((i / 20) % 2 == 0)
                {
                    using (fullTrieStore.BeginScope(baseBlock))
                    {
                        using (fullTrieStore.BeginBlockCommit(i))
                        {
                            ptree.RootHash = parentRoot;
                            WriteRandomData(seed * 1000);
                            rootsToTests.Add(ptree.RootHash);
                            if (i >= blockNum - (int)pruningBoundary) lastNRoots++;
                        }
                    }
                }

                baseBlock = Build.A.BlockHeader.WithParent(baseBlock).WithStateRoot(ptree.RootHash).TestObject;
                if (i == 1)
                {
                    finalizedStateProvider.SetFinalizedPoint(baseBlock);
                }

                if (i % 10 == 0)
                {
                    fullTrieStore.PersistAndPruneDirtyCache();
                }
                if (i == blockNum - 1)
                {
                    fullTrieStore.PersistAndPruneDirtyCache();
                    fullTrieStore.PrunePersistedNodes();

                    long cachedPersistedNode = fullTrieStore.CachedNodesCount - fullTrieStore.DirtyCachedNodesCount;
                    long perStatePersistedNode = 20;
                    if (scheme == INodeStorage.KeyScheme.Hash)
                    {
                        Assert.That(cachedPersistedNode, Is.EqualTo(perStatePersistedNode + 3));
                    }
                    else
                    {
                        Assert.That(cachedPersistedNode, Is.EqualTo(rootsToTests.Count - lastNRoots + perStatePersistedNode)); // The root is still kept
                    }
                    VerifyAllTrieExceptGenesis();
                }
            }
        }

        [Test]
        public void BlockCommitSet_IsSealed_after_Seal_with_null_root()
        {
            // This test verifies the fix for networks that have an empty genesis state.
            // When the state trie is empty, the root is null, but the commit set should still be sealed.
            BlockCommitSet commitSet = new(0UL);

            Assert.That(commitSet.IsSealed, Is.False);

            commitSet.Seal(null);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(commitSet.IsSealed, Is.True);
                Assert.That(commitSet.StateRoot, Is.EqualTo(Keccak.EmptyTreeHash));
            }
        }

        [Test]
        public void Consecutive_block_commits_work_when_first_has_null_root()
        {
            // This test simulates a scenario where the genesis block has an empty state (no allocations).
            // Block 0 commits with null root, then block 1 should be able to commit without assertion failure.
            using TrieStore fullTrieStore = CreateTrieStore();

            // Block 0: empty state (genesis with no allocations)
            using (ICommitter _ = fullTrieStore.BeginStateBlockCommit(0, null)) { }

            // Block 1: should not throw or assert, even though previous block had null root
            TrieNode trieNode = new(NodeType.Leaf, Keccak.Zero);
            Action commitBlock1 = () =>
            {
                using ICommitter _ = fullTrieStore.BeginStateBlockCommit(1, trieNode);
            };

            Assert.That(commitBlock1, Throws.Nothing);
        }

    }

    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    public class TreeStoreInternalBehaviorTests
    {
        [TestCase(false, false, 4UL, 2UL, false, 4UL, TestName = "Dirty_node_record_merge_keeps_current_when_neither_persisted")]
        [TestCase(false, false, 2UL, 5UL, false, 5UL, TestName = "Dirty_node_record_merge_advances_last_commit_from_candidate")]
        [TestCase(true, false, 1UL, 3UL, true, 3UL, TestName = "Dirty_node_record_merge_replaces_persisted_node_with_dirty_candidate")]
        [TestCase(false, true, 4UL, 6UL, false, 6UL, TestName = "Dirty_node_record_merge_keeps_current_when_candidate_is_persisted")]
        public void Dirty_node_record_merge_selects_expected_node_and_last_commit(bool currentPersisted, bool candidatePersisted, ulong currentLastCommit, ulong candidateLastCommit, bool expectCandidateNode, ulong expectedLastCommit)
        {
            TrieNode currentNode = CreateNode(currentPersisted);
            TrieNode candidateNode = CreateNode(candidatePersisted);

            TrieStoreDirtyNodesCache.NodeRecord merged = TrieStoreDirtyNodesCache.MergeRecords(
                CreateRecord(currentNode, currentLastCommit),
                CreateRecord(candidateNode, candidateLastCommit));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(merged.Node, Is.SameAs(expectCandidateNode ? candidateNode : currentNode));
                Assert.That(merged.LastCommit, Is.EqualTo(expectedLastCommit));
            }
        }

        [Test]
        public void Dirty_node_cache_reports_only_a_persisted_node_that_a_dirty_node_replaced([Values] bool storeByHash)
        {
            using TrieStore trieStore = new(
                new NodeStorage(new TestMemDb(), INodeStorage.KeyScheme.HalfPath, requirePath: true),
                No.Pruning,
                No.Persistence,
                new TestFinalizedStateProvider(0),
                new PruningConfig { TrackPastKeys = false },
                LimboLogs.Instance);
            TrieStoreDirtyNodesCache cache = new(trieStore, storeByHash, keepRoot: false, LimboLogs.Instance.GetClassLogger<TrieStoreDirtyNodesCache>());

            // Key absent: the candidate is added.
            TrieNode added = CreateNode(TestItem.KeccakA, isPersisted: false);
            AssertGetOrAdd(added, lastCommit: 1, expectedNode: added, expectedReplaced: null);

            // Dirty cached node, dirty candidate with a later commit: the cached node stays, only the last commit moves.
            AssertGetOrAdd(CreateNode(TestItem.KeccakA, isPersisted: false), lastCommit: 2, expectedNode: added, expectedReplaced: null);

            // Persisted cached node, dirty candidate: the candidate takes its place.
            TrieNode persisted = CreateNode(TestItem.KeccakB, isPersisted: true);
            cache.GetOrAdd(Key(TestItem.KeccakB), CreateRecord(persisted, 1));
            TrieNode dirty = CreateNode(TestItem.KeccakB, isPersisted: false);
            AssertGetOrAdd(dirty, lastCommit: 2, expectedNode: dirty, expectedReplaced: persisted);

            // Persisted cached node, persisted candidate: the cached node stays.
            TrieNode persistedToKeep = CreateNode(TestItem.KeccakC, isPersisted: true);
            cache.GetOrAdd(Key(TestItem.KeccakC), CreateRecord(persistedToKeep, 1));
            AssertGetOrAdd(CreateNode(TestItem.KeccakC, isPersisted: true), lastCommit: 2, expectedNode: persistedToKeep, expectedReplaced: null);

            // Neither overload counts nodes: the caller that saves a committed node does.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cache.Count, Is.Zero);
                Assert.That(cache.TotalMemory, Is.Zero);
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.Zero);
            }

            void AssertGetOrAdd(TrieNode candidate, ulong lastCommit, TrieNode expectedNode, TrieNode? expectedReplaced)
            {
                TrieStoreDirtyNodesCache.NodeRecord result = cache.GetOrAdd(Key(candidate.Keccak!), CreateRecord(candidate, lastCommit), out TrieNode? replaced);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(result.Node, Is.SameAs(expectedNode));
                    Assert.That(result.LastCommit, Is.EqualTo(lastCommit));
                    Assert.That(replaced, expectedReplaced is null ? Is.Null : Is.SameAs(expectedReplaced));
                }
            }

            static TrieStoreDirtyNodesCache.Key Key(Hash256 keccak) => new(null, TreePath.Empty, keccak);
        }

        [Test]
        public void CopyTo_counts_moved_dirty_nodes_in_the_destination_cache()
        {
            using TrieStore trieStore = CreateFewShardTrieStore();
            TrieStoreDirtyNodesCache.Key key = new(null, TreePath.Empty, TestItem.KeccakA);
            TrieStoreDirtyNodesCache main = trieStore.GetDirtyNodeShard(key);
            // Match the main shard's keying; HalfPath stores by path, not by hash.
            TrieStoreDirtyNodesCache buffer = new(trieStore, storeByHash: false, keepRoot: false, LimboLogs.Instance.GetClassLogger<TrieStoreDirtyNodesCache>());

            TrieNode dirty = CreateNode(TestItem.KeccakA, isPersisted: false);
            buffer.GetOrAdd(key, CreateRecord(dirty, 1));
            // Bare buffer insert does not count; CopyTo updates destination locals, then the flush recounts the store (#16169).
            Assert.That(buffer.TotalDirtyMemory, Is.Zero);

            buffer.CopyTo(main);
            trieStore.RecalculateTotalMemoryUsage();

            long expected = dirty.GetMemorySize(false) + main.KeyMemoryUsage;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(buffer.Count, Is.Zero);
                Assert.That(main.Count, Is.EqualTo(1));
                Assert.That(main.TotalDirtyMemory, Is.EqualTo(expected));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(expected));
            }
        }

        [Test]
        public void CopyTo_leaves_totals_unchanged_when_destination_already_has_the_same_node()
        {
            using TrieStore trieStore = CreateFewShardTrieStore();
            TrieStoreDirtyNodesCache.Key key = new(null, TreePath.Empty, TestItem.KeccakA);
            TrieStoreDirtyNodesCache main = trieStore.GetDirtyNodeShard(key);
            TrieStoreDirtyNodesCache buffer = new(trieStore, storeByHash: false, keepRoot: false, LimboLogs.Instance.GetClassLogger<TrieStoreDirtyNodesCache>());

            TrieNode dirty = CreateNode(TestItem.KeccakA, isPersisted: false);
            // Production path: the node is already counted in the main shard, then FindCachedOrUnknown
            // copies that same TrieNode reference into the commit buffer without recounting it.
            main.GetOrAdd(key, CreateRecord(dirty, 1));
            main.IncrementMemory(dirty);
            trieStore.RecalculateTotalMemoryUsage();
            buffer.GetOrAdd(key, CreateRecord(dirty, ulong.MaxValue));

            long expected = dirty.GetMemorySize(false) + main.KeyMemoryUsage;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(main.Count, Is.EqualTo(1));
                Assert.That(main.TotalDirtyMemory, Is.EqualTo(expected));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(expected));
            }

            buffer.CopyTo(main);
            trieStore.RecalculateTotalMemoryUsage();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(buffer.Count, Is.Zero);
                Assert.That(main.Count, Is.EqualTo(1));
                Assert.That(main.TotalDirtyMemory, Is.EqualTo(expected));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(expected));
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(expected));
            }
        }

        [Test]
        public void CopyTo_after_buffered_write_and_store_recount_matches_destination_shard_totals()
        {
            using TrieStore trieStore = CreateFewShardTrieStore();
            TrieStoreDirtyNodesCache.Key key = new(null, TreePath.Empty, TestItem.KeccakA);
            TrieStoreDirtyNodesCache main = trieStore.GetDirtyNodeShard(key);
            TrieStoreDirtyNodesCache buffer = new(trieStore, storeByHash: false, keepRoot: false, LimboLogs.Instance.GetClassLogger<TrieStoreDirtyNodesCache>());

            // Pruning's global recount leaves store totals equal to the sum of the main shards.
            trieStore.RecalculateTotalMemoryUsage();
            Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.Zero);

            TrieNode dirty = CreateNode(TestItem.KeccakA, isPersisted: false);
            // SaveOrReplaceInDirtyNodesCache on the commit buffer increments the shared store totals.
            buffer.GetOrAdd(key, CreateRecord(dirty, 1));
            buffer.IncrementMemory(dirty);
            long expected = dirty.GetMemorySize(false) + buffer.KeyMemoryUsage;
            Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(expected));

            // Another recount (still under buffer mode) rebuilds totals from the main shards only,
            // so the buffered write's contribution to the store is gone until flush.
            trieStore.RecalculateTotalMemoryUsage();
            Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.Zero);

            buffer.CopyTo(main);
            // CopyTo is local-only: without the flush recount the shared store would stay at 0.
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.Zero);
                Assert.That(main.TotalDirtyMemory, Is.EqualTo(expected));
            }

            trieStore.RecalculateTotalMemoryUsage();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(buffer.Count, Is.Zero);
                Assert.That(main.Count, Is.EqualTo(1));
                Assert.That(main.TotalDirtyMemory, Is.EqualTo(expected));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(main.TotalDirtyMemory));
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(main.TotalMemory));
            }
        }

        [Test]
        public void CopyTo_substitutes_a_persisted_destination_node_and_adjusts_local_memory()
        {
            using TrieStore trieStore = CreateFewShardTrieStore();
            TrieStoreDirtyNodesCache.Key key = new(null, TreePath.Empty, TestItem.KeccakA);
            TrieStoreDirtyNodesCache main = trieStore.GetDirtyNodeShard(key);
            TrieStoreDirtyNodesCache buffer = new(trieStore, storeByHash: false, keepRoot: false, LimboLogs.Instance.GetClassLogger<TrieStoreDirtyNodesCache>());

            TrieNode persisted = CreateNode(TestItem.KeccakA, isPersisted: true);
            main.GetOrAdd(key, CreateRecord(persisted, 1));
            main.IncrementMemory(persisted);
            trieStore.RecalculateTotalMemoryUsage();

            long persistedMemory = persisted.GetMemorySize(false) + main.KeyMemoryUsage;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(main.Count, Is.EqualTo(1));
                Assert.That(main.DirtyCount, Is.Zero);
                Assert.That(main.TotalMemory, Is.EqualTo(persistedMemory));
                Assert.That(main.TotalDirtyMemory, Is.Zero);
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(persistedMemory));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.Zero);
            }

            TrieNode dirty = CreateNode(TestItem.KeccakA, isPersisted: false);
            buffer.GetOrAdd(key, CreateRecord(dirty, 2));

            buffer.CopyTo(main);
            long dirtyMemory = dirty.GetMemorySize(false) + main.KeyMemoryUsage;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(buffer.Count, Is.Zero);
                Assert.That(main.Count, Is.EqualTo(1));
                Assert.That(main.DirtyCount, Is.EqualTo(1));
                Assert.That(main.TotalMemory, Is.EqualTo(dirtyMemory));
                Assert.That(main.TotalDirtyMemory, Is.EqualTo(dirtyMemory));
                // Store totals stay on the old persisted figure until the flush recount.
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(persistedMemory));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.Zero);
            }

            trieStore.RecalculateTotalMemoryUsage();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(dirtyMemory));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(dirtyMemory));
            }
        }

        [Test]
        public void FlushCommitBufferShards_recounts_store_totals_from_main_shards()
        {
            using TrieStore trieStore = CreateFewShardTrieStore();
            TrieStoreDirtyNodesCache.Key key = new(null, TreePath.Empty, TestItem.KeccakA);
            int shardIdx = trieStore.GetNodeShardIdx(key.Path, key.Keccak);

            // Mirror CommitBuffer: one buffer cache per main shard.
            TrieStoreDirtyNodesCache[] bufferShards = new TrieStoreDirtyNodesCache[2];
            for (int i = 0; i < bufferShards.Length; i++)
            {
                bufferShards[i] = new(trieStore, storeByHash: false, keepRoot: false, LimboLogs.Instance.GetClassLogger<TrieStoreDirtyNodesCache>());
            }

            TrieNode dirty = CreateNode(TestItem.KeccakA, isPersisted: false);
            // Buffered SaveOrReplace increments shared totals, then a prune recount drops them.
            bufferShards[shardIdx].GetOrAdd(key, CreateRecord(dirty, 1));
            bufferShards[shardIdx].IncrementMemory(dirty);
            long expected = dirty.GetMemorySize(false) + bufferShards[shardIdx].KeyMemoryUsage;
            Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(expected));
            trieStore.RecalculateTotalMemoryUsage();
            Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.Zero);

            trieStore.FlushCommitBufferShards(bufferShards);

            TrieStoreDirtyNodesCache main = trieStore.GetDirtyNodeShard(key);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(bufferShards[shardIdx].Count, Is.Zero);
                Assert.That(main.Count, Is.EqualTo(1));
                Assert.That(main.TotalDirtyMemory, Is.EqualTo(expected));
                Assert.That(trieStore.DirtyMemoryUsedByDirtyCache, Is.EqualTo(expected));
                Assert.That(trieStore.MemoryUsedByDirtyCache, Is.EqualTo(expected));
            }
        }

        private static TrieStore CreateFewShardTrieStore() =>
            new(
                new NodeStorage(new TestMemDb(), INodeStorage.KeyScheme.HalfPath, requirePath: true),
                No.Pruning,
                No.Persistence,
                new TestFinalizedStateProvider(0),
                new PruningConfig { TrackPastKeys = false, DirtyNodeShardBit = 1 },
                LimboLogs.Instance);

        [Test]
        public void Persisted_hash_recorder_handles_revisited_keys([Values] bool deleteOldNodes)
        {
            ConcurrentDictionary<HashAndTinyPath, Hash256?> persistedHashes = new();
            HashAndTinyPath key = new(TestItem.KeccakA, new TinyTreePath(TreePath.Empty));

            TrieStore.RecordPersistedHash(persistedHashes, key, TestItem.KeccakB, deleteOldNodes);
            TrieStore.RecordPersistedHash(persistedHashes, key, TestItem.KeccakC, deleteOldNodes);

            if (deleteOldNodes)
            {
                TrieStore.RecordPersistedHash(persistedHashes, key, TestItem.KeccakD, deleteOldNodes);
                Assert.That(persistedHashes[key], Is.Null);
            }
            else
            {
                Assert.That(persistedHashes[key], Is.EqualTo(TestItem.KeccakB));
            }

            Assert.That(persistedHashes.Count, Is.EqualTo(1));
        }

        [Test]
        public void Persisted_hash_recorder_marks_hashless_node_as_ambiguous([Values] bool deleteOldNodes, [Values] bool hashlessFirst)
        {
            ConcurrentDictionary<HashAndTinyPath, Hash256?> persistedHashes = new();
            HashAndTinyPath key = new(TestItem.KeccakA, new TinyTreePath(TreePath.Empty));

            if (hashlessFirst)
            {
                TrieStore.RecordPersistedHash(persistedHashes, key, null, deleteOldNodes);
                TrieStore.RecordPersistedHash(persistedHashes, key, TestItem.KeccakB, deleteOldNodes);
                Assert.That(persistedHashes[key], Is.Null);
            }
            else
            {
                TrieStore.RecordPersistedHash(persistedHashes, key, TestItem.KeccakB, deleteOldNodes);
                TrieStore.RecordPersistedHash(persistedHashes, key, null, deleteOldNodes);
                Assert.That(persistedHashes[key], deleteOldNodes ? Is.Null : Is.EqualTo(TestItem.KeccakB));
            }

            Assert.That(persistedHashes.Count, Is.EqualTo(1));
        }

        [Test]
        public void Persisting_inlined_storage_leaves_with_past_key_tracking_succeeds()
        {
            TestLogger testLogger = new();
            TestMemDb memDb = new();
            TestFinalizedStateProvider finalizedStateProvider = new(1);
            using TrieStore trieStore = new(
                new NodeStorage(memDb, INodeStorage.KeyScheme.HalfPath, requirePath: true),
                new TestPruningStrategy(shouldPrune: true, deleteObsoleteKeys: true),
                No.Persistence,
                finalizedStateProvider,
                new PruningConfig { TrackPastKeys = true, PruningBoundary = 1 },
                new OneLoggerLogManager(new ILogger(testLogger)));
            finalizedStateProvider.TrieStore = trieStore;

            // The two keys share 10 leading nibbles, so the leaves under the shared branch keep 53 key nibbles and a
            // one-byte value: 30-byte RLP, inlined in the branch and therefore without a Keccak of their own.
            byte[] firstKey = Bytes.FromHexString("71bca44bf12bab744620327c7dea0fc036220606f8decd882140039eb0cd0402");
            byte[] secondKey = Bytes.FromHexString("71bca44bf16df1e59d7ded5466f98ad11f75c35f75f909981efa9add30142bcd");
            Hash256 storageAddress = TestItem.KeccakA;
            PatriciaTree storageTree = new(trieStore.GetTrieStore(storageAddress), LimboLogs.Instance);
            PatriciaTree stateTree = new(trieStore.GetTrieStore(null), LimboLogs.Instance);

            BlockHeader? baseBlock = null;
            for (ulong blockNumber = 1; blockNumber <= 3; blockNumber++)
            {
                using (trieStore.BeginScope(baseBlock))
                {
                    using (trieStore.BeginBlockCommit(blockNumber))
                    {
                        if (blockNumber == 1)
                        {
                            storageTree.Set(firstKey, [1]);
                            storageTree.Set(secondKey, [1]);
                            storageTree.Commit();
                            Account account = new(1, 1, storageTree.RootHash, Keccak.OfAnEmptyString);
                            stateTree.Set(storageAddress.BytesToArray(), Rlp.Encode(account));
                        }

                        stateTree.Commit();
                    }

                    baseBlock = Build.A.BlockHeader.WithParentOptional(baseBlock).WithStateRoot(stateTree.RootHash).TestObject;
                }

                trieStore.WaitForPruning();
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(testLogger.LogList.Where(m => m.Contains("Pruning failed")), Is.Empty);
                Assert.That(trieStore.LastPersistedBlockNumber, Is.GreaterThanOrEqualTo(1UL));
            }
        }

        [Test]
        public void Incomplete_persisted_prune_warning_is_rate_limited()
        {
            TestLogger testLogger = new() { IsWarn = true };
            OneLoggerLogManager logManager = new(new ILogger(testLogger));

            TestPruningStrategy strategy = new(shouldPrune: false) { ShouldPrunePersistedEnabled = true };

            using TrieStore trieStore = new(
                new NodeStorage(new TestMemDb(), INodeStorage.KeyScheme.HalfPath, requirePath: true),
                strategy,
                No.Persistence,
                new TestFinalizedStateProvider(0),
                new PruningConfig { PrunePersistedNodePortion = 1.0, TrackPastKeys = false },
                logManager);

            for (int i = 0; i < 50; i++)
            {
                trieStore.SyncPruneQueue();
            }

            int warnCount = testLogger.LogList.Count(m => m.Contains("Unable to completely prune persisted nodes"));
            Assert.That(warnCount, Is.EqualTo(1), "rate-limited warning must fire at most once per cooldown window");
        }

        private static TrieNode CreateNode(bool isPersisted) => CreateNode(TestItem.KeccakA, isPersisted);

        private static TrieNode CreateNode(Hash256 keccak, bool isPersisted) =>
            new(NodeType.Unknown, keccak) { IsPersisted = isPersisted };

        private static TrieStoreDirtyNodesCache.NodeRecord CreateRecord(TrieNode node, ulong lastCommit) => new(node, lastCommit);
    }
}
