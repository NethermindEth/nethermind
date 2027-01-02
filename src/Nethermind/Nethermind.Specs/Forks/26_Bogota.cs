// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Fork enabling EIP-8483 post-quantum registration requests on top of Amsterdam.</summary>
/// <remarks>
/// Preserves the Amsterdam Engine API surface. EIP-8141 frame transactions are not bundled here;
/// a chain enabling EIP-8141 alongside Bogota must schedule <c>eip8141TransitionTimestamp</c> separately.
/// </remarks>
public class Bogota() : NamedReleaseSpec<Bogota>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec)
    {
        spec.Name = "Bogota";
        spec.IsEip8483Enabled = true;
    }
}
