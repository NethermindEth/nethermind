// SPDX-License-Identifier: LGPL-3.0-only

using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Trie.PruningTrieStore.Test
{
    [TestFixture]
    [Parallelizable(ParallelScope.All)]
    [FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
    public class MaxBlockInCachePruneStrategyTests
    {
        private IPruningStrategy _baseStrategy = null!;
        private MaxBlockInCachePruneStrategy _strategy = null!;
        private const ulong MaxBlockFromPersisted = 10;

        [SetUp]
        public void Setup()
        {
            _baseStrategy = Substitute.For<IPruningStrategy>();
            _strategy = new MaxBlockInCachePruneStrategy(_baseStrategy, MaxBlockFromPersisted);
        }

        [Test]
        public void ShouldPruneDirtyNode_should_return_true_when_persistable_commit_sets_reach_max_block_from_persisted()
        {
            TrieStoreState state = new(100, 200, 100, 58, MaxBlockFromPersisted);

            _baseStrategy.ShouldPruneDirtyNode(state).Returns(false);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.True);
        }

        [Test]
        public void ShouldPruneDirtyNode_should_delegate_to_base_strategy_when_persistable_commit_sets_are_fewer_than_max_block_from_persisted()
        {
            TrieStoreState state = new(100, 200, 100, 59, MaxBlockFromPersisted - 1);

            _baseStrategy.ShouldPruneDirtyNode(state).Returns(true);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.True);
            _baseStrategy.ShouldPruneDirtyNode(state).Returns(false);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.False);
        }

        // A reorg below the last persisted block queues commit sets while the head and the last persisted block stay put.
        [Test]
        public void ShouldPruneDirtyNode_should_return_true_for_commit_sets_queued_below_last_persisted_block()
        {
            TrieStoreState state = new(100, 200, 400, 392, MaxBlockFromPersisted);

            _baseStrategy.ShouldPruneDirtyNode(state).Returns(false);
            Assert.That(_strategy.ShouldPruneDirtyNode(state), Is.True);
        }
    }
}
