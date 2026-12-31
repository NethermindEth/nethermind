// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Fork following <see cref="Hegota"/> while preserving the Amsterdam Engine API surface.</summary>
/// <remarks>
/// EIP-8141 frame transactions are not bundled here. A chain enabling EIP-8141
/// alongside Bogota must schedule <c>eip8141TransitionTimestamp</c> separately.
/// </remarks>
public class Bogota() : NamedReleaseSpec<Bogota>(Hegota.Instance)
{
    public override void Apply(NamedReleaseSpec spec) => spec.Name = "Bogota";
}
