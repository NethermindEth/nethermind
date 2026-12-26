// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Numerics;

namespace Nethermind.PQ.Lms;

/// <summary>
/// A Leighton-Micali one-time signature (LM-OTS) parameter set of RFC 8554 (section 4.1) and NIST SP 800-208:
/// SHA-256 with n = 32 bytes (RFC 8554) or SHA-256/192 with n = 24 bytes (SP 800-208), Winternitz width w = 1, 2, 4, 8.
/// </summary>
public sealed class LmotsParameters
{
    private static readonly List<LmotsParameters> All = [];

    /// <summary>LMOTS_SHA256_N32_W1.</summary>
    public static readonly LmotsParameters Sha256N32W1 = new(1, "LMOTS_SHA256_N32_W1", 32, 1);
    /// <summary>LMOTS_SHA256_N32_W2.</summary>
    public static readonly LmotsParameters Sha256N32W2 = new(2, "LMOTS_SHA256_N32_W2", 32, 2);
    /// <summary>LMOTS_SHA256_N32_W4.</summary>
    public static readonly LmotsParameters Sha256N32W4 = new(3, "LMOTS_SHA256_N32_W4", 32, 4);
    /// <summary>LMOTS_SHA256_N32_W8.</summary>
    public static readonly LmotsParameters Sha256N32W8 = new(4, "LMOTS_SHA256_N32_W8", 32, 8);
    /// <summary>LMOTS_SHA256_N24_W1 (SP 800-208).</summary>
    public static readonly LmotsParameters Sha256N24W1 = new(5, "LMOTS_SHA256_N24_W1", 24, 1);
    /// <summary>LMOTS_SHA256_N24_W2 (SP 800-208).</summary>
    public static readonly LmotsParameters Sha256N24W2 = new(6, "LMOTS_SHA256_N24_W2", 24, 2);
    /// <summary>LMOTS_SHA256_N24_W4 (SP 800-208).</summary>
    public static readonly LmotsParameters Sha256N24W4 = new(7, "LMOTS_SHA256_N24_W4", 24, 4);
    /// <summary>LMOTS_SHA256_N24_W8 (SP 800-208).</summary>
    public static readonly LmotsParameters Sha256N24W8 = new(8, "LMOTS_SHA256_N24_W8", 24, 8);

    private LmotsParameters(uint typeCode, string name, int n, int w)
    {
        TypeCode = typeCode;
        Name = name;
        N = n;
        W = w;
        int u = 8 * n / w;
        int v = (BitOperations.Log2((uint)(((1 << w) - 1) * u)) + 1 + w - 1) / w;
        P = u + v;
        Ls = 16 - v * w;
        Digits = u;
        All.Add(this);
    }

    /// <summary>The type code that the serialisations carry.</summary>
    public uint TypeCode { get; }

    /// <summary>The name in the RFC.</summary>
    public string Name { get; }

    /// <summary>The hash output length n in bytes.</summary>
    public int N { get; }

    /// <summary>The Winternitz width w in bits.</summary>
    public int W { get; }

    /// <summary>The number of n-byte chains p.</summary>
    public int P { get; }

    /// <summary>The left shift of the checksum.</summary>
    public int Ls { get; }

    /// <summary>The number of digits of the message hash, 8n/w.</summary>
    internal int Digits { get; }

    /// <summary>The length of an LM-OTS signature: type code, randomiser C and p chain values.</summary>
    public int SignatureLength => 4 + N + P * N;

    /// <summary>Finds the parameter set with the given type code.</summary>
    public static bool TryGet(uint typeCode, [NotNullWhen(true)] out LmotsParameters? parameters)
    {
        parameters = typeCode >= 1 && typeCode <= All.Count ? All[(int)typeCode - 1] : null;
        return parameters is not null;
    }

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>
/// A Merkle tree parameter set of LMS (RFC 8554 section 5.1 and SP 800-208): SHA-256 with
/// m = 32 or SHA-256/192 with m = 24 bytes, tree height 5, 10, 15, 20 or 25.
/// </summary>
public sealed class LmsParameters
{
    private static readonly List<LmsParameters> All = [];

    /// <summary>LMS_SHA256_M32_H5.</summary>
    public static readonly LmsParameters Sha256M32H5 = new(5, "LMS_SHA256_M32_H5", 32, 5);
    /// <summary>LMS_SHA256_M32_H10.</summary>
    public static readonly LmsParameters Sha256M32H10 = new(6, "LMS_SHA256_M32_H10", 32, 10);
    /// <summary>LMS_SHA256_M32_H15.</summary>
    public static readonly LmsParameters Sha256M32H15 = new(7, "LMS_SHA256_M32_H15", 32, 15);
    /// <summary>LMS_SHA256_M32_H20.</summary>
    public static readonly LmsParameters Sha256M32H20 = new(8, "LMS_SHA256_M32_H20", 32, 20);
    /// <summary>LMS_SHA256_M32_H25.</summary>
    public static readonly LmsParameters Sha256M32H25 = new(9, "LMS_SHA256_M32_H25", 32, 25);
    /// <summary>LMS_SHA256_M24_H5 (SP 800-208).</summary>
    public static readonly LmsParameters Sha256M24H5 = new(10, "LMS_SHA256_M24_H5", 24, 5);
    /// <summary>LMS_SHA256_M24_H10 (SP 800-208).</summary>
    public static readonly LmsParameters Sha256M24H10 = new(11, "LMS_SHA256_M24_H10", 24, 10);
    /// <summary>LMS_SHA256_M24_H15 (SP 800-208).</summary>
    public static readonly LmsParameters Sha256M24H15 = new(12, "LMS_SHA256_M24_H15", 24, 15);
    /// <summary>LMS_SHA256_M24_H20 (SP 800-208).</summary>
    public static readonly LmsParameters Sha256M24H20 = new(13, "LMS_SHA256_M24_H20", 24, 20);
    /// <summary>LMS_SHA256_M24_H25 (SP 800-208).</summary>
    public static readonly LmsParameters Sha256M24H25 = new(14, "LMS_SHA256_M24_H25", 24, 25);

    private LmsParameters(uint typeCode, string name, int m, int height)
    {
        TypeCode = typeCode;
        Name = name;
        M = m;
        Height = height;
        All.Add(this);
    }

    /// <summary>The type code that the serialisations carry (5 to 14).</summary>
    public uint TypeCode { get; }

    /// <summary>The name in the RFC.</summary>
    public string Name { get; }

    /// <summary>The node size m in bytes.</summary>
    public int M { get; }

    /// <summary>The tree height h; the tree has 2^h one-time keys.</summary>
    public int Height { get; }

    /// <summary>Finds the parameter set with the given type code.</summary>
    public static bool TryGet(uint typeCode, [NotNullWhen(true)] out LmsParameters? parameters)
    {
        parameters = typeCode >= 5 && typeCode < 5 + (uint)All.Count ? All[(int)typeCode - 5] : null;
        return parameters is not null;
    }

    /// <summary>The length of an LMS public key: two type codes, the identifier I and the root.</summary>
    public int PublicKeyLength => 8 + LmsLayout.IdentifierLength + M;

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>The pair of parameter sets that one LMS tree uses.</summary>
/// <param name="Lms">The tree parameters.</param>
/// <param name="Ots">The one-time signature parameters; its n must equal the m of the tree.</param>
public readonly record struct LmsLevel(LmsParameters Lms, LmotsParameters Ots)
{
    /// <summary>The length of an LMS signature with these parameters.</summary>
    public int SignatureLength => 4 + Ots.SignatureLength + 4 + Lms.Height * Lms.M;
}

/// <summary>Sizes shared by all LMS parameter sets.</summary>
public static class LmsLayout
{
    /// <summary>The length of the key pair identifier I in bytes.</summary>
    public const int IdentifierLength = 16;
}
