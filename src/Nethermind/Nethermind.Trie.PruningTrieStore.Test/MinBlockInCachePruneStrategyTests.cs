// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Trie.PruningTrieStore.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public class MinBlockInCachePruneStrategyTests
    {
        private IPruningStrategy _baseStrategy = null!;
        private MinBlockInCachePruneStrategy _strategy = null!;
        private const ulong MinBlockFromPersisted = 5;

        [SetUp]
        public void Setup()
        {
            _baseStrategy = Substitute.For<IPruningStrategy>();
            _strategy = new MinBlockInCachePruneStrategy(_baseStrategy, MinBlockFromPersisted);
        }

        [Test]
        public void ShouldPruneDirtyNode_should_return_false_when_persistable_commit_sets_are_fewer_than_min_block_from_persisted()
        {
            TrieStoreState state = new(100, 200, 100, 64, MinBlockFromPersisted - 1);

            _baseStrategy.ShouldPruneDirtyNode(state).Returns(true);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.False);
        }

        [Test]
        public void ShouldPruneDirtyNode_should_delegate_to_base_strategy_when_persistable_commit_sets_reach_min_block_from_persisted()
        {
            TrieStoreState state = new(100, 200, 100, 64, MinBlockFromPersisted);

            _baseStrategy.ShouldPruneDirtyNode(state).Returns(true);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.True);
            _baseStrategy.ShouldPruneDirtyNode(state).Returns(false);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.False);
        }

        // A reorg below the last persisted block queues commit sets while the head and the last persisted block stay put.
        [Test]
        public void ShouldPruneDirtyNode_should_delegate_to_base_strategy_for_commit_sets_queued_below_last_persisted_block()
        {
            TrieStoreState state = new(100, 200, 400, 392, 40);

            _baseStrategy.ShouldPruneDirtyNode(state).Returns(true);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.True);
        }
    }
}
