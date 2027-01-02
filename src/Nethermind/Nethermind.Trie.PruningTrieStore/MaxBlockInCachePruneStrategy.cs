// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Trie.PruningTrieStore;

public class MaxBlockInCachePruneStrategy(IPruningStrategy baseStrategy, ulong maxBlockFromPersisted) : IPruningStrategy
{
    public bool DeleteObsoleteKeys => baseStrategy.DeleteObsoleteKeys;

    public bool ShouldPruneDirtyNode(TrieStoreState state)
    {
        // Persist snapshot if too many commit sets are persistable. Prevent very long memory prune
        if (state.PersistableCommitSetCount >= maxBlockFromPersisted) return true;
        return baseStrategy.ShouldPruneDirtyNode(state);
    }

    public bool ShouldPrunePersistedNode(TrieStoreState state) => baseStrategy.ShouldPrunePersistedNode(state);
}
