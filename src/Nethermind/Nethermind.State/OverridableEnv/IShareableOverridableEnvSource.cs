// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Nethermind.Core;
using Nethermind.Evm;

namespace Nethermind.State.OverridableEnv;

/// <summary>
/// Thread-safe source of <see cref="IOverridableEnv{T}"/> scopes. Callers hold a
/// <see cref="Scope{T}"/> for the request lifetime; the env is recycled on dispose. Concurrent
/// callers each get an independent env, so there is no shared mutable state.
/// </summary>
public interface IShareableOverridableEnvSource<T> : IDisposable
{
    /// <remarks>
    /// When <paramref name="blockOverride"/> is supplied it is applied to <paramref name="header"/> <b>in place</b>;
    /// see <see cref="IOverridableEnv.TryBuildAndOverride"/>. Callers must pass a header they own (e.g. a clone).
    /// An implementation may leave <paramref name="stateOverride"/> unmerkleized. In that case, read the
    /// overridden state through the scope's world state. The header root does not include the override.
    /// </remarks>
    /// <returns><c>false</c> when the state at <paramref name="header"/> is unavailable.</returns>
    bool TryBuildAndOverride(BlockHeader? header, Dictionary<Address, AccountOverride>? stateOverride, BlockOverride? blockOverride, [NotNullWhen(true)] out Scope<T>? scope);

    /// <inheritdoc cref="IOverridableEnv.TryBuildAndOverrideAtTarget"/>
    bool TryBuildAndOverrideAtTarget(BlockHeader targetBlock, Dictionary<Address, AccountOverride>? stateOverride, [NotNullWhen(true)] out Scope<T>? scope);
}
