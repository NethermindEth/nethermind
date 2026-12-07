// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Bogota as scoped for hegota-devnet-0: the post-quantum EIPs 8141, 8298, 8151 and 8483 on top of Amsterdam.</summary>
public class Bogota() : NamedReleaseSpec<Bogota>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Bogota";
        spec.IsEip8141Enabled = true;
        spec.IsEip8298Enabled = true;
        spec.IsEip8151Enabled = true;
        spec.IsEip8483Enabled = true;
    }
}
