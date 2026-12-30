// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Specs;

namespace Nethermind.Evm.Precompiles;

/// <summary>Selects the cached implementation only for calls that meet the cache admission threshold.</summary>
internal sealed class GasFilteredPrecompile(IPrecompile uncached, IPrecompile cached) : IPrecompile
{
    internal const ulong MinCachedGasCost = 100;

    public string Name => uncached.Name;
    public ulong BaseGasCost(IReleaseSpec spec) => uncached.BaseGasCost(spec);
    public ulong DataGasCost(ReadOnlyMemory<byte> input, IReleaseSpec spec) => uncached.DataGasCost(input, spec);

    internal IPrecompile Select(ulong chargedGas) => chargedGas < MinCachedGasCost ? uncached : cached;

    // Direct callers have no VM gas charge to reuse.
    public Result<byte[]> Run(ReadOnlyMemory<byte> input, IReleaseSpec spec)
    {
        ulong baseCost = BaseGasCost(spec);
        IPrecompile implementation = baseCost < MinCachedGasCost && DataGasCost(input, spec) < MinCachedGasCost - baseCost
            ? uncached : cached;
        return implementation.Run(input, spec);
    }
}
