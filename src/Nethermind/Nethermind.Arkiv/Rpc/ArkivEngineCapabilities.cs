// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Linq;
using Nethermind.JsonRpc;

namespace Nethermind.Arkiv.Rpc;

/// <summary>
/// The Engine API capabilities an Arkiv node exchanges (<c>engine_exchangeCapabilities</c>): the stock ones without the
/// execution witness methods and endpoints, which an Arkiv node refuses (<see cref="ArkivWitnessRefusal"/>).
/// </summary>
/// <remarks>
/// The witness methods are told apart by name (<c>engine_newPayloadWithWitnessV*</c> and the SSZ paths ending in
/// <c>/witness</c>), so a later version of them is left out as well. The Merge plugin also reads these capabilities to
/// decide whether the block processor captures witnesses, which it then does not. The SSZ-REST capabilities document
/// (<c>GET /engine/v1/capabilities</c>) is not built from them: <see cref="ArkivSszEndpoints"/> filters it by the same names.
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
