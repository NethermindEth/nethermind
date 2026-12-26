// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie.Pruning;

namespace Nethermind.Consensus.Stateless;

public partial class StatelessBlockProcessingEnv
{
    private static partial IWorldState CreateWorldState(IWorldStateScopeProvider scopeProvider, ILogManager logManager) =>
        new StatelessExecutingWorldState(new WorldState(scopeProvider, logManager));

    private static partial ICodeCache CreateCodeCache() => new StaticCodeCache(CodeCacheCapacity);

    // Must not share nodes between lookups: the guest's TrieNode.Unseal mutates written nodes in place.
    private partial IWorldStateScopeProvider CreateScopeProvider(Witness witness, ILogManager logManager) =>
        CreateScopeProvider(WitnessNodeStorage.CreateTrieStore(witness.State), witness.CreateCodeDb());

    protected virtual IWorldStateScopeProvider CreateScopeProvider(ITrieStore trieStore, IKeyValueStoreWithBatching codeDb) =>
        new TrieStoreScopeProvider(trieStore, codeDb, UnavailableStateHeaderProvider.Instance, logManager);
}
