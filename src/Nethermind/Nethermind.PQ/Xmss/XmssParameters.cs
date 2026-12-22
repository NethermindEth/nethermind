// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;

namespace Nethermind.PQ.Xmss;

/// <summary>The sizes that all XMSS and XMSS^MT parameter sets of this library share: SHA-256, n = 32, w = 16.</summary>
public static class XmssLayout
{
    /// <summary>The hash output length n in bytes.</summary>
    public const int N = 32;

    /// <summary>The number of WOTS+ chains: len1 = 64 message digits and len2 = 3 checksum digits.</summary>
    public const int WotsLength = 67;

    /// <summary>The length of a WOTS+ signature in bytes.</summary>
    public const int WotsSignatureLength = WotsLength * N;

    /// <summary>The length of a public key: the 4-byte OID, the root and the public seed.</summary>
    public const int PublicKeyLength = 4 + 2 * N;

    /// <summary>The Winternitz parameter w.</summary>
    public const int W = 16;
}

/// <summary>
/// An XMSS parameter set of RFC 8391 (XMSS-SHA2_h_256): one Merkle tree of height 10, 16 or 20 over WOTS+ with
/// SHA-256, n = 32, w = 16. The key derivation, the serialisations and the OIDs are those of the reference
/// implementation and RFC 8391.
/// </summary>
public sealed class XmssParameters
{
    private static readonly List<XmssParameters> All = [];

    /// <summary>XMSS-SHA2_10_256 (OID 1): 1024 signatures.</summary>
    public static readonly XmssParameters Sha2_10_256 = new(1, "XMSS-SHA2_10_256", 10);
    /// <summary>XMSS-SHA2_16_256 (OID 2): 65536 signatures.</summary>
    public static readonly XmssParameters Sha2_16_256 = new(2, "XMSS-SHA2_16_256", 16);
    /// <summary>XMSS-SHA2_20_256 (OID 3): 1048576 signatures.</summary>
    public static readonly XmssParameters Sha2_20_256 = new(3, "XMSS-SHA2_20_256", 20);

    private XmssParameters(uint oid, string name, int height)
    {
        Oid = oid; Name = name; Height = height;
        All.Add(this);
    }

    /// <summary>The OID that the public key and the private key state carry.</summary>
    public uint Oid { get; }

    /// <summary>The name in the RFC.</summary>
    public string Name { get; }

    /// <summary>The tree height h; the key makes 2^h signatures.</summary>
    public int Height { get; }

    /// <summary>The length of a signature: index (4), randomness, WOTS+ signature, authentication path.</summary>
    public int SignatureLength => 4 + XmssLayout.N + XmssLayout.WotsSignatureLength + Height * XmssLayout.N;

    /// <summary>The length of a public key: OID, root, public seed.</summary>
    public int PublicKeyLength => XmssLayout.PublicKeyLength;

    /// <summary>Finds the parameter set with the given OID.</summary>
    public static bool TryGet(uint oid, [NotNullWhen(true)] out XmssParameters? parameters)
    {
        parameters = oid >= 1 && oid <= All.Count ? All[(int)oid - 1] : null;
        return parameters is not null;
    }

    internal XmssShape Shape => new(Oid, Height, 1);

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>
/// An XMSS^MT parameter set of RFC 8391 (XMSSMT-SHA2_h/d_256): d layers of trees of height h/d.
/// </summary>
public sealed class XmssMtParameters
{
    private static readonly List<XmssMtParameters> All = [];

    /// <summary>XMSSMT-SHA2_20/2_256 (OID 1).</summary>
    public static readonly XmssMtParameters Sha2_20_2_256 = new(1, "XMSSMT-SHA2_20/2_256", 20, 2);
    /// <summary>XMSSMT-SHA2_20/4_256 (OID 2).</summary>
    public static readonly XmssMtParameters Sha2_20_4_256 = new(2, "XMSSMT-SHA2_20/4_256", 20, 4);
    /// <summary>XMSSMT-SHA2_40/2_256 (OID 3).</summary>
    public static readonly XmssMtParameters Sha2_40_2_256 = new(3, "XMSSMT-SHA2_40/2_256", 40, 2);
    /// <summary>XMSSMT-SHA2_40/4_256 (OID 4).</summary>
    public static readonly XmssMtParameters Sha2_40_4_256 = new(4, "XMSSMT-SHA2_40/4_256", 40, 4);
    /// <summary>XMSSMT-SHA2_40/8_256 (OID 5).</summary>
    public static readonly XmssMtParameters Sha2_40_8_256 = new(5, "XMSSMT-SHA2_40/8_256", 40, 8);
    /// <summary>XMSSMT-SHA2_60/3_256 (OID 6).</summary>
    public static readonly XmssMtParameters Sha2_60_3_256 = new(6, "XMSSMT-SHA2_60/3_256", 60, 3);
    /// <summary>XMSSMT-SHA2_60/6_256 (OID 7).</summary>
    public static readonly XmssMtParameters Sha2_60_6_256 = new(7, "XMSSMT-SHA2_60/6_256", 60, 6);
    /// <summary>XMSSMT-SHA2_60/12_256 (OID 8).</summary>
    public static readonly XmssMtParameters Sha2_60_12_256 = new(8, "XMSSMT-SHA2_60/12_256", 60, 12);

    private XmssMtParameters(uint oid, string name, int height, int layers)
    {
        Oid = oid; Name = name; Height = height; Layers = layers;
        All.Add(this);
    }

    /// <summary>The OID that the public key and the private key state carry.</summary>
    public uint Oid { get; }

    /// <summary>The name in the RFC.</summary>
    public string Name { get; }

    /// <summary>The total height h; the key makes 2^h signatures.</summary>
    public int Height { get; }

    /// <summary>The number of layers d.</summary>
    public int Layers { get; }

    /// <summary>The height of each tree, h / d.</summary>
    public int TreeHeight => Height / Layers;

    /// <summary>The length of the index in a signature, ceil(h / 8) bytes.</summary>
    public int IndexLength => (Height + 7) / 8;

    /// <summary>The length of a signature: index, randomness, and per layer a WOTS+ signature and an authentication path.</summary>
    public int SignatureLength => IndexLength + XmssLayout.N + Layers * (XmssLayout.WotsSignatureLength + TreeHeight * XmssLayout.N);

    /// <summary>The length of a public key: OID, root, public seed.</summary>
    public int PublicKeyLength => XmssLayout.PublicKeyLength;

    /// <summary>Finds the parameter set with the given OID.</summary>
    public static bool TryGet(uint oid, [NotNullWhen(true)] out XmssMtParameters? parameters)
    {
        parameters = oid >= 1 && oid <= All.Count ? All[(int)oid - 1] : null;
        return parameters is not null;
    }

    internal XmssShape Shape => new(Oid, Height, Layers);

    /// <inheritdoc/>
    public override string ToString() => Name;
}

/// <summary>The geometry of a key: total height, layers; the OID is kept for the serialisations (0 for test shapes).</summary>
internal readonly record struct XmssShape(uint Oid, int Height, int Layers)
{
    internal int TreeHeight => Height / Layers;
    internal bool IsMultiTree => Layers > 1;
    /// <summary>XMSS has a fixed 4-byte index, XMSS^MT ceil(h / 8) bytes.</summary>
    internal int IndexLength => Layers == 1 ? 4 : (Height + 7) / 8;
    /// <summary>The index field of the private key state: the signature index length, one byte more if h fills it (so that 2^h, the exhausted key, fits).</summary>
    internal int StateIndexLength => IndexLength + (Height >= 8 * IndexLength ? 1 : 0);
    internal int SignatureLength => IndexLength + XmssLayout.N + Layers * (XmssLayout.WotsSignatureLength + TreeHeight * XmssLayout.N);
    internal ulong SignatureCount => 1UL << Height;
}
