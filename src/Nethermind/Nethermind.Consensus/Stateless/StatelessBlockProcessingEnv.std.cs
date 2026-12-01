// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Logging;
using Nethermind.State;
using Nethermind.Trie.Pruning;

namespace Nethermind.Consensus.Stateless;

public partial class StatelessBlockProcessingEnv
{
    public Func<ITrieStore, IKeyValueStoreWithBatching, IWorldStateScopeProvider>? WorldStateScopeProviderFactory { get; init; }

    private static partial IWorldState CreateWorldState(IWorldStateScopeProvider scopeProvider, ILogManager logManager) =>
        new StatelessExecutingWorldState(new WorldState(scopeProvider, logManager));

    private static partial ICodeCache CreateCodeCache() => new StaticCodeCache(CodeCacheCapacity);

    private partial IWorldStateScopeProvider CreateScopeProvider(Witness witness, ILogManager logManager) =>
        WorldStateScopeProviderFactory is { } factory
            ? factory(WitnessNodeStorage.CreateTrieStore(witness.State), witness.CreateCodeDb())
            : new TrieStoreScopeProvider(WitnessNodeStorage.CreateTrieStore(witness.State), witness.CreateCodeDb(), UnavailableStateHeaderProvider.Instance, logManager);
}
