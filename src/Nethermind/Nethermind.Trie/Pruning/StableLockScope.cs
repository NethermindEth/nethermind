// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;

namespace Nethermind.Trie.Pruning;

/// <summary>
/// Holds the scope and pruning locks while the persisted trie state must remain stable.
/// </summary>
public ref struct StableLockScope : IDisposable
{
    public Lock.Scope scopeLockScope;
    public Lock.Scope pruneLockScope;

    public void Dispose()
    {
        pruneLockScope.Dispose();
        scopeLockScope.Dispose();
    }
}
