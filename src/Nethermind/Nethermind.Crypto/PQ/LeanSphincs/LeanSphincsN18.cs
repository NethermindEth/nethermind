// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: MIT
// Vendored from NethermindEth/nethermind-pq; see PQ/README.md.

using System;

namespace Nethermind.PQ.Ethereum.LeanSphincs;

/// <summary>
/// The two pruning profiles of leanSPHINCS (<see cref="LeanSphincsN18"/>): the signer keeps the first 2^b leaves of the
/// top tree. The profile is part of the key: one seed gives a different public key under each profile.
/// </summary>
internal enum LeanSphincsN18Profile
{
    /// <summary>b = 10: 340,000 signatures per key; key generation of about 0.57 million permutations.</summary>
    Standard = 10,

    /// <summary>b = 18: 32,610,000 signatures per key; key generation of about 145 million permutations.</summary>
    Automated = 18,
}

/// <summary>
/// leanSPHINCS as specified by ethereum/lean-sphincs (formal/Scheme/Spec.lean at commit 164608f): the stateless
/// hash-based signature with the structure of SLH-DSA (FORS under a hypertree) on Keccak-256 and SHAKE256, with
/// WOTS+C one-time keys, n = 18, layers of heights 5, 5 and 18 (bottom first), FORS with k = 16 trees of height 10 and
/// WOTS+C with 36 chains of 16 positions whose digits sum to 340. Messages are 36 bytes.
/// </summary>
/// <remarks>
/// This is not the parameter set of <see cref="LeanSphincs"/>, which follows the earlier leanVM draft (n = 16).
/// Create a key with <see cref="LeanSphincsN18PrivateKey.Generate"/> or <see cref="LeanSphincsN18PrivateKey.FromSeed"/>,
/// sign with <see cref="LeanSphincsN18PrivateKey.Sign"/> and verify with <see cref="Verify"/>.
/// </remarks>
internal static class LeanSphincsN18
{
    /// <summary>The size of the secret seed, which with the profile is the whole secret key, in bytes.</summary>
    public const int SeedSize = 32;

    /// <summary>The size of a public key (P then the root) in bytes: 36.</summary>
    public const int PublicKeySize = 2 * LeanSphincsN18Core.N;

    /// <summary>The size of a message in bytes.</summary>
    public const int MessageSize = 36;

    /// <summary>The size of a signature in bytes: 5,646.</summary>
    public const int SignatureSize = LeanSphincsN18Core.SignatureSize;

    /// <summary>The number of signatures one key may make under a profile, at the 143-bit level the specification proves.</summary>
    public static long SignatureLimit(LeanSphincsN18Profile profile) => profile switch
    {
        LeanSphincsN18Profile.Standard => 340_000,
        LeanSphincsN18Profile.Automated => 32_610_000,
        _ => throw new ArgumentOutOfRangeException(nameof(profile)),
    };

    /// <summary>Verifies a signature. Returns false for a wrong signature and for inputs of the wrong length.</summary>
    /// <param name="publicKey">The 36-byte public key.</param>
    /// <param name="message">The 36-byte message.</param>
    /// <param name="signature">The 5,646-byte signature.</param>
    /// <remarks>At most 829 Keccak-f[1600] permutations, in at most 812 Keccak-256 calls.</remarks>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        LeanSphincsN18Core.Verify(publicKey, message, signature);
}
