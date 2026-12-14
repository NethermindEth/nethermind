// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.State;
using Nethermind.Trie.Pruning;

namespace Nethermind.Trie.PruningTrieStore;

public interface IFullPrunerFactory
{
    FullPruner? Create(IWorldStateManager worldStateManager, IPruningTrieStore trieStore);
}
