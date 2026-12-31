// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Fork enabling EIP-8483 post-quantum registration requests on top of Amsterdam.</summary>
/// <remarks>
/// Sits between <see cref="Amsterdam"/> and <see cref="Bogota"/>, keeping Amsterdam's Engine API versions.
/// Scheduled by the Geth-genesis <c>hegotaTime</c>.
/// </remarks>
public class Hegota() : NamedReleaseSpec<Hegota>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Hegota";
        spec.IsEip8483Enabled = true;
    }
}
