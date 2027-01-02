// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Trie.PruningTrieStore;

public record TrieStoreState(
    long PersistedCacheMemory,
    long DirtyCacheMemory,
    ulong LatestCommittedBlock,
    ulong LastPersistedBlock,
    // Queued commit sets at or below the pruning boundary: what the next snapshot can persist.
    ulong PersistableCommitSetCount);
