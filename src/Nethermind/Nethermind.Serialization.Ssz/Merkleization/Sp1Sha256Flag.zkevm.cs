// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Serialization.Ssz.Merkleization;

/// <summary>Whether the guest's zkVM hashes merkle pairs with SP1's SHA-256 extend and compress precompiles.</summary>
/// <remarks>
/// The guests share a managed build. SP1's <c>substitutions.xml</c> enables its schedule layout and precompiles
/// at link time.
/// </remarks>
internal readonly struct Sp1Sha256Flag
{
    public static bool IsActive => false;
}
