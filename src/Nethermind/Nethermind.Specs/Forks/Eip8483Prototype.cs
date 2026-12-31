// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>
/// Prototype fork for EIP-8483 post-quantum registration requests on top of Amsterdam. Not scheduled on any
/// network; kept alongside <see cref="Heze"/> for configs using <c>eip8483PrototypeTime</c>.
/// </summary>
public class Eip8483Prototype() : NamedReleaseSpec<Eip8483Prototype>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Eip8483Prototype";
        spec.IsEip8483Enabled = true;
    }
}
