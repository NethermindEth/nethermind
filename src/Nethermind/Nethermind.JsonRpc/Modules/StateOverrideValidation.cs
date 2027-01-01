// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;

[assembly: InternalsVisibleTo("Nethermind.LightClient")]

namespace Nethermind.JsonRpc.Modules;

internal static class StateOverrideValidation
{
    private static string StorageConflictMessage(Address address) =>
        $"account {address.ToString(withEip55Checksum: true)} has both 'state' and 'stateDiff'";

    /// <summary>
    /// Returns the error for an account override that sets both <c>state</c> and <c>stateDiff</c>, or
    /// <see langword="null"/> if it sets at most one of them.
    /// </summary>
    public static string? GetStorageConflictError(Address address, AccountOverride? accountOverride) =>
        accountOverride is { State: not null, StateDiff: not null }
            ? StorageConflictMessage(address)
            : null;

    /// <summary>
    /// Returns the storage conflict error of the lowest conflicting address in <paramref name="overrides"/>, or
    /// <see langword="null"/> if no account override sets both <c>state</c> and <c>stateDiff</c>.
    /// </summary>
    /// <remarks>Geth applies overrides in ascending address order and stops at the first conflict.</remarks>
    public static string? GetStorageConflictError(Dictionary<Address, AccountOverride>? overrides) =>
        GetError(overrides, spec: null)?.Message;

    /// <summary>
    /// Returns the error of the lowest address with a storage conflict or, when a spec is supplied, an invalid precompile move.
    /// </summary>
    public static (string Message, int Code)? GetError(Dictionary<Address, AccountOverride>? overrides, IReleaseSpec? spec)
    {
        if (overrides is null) return null;

        Address? lowest = null;
        foreach ((Address address, AccountOverride? accountOverride) in overrides)
        {
            if (spec is not null && accountOverride?.MovePrecompileToAddress is not null)
                return GetErrorWithPrecompileMoves(overrides, spec);

            if (accountOverride is { State: not null, StateDiff: not null } && (lowest is null || address.CompareTo(lowest) < 0))
                lowest = address;
        }

        return lowest is null ? null : (StorageConflictMessage(lowest), ErrorCodes.InvalidParams);
    }

    // Geth applies overrides in ascending address order and checks the move of an account before its storage.
    private static (string Message, int Code)? GetErrorWithPrecompileMoves(Dictionary<Address, AccountOverride> overrides, IReleaseSpec spec)
    {
        Address[] addresses = [.. overrides.Keys];
        Array.Sort(addresses);
        foreach (Address address in addresses)
        {
            AccountOverride? accountOverride = overrides[address];
            if (accountOverride?.MovePrecompileToAddress is { } destination
                && StateOverridesExtensions.GetPrecompileMoveError(address, destination, spec.IsPrecompile(address), overrides) is { } moveError)
                return (moveError, ErrorCodes.InvalidInput);

            if (GetStorageConflictError(address, accountOverride) is { } storageError)
                return (storageError, ErrorCodes.InvalidParams);
        }

        return null;
    }
}
