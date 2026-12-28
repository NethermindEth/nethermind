// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Nethermind.PQ.Xmss;

internal static class XmssVerification
{
    /// <summary>RFC 8391 algorithms 14 and 17 (XMSS is the case of one layer).</summary>
    internal static bool Verify(XmssShape shape, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != XmssLayout.PublicKeyLength || BinaryPrimitives.ReadUInt32BigEndian(publicKey) != shape.Oid) return false;
        if (signature.Length != shape.SignatureLength) return false;
        ReadOnlySpan<byte> root = publicKey.Slice(4, XmssLayout.N), publicSeed = publicKey.Slice(4 + XmssLayout.N, XmssLayout.N);
        int idxLength = shape.IndexLength, hl = shape.TreeHeight;
        ulong index = 0;
        for (int i = 0; i < idxLength; i++) index = index << 8 | signature[i];
        if (index >= shape.SignatureCount) return false;
        XmssHasher hasher = new(publicSeed);
        Span<byte> node = stackalloc byte[XmssLayout.N];
        XmssHasher.MessageHash(signature.Slice(idxLength, XmssLayout.N), root, index, message, node);
        int offset = idxLength + XmssLayout.N;
        int layerLength = XmssLayout.WotsSignatureLength + hl * XmssLayout.N;
        Span<uint> words = stackalloc uint[8];
        for (int layer = 0; layer < shape.Layers; layer++)
        {
            uint leaf = (uint)((index >> (layer * hl)) & ((1UL << hl) - 1));
            ulong tree = index >> ((layer + 1) * hl);
            ReadOnlySpan<byte> element = signature.Slice(offset + layer * layerLength, layerLength);
            XmssEngine.RootFromSignature(hasher, (uint)layer, tree, leaf, node, element[..XmssLayout.WotsSignatureLength], hl, element[XmssLayout.WotsSignatureLength..], words);
            XmssHasher.ToBytes(words, node);
        }
        return CryptographicOperations.FixedTimeEquals(node, root);
    }
}

/// <summary>Verification of XMSS signatures (RFC 8391 section 4.1.6).</summary>
public static class XmssVerifier
{
    /// <summary>
    /// Verifies a signature of XMSS-SHA2_10_256, _16_256 or _20_256. Returns false for any wrong or malformed input:
    /// unknown OID, wrong lengths, a changed message or signature, another key. The chains of a signature share the
    /// sixteen hash lanes.
    /// </summary>
    /// <param name="publicKey">OID, root and PUB_SEED (68 bytes).</param>
    /// <param name="message">The signed message.</param>
    /// <param name="signature">Index, randomness, WOTS+ signature and authentication path.</param>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        publicKey.Length == XmssLayout.PublicKeyLength &&
        XmssParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(publicKey), out XmssParameters? parameters) &&
        XmssVerification.Verify(parameters.Shape, publicKey, message, signature);
}

/// <summary>Verification of XMSS^MT signatures (RFC 8391 section 4.2.6).</summary>
public static class XmssMtVerifier
{
    /// <summary>
    /// Verifies a signature of one of the XMSSMT-SHA2_h/d_256 sets. Returns false for any wrong or malformed input.
    /// </summary>
    /// <param name="publicKey">OID, root and PUB_SEED (68 bytes).</param>
    /// <param name="message">The signed message.</param>
    /// <param name="signature">Index, randomness, and per layer a WOTS+ signature and an authentication path.</param>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature) =>
        publicKey.Length == XmssLayout.PublicKeyLength &&
        XmssMtParameters.TryGet(BinaryPrimitives.ReadUInt32BigEndian(publicKey), out XmssMtParameters? parameters) &&
        XmssVerification.Verify(parameters.Shape, publicKey, message, signature);
}
