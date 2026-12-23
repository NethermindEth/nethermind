// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Trie.PruningTrieStore
{
    public interface IPruningStrategy
    {
        bool DeleteObsoleteKeys { get; }
        bool ShouldPruneDirtyNode(TrieStoreState state);
        bool ShouldPrunePersistedNode(TrieStoreState state);
    }
}
