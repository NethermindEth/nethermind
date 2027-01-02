// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Trie.PruningTrieStore
{
    public static class Prune
    {
        public static IPruningStrategy WhenCacheReaches(long dirtySizeInBytes)
            => new MemoryLimit(dirtySizeInBytes);

        public static IPruningStrategy WhenPersistedCacheReaches(this IPruningStrategy baseStrategy, long persistedMemoryLimit)
            => new PersistedMemoryLimit(baseStrategy, persistedMemoryLimit);

        public static IPruningStrategy DontDeleteObsoleteNode(this IPruningStrategy baseStrategy)
            => new DontDeleteObsoleteNodeStrategy(baseStrategy);

        public static IPruningStrategy WhenLastPersistedBlockIsTooOld(this IPruningStrategy baseStrategy, ulong maxBlockInCache)
            => new MaxBlockInCachePruneStrategy(baseStrategy, maxBlockInCache);

        public static IPruningStrategy UnlessLastPersistedBlockIsTooNew(this IPruningStrategy baseStrategy, ulong minBlockInCache)
            => new MinBlockInCachePruneStrategy(baseStrategy, minBlockInCache);

    }
}
