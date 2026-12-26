// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Serialization.Ssz.Merkleization;

/// <summary>Whether the guest's zkVM merkleizes with libairbender's <c>airbender_sha256_tree</c>.</summary>
/// <remarks>
/// Only the Airbender guest links libairbender, so the choice cannot be a compile-time symbol here.
/// <see cref="IsActive"/> is <see langword="false"/> as written; the Airbender guest's optional <c>sha256-tree.xml</c> stubs it to
/// <see langword="true"/> at link time. ILC then folds the check, so the other guests never reference the symbol.
/// </remarks>
internal readonly struct AirbenderSha256TreeFlag
{
    public static bool IsActive => false;
}
