// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Trie.PruningTrieStore
{
    public class Archive : IPersistenceStrategy
    {
        private Archive() { }

        public static Archive Instance { get; } = new();

        public bool ShouldPersist(ulong blockNumber) => true;

        public bool IsFullPruning => false;
    }
}
