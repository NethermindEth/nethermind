// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Bogota as scoped for hegota-devnet-1: the post-quantum EIPs 8141, 7851, 8151, 8483 and 8565 plus EIP-4758 SENDALL on top of Amsterdam.</summary>
public class Bogota() : NamedReleaseSpec<Bogota>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Bogota";
        spec.IsEip8141Enabled = true;
        spec.IsEip7851Enabled = true;
        spec.IsEip8151Enabled = true;
        spec.IsEip8483Enabled = true;
        spec.IsEip8565Enabled = true;
        spec.IsEip4758Enabled = true;
    }
}
