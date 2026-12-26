// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Specs.Forks;

/// <summary>Prototype fork for EIP-7805 inclusion lists on top of Amsterdam.</summary>
/// <remarks>
/// This fork is intentionally separate from <see cref="Bogota"/>. Bogota preserves the Amsterdam
/// Engine API surface, while this prototype enables the EIP-7805 Engine API methods explicitly.
/// </remarks>
public class Eip7805Prototype() : NamedReleaseSpec<Eip7805Prototype>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Eip7805Prototype";
        spec.IsEip7805Enabled = true;
        spec.EngineApiNewPayloadVersion = EngineApiVersions.NewPayload.V6;
        spec.EngineApiForkchoiceVersion = EngineApiVersions.Fcu.V5;
    }
}
