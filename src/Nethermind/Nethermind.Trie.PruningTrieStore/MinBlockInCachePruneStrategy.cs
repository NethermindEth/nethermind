// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Trie.PruningTrieStore;

public class MinBlockInCachePruneStrategy(IPruningStrategy baseStrategy, ulong minBlockFromPersisted) : IPruningStrategy
{
    public bool DeleteObsoleteKeys => baseStrategy.DeleteObsoleteKeys;

    public bool ShouldPruneDirtyNode(TrieStoreState state)
    {
        // Never persist snapshot if too few commit sets are persistable. Prevent taking snapshot too often.
        if (state.PersistableCommitSetCount < minBlockFromPersisted) return false;
        return baseStrategy.ShouldPruneDirtyNode(state);
    }

    public bool ShouldPrunePersistedNode(TrieStoreState state) => baseStrategy.ShouldPrunePersistedNode(state);
}
