// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>
/// Prototype fork for EIP-8483 post-quantum registration requests on top of Amsterdam. Not scheduled on any
/// network; exists so a devnet can activate them on their own, through <c>eip8483TransitionTimestamp</c>, this
/// label, or the Geth-genesis <c>eip8483PrototypeTime</c>, and so the execution-specs EIP-8483 fixtures have a
/// fork to alias to (<c>--forkAlias Bogota=Eip8483Prototype</c>).
/// </summary>
public class Eip8483Prototype() : NamedReleaseSpec<Eip8483Prototype>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Eip8483Prototype";
        spec.IsEip8483Enabled = true;
    }
}
