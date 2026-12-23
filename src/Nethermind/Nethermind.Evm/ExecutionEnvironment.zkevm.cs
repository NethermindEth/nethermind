// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Evm;

public sealed partial class ExecutionEnvironment
{
    private static EvmObjectPool<ExecutionEnvironment> _pool => field ??= new();

    internal const bool KeepsCachedReferences = false;

    /// <summary>The limbs of <see cref="Caller"/> and <see cref="ExecutingAccount"/> that CALLER and ADDRESS last pushed in this environment.</summary>
    /// <remarks>Each is valid while its key is the same instance as the address, which a rent of a pooled environment changes.</remarks>
    internal AddressWordCache CallerWordCache, ExecutingAccountWordCache;
}

/// <summary>The low three limbs of a 20-byte address's word, and the instance they were read from.</summary>
/// <remarks>
/// An <see cref="Address"/> does not change, so the limbs stay valid while the key is the same instance. Reading them
/// again from the address takes two reads across 8-byte words and four byte reverses.
/// </remarks>
internal struct AddressWordCache
{
    public Address? Key;
    public ulong U0, U1, U2;
}
