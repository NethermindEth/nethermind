// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>
/// The fork bogota-devnet-3 runs: <see cref="Eip8141Prototype"/> plus EIP-8298 and EIP-8151.
/// Not scheduled on any network; the devnet genesis labels it <c>bogotaTime</c>.
/// </summary>
public class BogotaDevnet3() : NamedReleaseSpec<BogotaDevnet3>(Eip8141Prototype.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "BogotaDevnet3";
        spec.IsEip8298Enabled = true;
        spec.IsEip8151Enabled = true;
    }
}
