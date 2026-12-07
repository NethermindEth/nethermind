// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Serialization.Ssz.Merkleization;

/// <summary>Whether the guest's zkVM hashes merkle pairs with OpenVM's SHA-256 compression instruction.</summary>
/// <remarks>
/// Only the ZisK and OpenVM guests define <c>nethermind_sha256_merkle_pair</c> (their <c>merkle.S</c>), so the choice
/// cannot be a compile-time symbol here. <see cref="IsActive"/> is <see langword="false"/> as written; the OpenVM
/// guest's <c>substitutions.xml</c> stubs it to <see langword="true"/> at link time. ILC then folds the check, so the
/// OpenVM guest calls the instruction directly and the guests without <c>merkle.S</c> never reference its symbol.
/// The flag also selects the OpenVM digest word order; each guest switches on only its own flag.
/// </remarks>
internal readonly struct OpenVmSha256Flag
{
    public static bool IsActive => false;
}
