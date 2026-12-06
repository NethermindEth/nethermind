// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.Precompiles;

namespace Nevm;

/// <summary>The Ethereum precompiles plus <see cref="NevmOptions.ExtraPrecompiles"/>.</summary>
internal sealed class ExtraPrecompileProvider : IPrecompileProvider
{
    private readonly FrozenDictionary<AddressAsKey, CodeInfo> _precompiles;

    public ExtraPrecompileProvider(IReadOnlyDictionary<Address, IPrecompile> extra)
    {
        Dictionary<AddressAsKey, CodeInfo> precompiles = [with(new EthereumPrecompileProvider().GetPrecompiles())];
        foreach (KeyValuePair<Address, IPrecompile> entry in extra)
        {
            if (!entry.Key.CouldBePrecompile())
                throw new ArgumentException($"Precompile address {entry.Key} must have its first 16 bytes zero.", nameof(extra));
            precompiles[entry.Key] = new CodeInfo(entry.Value);
        }

        _precompiles = precompiles.ToFrozenDictionary();
    }

    public FrozenDictionary<AddressAsKey, CodeInfo> GetPrecompiles() => _precompiles;
}

/// <summary>A fork whose precompile set includes <see cref="NevmOptions.ExtraPrecompiles"/>.</summary>
/// <remarks>The VM asks the spec, not the provider, whether an address is a precompile.</remarks>
internal sealed class ExtraPrecompilesSpec(IReleaseSpec spec, IEnumerable<Address> extra) : ReleaseSpecDecorator(spec), IReleaseSpec
{
    private readonly FrozenSet<AddressAsKey> _precompiles = BuildPrecompiles(spec, extra);

    FrozenSet<AddressAsKey> IReleaseSpec.Precompiles => _precompiles;

    bool IReleaseSpec.IsPrecompile(Address address) => address.CouldBePrecompile() && _precompiles.Contains(address);

    private static FrozenSet<AddressAsKey> BuildPrecompiles(IReleaseSpec spec, IEnumerable<Address> extra)
    {
        HashSet<AddressAsKey> precompiles = [.. spec.Precompiles];
        foreach (Address address in extra)
            precompiles.Add(address);
        return precompiles.ToFrozenSet();
    }
}
