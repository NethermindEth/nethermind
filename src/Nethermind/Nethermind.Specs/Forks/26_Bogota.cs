// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Specs.Forks;

/// <summary>Fork preserving the Amsterdam Engine API surface.</summary>
/// <remarks>
/// EIP-8141 frame transactions are not bundled here. A chain wanting both schedules
/// <c>eip8141TransitionTimestamp</c> alongside this fork.
/// </remarks>
public class Bogota() : NamedReleaseSpec<Bogota>(Amsterdam.Instance)
{
    public override void Apply(NamedReleaseSpec spec) => spec.Name = "Bogota";
}
