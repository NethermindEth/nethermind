// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Fork enabling EIP-8483 post-quantum registration requests on top of Amsterdam.</summary>
/// <remarks>
/// The Engine API versions stay Amsterdam's. EIP-7851 and EIP-8151 follow in <see cref="Bogota2"/>, and
/// EIP-7805 inclusion lists are <see cref="Eip7805Prototype"/>.
/// </remarks>
public class Bogota() : NamedReleaseSpec<Bogota>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Bogota";
        spec.IsEip8483Enabled = true;
    }
}
