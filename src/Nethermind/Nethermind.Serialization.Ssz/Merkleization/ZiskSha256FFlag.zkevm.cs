// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Serialization.Ssz.Merkleization;

/// <summary>Whether the guest's zkVM hashes merkle pairs with ZisK's SHA-256 compression precompile.</summary>
/// <remarks>
/// The guests share a managed build. ZisK's <c>substitutions.xml</c> enables its compression and digest conversion
/// at link time. This assembly does not reference <c>Nethermind.Core</c>, so it cannot share <c>ZiskFlag</c>.
/// </remarks>
internal readonly struct ZiskSha256FFlag
{
    public static bool IsActive => false;
}
