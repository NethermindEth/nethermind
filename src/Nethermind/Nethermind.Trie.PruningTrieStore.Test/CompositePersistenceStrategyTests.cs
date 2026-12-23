// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using NUnit.Framework;

namespace Nethermind.Trie.PruningTrieStore.Test;

public class CompositePersistenceStrategyTests
{
    [TestCase(3UL, ExpectedResult = true)]
    [TestCase(4UL, ExpectedResult = true)]
    [TestCase(5UL, ExpectedResult = false)]
    public bool Should_persist_when_any_inner_strategy_matches(ulong blockNumber)
        => new CompositePersistenceStrategy(new ConstantInterval(2), new ConstantInterval(3)).ShouldPersist(blockNumber);
}
