// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Linq;
using Nethermind.JsonRpc;

namespace Nethermind.Arkiv.Rpc;

/// <summary>
/// The Engine API capabilities an Arkiv node advertises: the stock ones without the execution witness methods and
/// endpoints, which an Arkiv node refuses (<see cref="ArkivWitnessRefusal"/>).
/// </summary>
/// <remarks>
/// The witness methods are told apart by name (<c>engine_newPayloadWithWitnessV*</c> and the SSZ paths ending in
/// <c>/witness</c>), so a later version of them is left out as well. The Merge plugin also reads these capabilities to
/// decide whether the block processor captures witnesses, which it then does not.
/// </remarks>
public sealed class ArkivEngineCapabilities(IRpcCapabilitiesProvider inner) : IRpcCapabilitiesProvider
{
    private FrozenDictionary<string, RpcCapabilityOptions>? _capabilities;

    public FrozenDictionary<string, RpcCapabilityOptions> GetEngineCapabilities() =>
        _capabilities ??= inner.GetEngineCapabilities()
            .Where(static c => !IsWitness(c.Key))
            .ToFrozenDictionary();

    internal static bool IsWitness(string capability) => capability.Contains("witness", StringComparison.OrdinalIgnoreCase);
}
