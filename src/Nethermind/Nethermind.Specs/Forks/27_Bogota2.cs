// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Fork enabling EIP-7851 <c>SETSELFDELEGATE</c> and EIP-8151 on top of <see cref="Bogota"/>.</summary>
/// <remarks>
/// Not scheduled on any network; the Geth-genesis <c>bogota2Time</c> activates it, so that a devnet can run
/// <see cref="Bogota"/> on its own first.
/// </remarks>
public class Bogota2() : NamedReleaseSpec<Bogota2>(Bogota.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Bogota2";
        spec.IsEip7851Enabled = true;
        spec.IsEip8151Enabled = true;
    }
}
