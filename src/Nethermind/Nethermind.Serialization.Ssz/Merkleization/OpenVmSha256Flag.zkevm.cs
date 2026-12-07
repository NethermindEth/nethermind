// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Serialization.Ssz.Merkleization;

/// <summary>Whether the guest's zkVM hashes merkle pairs with OpenVM's SHA-256 compression instruction.</summary>
/// <remarks>
/// The guests share a managed build. OpenVM's <c>substitutions.xml</c> enables its compression and digest conversion
/// at link time.
/// </remarks>
internal readonly struct OpenVmSha256Flag
{
    public static bool IsActive => false;
}
