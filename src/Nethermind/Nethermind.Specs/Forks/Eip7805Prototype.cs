// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;

namespace Nethermind.Specs.Forks;

/// <summary>
/// Prototype fork for EIP-7805 inclusion lists on top of Amsterdam. Not scheduled on any network; exists so a
/// devnet can activate them on their own, through <c>eip7805TransitionTimestamp</c>, this label, or the
/// Geth-genesis <c>eip7805PrototypeTime</c>, and so the execution-specs FOCIL fixtures have a fork to alias to
/// (<c>--forkAlias Bogota=Eip7805Prototype</c>).
/// </summary>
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
