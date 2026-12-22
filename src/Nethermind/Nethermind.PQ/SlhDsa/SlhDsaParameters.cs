// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.PQ.SlhDsa;

/// <summary>The hash functions that instantiate an SLH-DSA parameter set (FIPS 205, Section 11).</summary>
public enum SlhDsaHashFamily
{
    /// <summary>SHA-256, and SHA-512 for some functions at security categories 3 and 5 (Section 11.2).</summary>
    Sha2,

    /// <summary>SHAKE256 (Section 11.1).</summary>
    Shake,
}

/// <summary>
/// One SLH-DSA parameter set: an entry of Table 2 of FIPS 205 (or, marked as draft, of Table 1 of the draft
/// SP 800-230). All twelve approved sets are static fields; nothing else distinguishes one set from another.
/// </summary>
public sealed class SlhDsaParameters
{
    /// <summary>SLH-DSA-SHA2-128s.</summary>
    public static readonly SlhDsaParameters Sha2_128s = new("SLH-DSA-SHA2-128s", SlhDsaHashFamily.Sha2, 16, 63, 7, 12, 14, 4, 1, false);

    /// <summary>SLH-DSA-SHAKE-128s.</summary>
    public static readonly SlhDsaParameters Shake128s = new("SLH-DSA-SHAKE-128s", SlhDsaHashFamily.Shake, 16, 63, 7, 12, 14, 4, 1, false);

    /// <summary>SLH-DSA-SHA2-128f.</summary>
    public static readonly SlhDsaParameters Sha2_128f = new("SLH-DSA-SHA2-128f", SlhDsaHashFamily.Sha2, 16, 66, 22, 6, 33, 4, 1, false);

    /// <summary>SLH-DSA-SHAKE-128f.</summary>
    public static readonly SlhDsaParameters Shake128f = new("SLH-DSA-SHAKE-128f", SlhDsaHashFamily.Shake, 16, 66, 22, 6, 33, 4, 1, false);

    /// <summary>SLH-DSA-SHA2-192s.</summary>
    public static readonly SlhDsaParameters Sha2_192s = new("SLH-DSA-SHA2-192s", SlhDsaHashFamily.Sha2, 24, 63, 7, 14, 17, 4, 3, false);

    /// <summary>SLH-DSA-SHAKE-192s.</summary>
    public static readonly SlhDsaParameters Shake192s = new("SLH-DSA-SHAKE-192s", SlhDsaHashFamily.Shake, 24, 63, 7, 14, 17, 4, 3, false);

    /// <summary>SLH-DSA-SHA2-192f.</summary>
    public static readonly SlhDsaParameters Sha2_192f = new("SLH-DSA-SHA2-192f", SlhDsaHashFamily.Sha2, 24, 66, 22, 8, 33, 4, 3, false);

    /// <summary>SLH-DSA-SHAKE-192f.</summary>
    public static readonly SlhDsaParameters Shake192f = new("SLH-DSA-SHAKE-192f", SlhDsaHashFamily.Shake, 24, 66, 22, 8, 33, 4, 3, false);

    /// <summary>SLH-DSA-SHA2-256s.</summary>
    public static readonly SlhDsaParameters Sha2_256s = new("SLH-DSA-SHA2-256s", SlhDsaHashFamily.Sha2, 32, 64, 8, 14, 22, 4, 5, false);

    /// <summary>SLH-DSA-SHAKE-256s.</summary>
    public static readonly SlhDsaParameters Shake256s = new("SLH-DSA-SHAKE-256s", SlhDsaHashFamily.Shake, 32, 64, 8, 14, 22, 4, 5, false);

    /// <summary>SLH-DSA-SHA2-256f.</summary>
    public static readonly SlhDsaParameters Sha2_256f = new("SLH-DSA-SHA2-256f", SlhDsaHashFamily.Sha2, 32, 68, 17, 9, 35, 4, 5, false);

    /// <summary>SLH-DSA-SHAKE-256f.</summary>
    public static readonly SlhDsaParameters Shake256f = new("SLH-DSA-SHAKE-256f", SlhDsaHashFamily.Shake, 32, 68, 17, 9, 35, 4, 5, false);

    /// <summary>
    /// DRAFT: SLH-DSA-SHA2-128-24 of the initial public draft of SP 800-230 (April 2026), at most 2^24 signatures
    /// per key. Not approved, and not checked against any other implementation.
    /// </summary>
    public static readonly SlhDsaParameters DraftSha2_128_24 = new("SLH-DSA-SHA2-128-24", SlhDsaHashFamily.Sha2, 16, 22, 1, 24, 6, 2, 1, true);

    /// <summary>DRAFT: SLH-DSA-SHAKE-128-24 of draft SP 800-230; see <see cref="DraftSha2_128_24"/>.</summary>
    public static readonly SlhDsaParameters DraftShake128_24 = new("SLH-DSA-SHAKE-128-24", SlhDsaHashFamily.Shake, 16, 22, 1, 24, 6, 2, 1, true);

    /// <summary>DRAFT: SLH-DSA-SHA2-192-24 of draft SP 800-230; see <see cref="DraftSha2_128_24"/>.</summary>
    public static readonly SlhDsaParameters DraftSha2_192_24 = new("SLH-DSA-SHA2-192-24", SlhDsaHashFamily.Sha2, 24, 21, 1, 25, 9, 3, 3, true);

    /// <summary>DRAFT: SLH-DSA-SHAKE-192-24 of draft SP 800-230; see <see cref="DraftSha2_128_24"/>.</summary>
    public static readonly SlhDsaParameters DraftShake192_24 = new("SLH-DSA-SHAKE-192-24", SlhDsaHashFamily.Shake, 24, 21, 1, 25, 9, 3, 3, true);

    /// <summary>DRAFT: SLH-DSA-SHA2-256-24 of draft SP 800-230; see <see cref="DraftSha2_128_24"/>.</summary>
    public static readonly SlhDsaParameters DraftSha2_256_24 = new("SLH-DSA-SHA2-256-24", SlhDsaHashFamily.Sha2, 32, 21, 1, 25, 12, 2, 5, true);

    /// <summary>DRAFT: SLH-DSA-SHAKE-256-24 of draft SP 800-230; see <see cref="DraftSha2_128_24"/>.</summary>
    public static readonly SlhDsaParameters DraftShake256_24 = new("SLH-DSA-SHAKE-256-24", SlhDsaHashFamily.Shake, 32, 21, 1, 25, 12, 2, 5, true);

    /// <summary>The twelve parameter sets approved by FIPS 205, in the order of its Table 2.</summary>
    public static IReadOnlyList<SlhDsaParameters> Approved { get; } =
    [
        Sha2_128s, Shake128s, Sha2_128f, Shake128f, Sha2_192s, Shake192s,
        Sha2_192f, Shake192f, Sha2_256s, Shake256s, Sha2_256f, Shake256f,
    ];

    /// <summary>The six limited-signature sets of the initial public draft of SP 800-230 (not approved).</summary>
    public static IReadOnlyList<SlhDsaParameters> Draft { get; } =
    [
        DraftSha2_128_24, DraftShake128_24, DraftSha2_192_24, DraftShake192_24, DraftSha2_256_24, DraftShake256_24,
    ];

    /// <summary>The parameter set of the given name (as in FIPS 205, e.g. "SLH-DSA-SHAKE-128f"), or null.</summary>
    public static SlhDsaParameters? FromName(string name)
    {
        foreach (SlhDsaParameters p in Approved) if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
        foreach (SlhDsaParameters p in Draft) if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
        return null;
    }

    /// <summary>Makes a parameter set from the values of FIPS 205 Table 2; m and the lengths are derived.</summary>
    internal SlhDsaParameters(string name, SlhDsaHashFamily family, int n, int h, int d, int a, int k, int lgW, int category, bool draft)
    {
        if (n is not (16 or 24 or 32) || 8 * n % lgW != 0 || h % d != 0 || lgW is < 1 or > 4 || a is < 1 or > 30 || h / d > 30 || h - h / d > 64)
            throw new ArgumentException("Unsupported parameter values.");
        Name = name;
        HashFamily = family;
        N = n;
        H = h;
        D = d;
        HPrime = h / d;
        A = a;
        K = k;
        LgW = lgW;
        SecurityCategory = category;
        IsDraft = draft;
        W = 1 << lgW;
        Len1 = (8 * n + lgW - 1) / lgW;
        int len2 = 1, capacity = W;
        for (int max = Len1 * (W - 1); capacity <= max; capacity *= W) len2++;
        Len2 = len2;
        Len = Len1 + Len2;
        MdBytes = (k * a + 7) / 8;
        TreeIndexBytes = (h - HPrime + 7) / 8;
        LeafIndexBytes = (HPrime + 7) / 8;
        M = MdBytes + TreeIndexBytes + LeafIndexBytes;
        SignatureSize = (1 + k * (1 + a) + h + d * Len) * n;
    }

    /// <summary>The name, e.g. "SLH-DSA-SHA2-128s".</summary>
    public string Name { get; }

    /// <summary>The hash functions.</summary>
    public SlhDsaHashFamily HashFamily { get; }

    /// <summary>The security parameter n: the length in bytes of seeds and hash values.</summary>
    public int N { get; }

    /// <summary>The total height h of the hypertree.</summary>
    public int H { get; }

    /// <summary>The number d of layers of the hypertree.</summary>
    public int D { get; }

    /// <summary>The height h' = h / d of one XMSS tree.</summary>
    public int HPrime { get; }

    /// <summary>The height a of a FORS tree.</summary>
    public int A { get; }

    /// <summary>The number k of FORS trees.</summary>
    public int K { get; }

    /// <summary>The number of bits lg_w of a WOTS+ digit.</summary>
    public int LgW { get; }

    /// <summary>The Winternitz parameter w = 2^lg_w.</summary>
    public int W { get; }

    /// <summary>The length m in bytes of the message digest.</summary>
    public int M { get; }

    /// <summary>The number len1 of WOTS+ chains for the message.</summary>
    public int Len1 { get; }

    /// <summary>The number len2 of WOTS+ chains for the checksum.</summary>
    public int Len2 { get; }

    /// <summary>The number len of WOTS+ chains.</summary>
    public int Len { get; }

    /// <summary>The claimed security category: 1, 3 or 5.</summary>
    public int SecurityCategory { get; }

    /// <summary>True for the sets of the draft SP 800-230: not approved, and not checked against other code.</summary>
    public bool IsDraft { get; }

    /// <summary>The length in bytes of a public key: PK.seed and PK.root.</summary>
    public int PublicKeySize => 2 * N;

    /// <summary>The length in bytes of a private key: SK.seed, SK.prf, PK.seed and PK.root.</summary>
    public int PrivateKeySize => 4 * N;

    /// <summary>The length in bytes of a signature.</summary>
    public int SignatureSize { get; }

    internal int MdBytes { get; }

    internal int TreeIndexBytes { get; }

    internal int LeafIndexBytes { get; }

    /// <summary>True when H, T_l, H_msg and PRF_msg use SHA-512 (SHA2 sets of categories 3 and 5).</summary>
    internal bool UsesSha512 => HashFamily == SlhDsaHashFamily.Sha2 && N > 16;

    /// <inheritdoc/>
    public override string ToString() => Name;
}
