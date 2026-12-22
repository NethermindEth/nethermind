// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;

namespace Nethermind.PQ.Primitives;

/// <summary>
/// The Lamport one-time signature on a 256-bit digest of the message.
/// </summary>
/// <remarks>
/// For every bit i of the digest the secret key holds two values <c>sk[i][0], sk[i][1]</c>, each
/// <c>PRF(seed, T(SkLamport, chain i, position b))</c>. The public values are <c>pub[i][b] = Th(P, T(LamportPublic, chain i, position b), sk[i][b])</c>
/// and the public key is the root of the binary tree of hashes over the 512 values in the order
/// <c>pub[0][0], pub[0][1], pub[1][0], ...</c> (<see cref="PrimitivesHash.Reduce"/>, kind LamportNode). A signature for digest bit
/// d_i reveals <c>sk[i][d_i]</c> and, because the public key is only one hash, also the public value <c>pub[i][1 - d_i]</c> of the
/// other side: 256 pairs of (secret, public value), 512 n bytes. The digest is the 32-byte <see cref="PrimitivesHash.MessageDigest"/>
/// without randomizer, bit 0 being the top bit of byte 0. A key signs one message.
/// </remarks>
public static class Lamport
{
    private const int Bits = 256;
    internal static readonly OneTimeKind Kind = new LamportKind();

    /// <summary>The length of a signature in bytes: 512 n.</summary>
    public static int SignatureLength(PrimitivesContext context) => 2 * Bits * context.N;

    /// <summary>Derives the public key (n bytes) from the 32-byte seed.</summary>
    public static void GenerateKey(PrimitivesContext context, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address = default) =>
        Kind.GenerateKey(context, seed, publicKey, address);

    /// <summary>Signs a message; the signature buffer must have <see cref="SignatureLength"/> bytes. Use a key once.</summary>
    public static void Sign(PrimitivesContext context, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address = default) =>
        Kind.Sign(context, seed, message, signature, address, out _);

    /// <summary>Checks a signature against a public key.</summary>
    public static bool Verify(PrimitivesContext context, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address = default) =>
        Kind.Verify(context, publicKey, message, signature, address);

    private sealed class LamportKind : OneTimeKind
    {
        internal override int SignatureLength(PrimitivesContext context) => Lamport.SignatureLength(context);

        internal override int KeyBatch => 1;

        private static void Tweaks(byte kind, uint tree, uint key, Span<ulong> t0, Span<ulong> t1)
        {
            for (int i = 0; i < Bits; i++)
                for (int b = 0; b < 2; b++)
                {
                    t0[2 * i + b] = Tweak.T0(kind, 0, (ushort)i, tree);
                    t1[2 * i + b] = Tweak.T1(key, (uint)b);
                }
        }

        internal override void PublicKeys(PrimitivesContext context, ReadOnlySpan<ulong> seed, uint tree, uint firstKey, int count, Span<ulong> publicKeys)
        {
            int n = context.NLanes;
            ulong[] leaves = Pool.Ulongs(2 * Bits * n);
            try
            {
                Span<ulong> t0 = stackalloc ulong[2 * Bits], t1 = stackalloc ulong[2 * Bits];
                for (int c = 0; c < count; c++)
                {
                    uint key = firstKey + (uint)c;
                    Tweaks(Tweak.SkLamport, tree, key, t0, t1);
                    PrimitivesHash.HashMany(seed, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref leaves[0], n, n, 2 * Bits);
                    Tweaks(Tweak.LamportPublic, tree, key, t0, t1);
                    PrimitivesHash.HashMany(context.Prefix, t0, t1, ref leaves[0], n, n, ref leaves[0], n, n, 2 * Bits);
                    PrimitivesHash.Reduce(context, Tweak.LamportNode, tree, key, 0, leaves, 2 * Bits);
                    leaves.AsSpan(0, n).CopyTo(publicKeys[(c * n)..]);
                }
            }
            finally { Pool.Return(leaves, secret: true); }
        }

        internal override void Sign(PrimitivesContext context, ReadOnlySpan<ulong> seed, ReadOnlySpan<byte> message, KeyAddress address, Span<byte> signature, out int attempts)
        {
            attempts = 1;
            int n = context.NLanes, nBytes = context.N;
            Span<byte> digest = stackalloc byte[32];
            PrimitivesHash.MessageDigest(context, address, default, message, digest);
            ulong[] secrets = Pool.Ulongs(2 * Bits * n), others = Pool.Ulongs(Bits * n);
            try
            {
                Span<ulong> t0 = stackalloc ulong[2 * Bits], t1 = stackalloc ulong[2 * Bits];
                Tweaks(Tweak.SkLamport, address.Tree, address.Index, t0, t1);
                PrimitivesHash.HashMany(seed, t0, t1, ref Unsafe.NullRef<ulong>(), 0, 0, ref secrets[0], n, n, 2 * Bits);
                for (int i = 0; i < Bits; i++)
                {
                    int bit = PrimitivesHash.ReadBits(digest, i, 1);
                    Lanes.Store(secrets.AsSpan((2 * i + bit) * n, n), signature.Slice(2 * i * nBytes, nBytes));
                    secrets.AsSpan((2 * i + 1 - bit) * n, n).CopyTo(others.AsSpan(i * n));
                    t0[i] = Tweak.T0(Tweak.LamportPublic, 0, (ushort)i, address.Tree);
                    t1[i] = Tweak.T1(address.Index, (uint)(1 - bit));
                }
                PrimitivesHash.HashMany(context.Prefix, t0, t1, ref others[0], n, n, ref others[0], n, n, Bits);
                for (int i = 0; i < Bits; i++) Lanes.Store(others.AsSpan(i * n, n), signature.Slice((2 * i + 1) * nBytes, nBytes));
            }
            finally
            {
                Pool.Return(secrets, secret: true);
                Pool.Return(others, secret: true);
            }
        }

        internal override bool Recover(PrimitivesContext context, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address, Span<ulong> publicKey)
        {
            if (signature.Length != SignatureLength(context)) return false;
            int n = context.NLanes, nBytes = context.N;
            Span<byte> digest = stackalloc byte[32];
            PrimitivesHash.MessageDigest(context, address, default, message, digest);
            ulong[] revealed = Pool.Ulongs(Bits * n), leaves = Pool.Ulongs(2 * Bits * n);
            try
            {
                Span<ulong> t0 = stackalloc ulong[Bits], t1 = stackalloc ulong[Bits];
                for (int i = 0; i < Bits; i++)
                {
                    int bit = PrimitivesHash.ReadBits(digest, i, 1);
                    Lanes.Load(signature.Slice(2 * i * nBytes, nBytes), revealed.AsSpan(i * n, n));
                    Lanes.Load(signature.Slice((2 * i + 1) * nBytes, nBytes), leaves.AsSpan((2 * i + 1 - bit) * n, n));
                    t0[i] = Tweak.T0(Tweak.LamportPublic, 0, (ushort)i, address.Tree);
                    t1[i] = Tweak.T1(address.Index, (uint)bit);
                }
                PrimitivesHash.HashMany(context.Prefix, t0, t1, ref revealed[0], n, n, ref revealed[0], n, n, Bits);
                for (int i = 0; i < Bits; i++)
                    revealed.AsSpan(i * n, n).CopyTo(leaves.AsSpan((2 * i + PrimitivesHash.ReadBits(digest, i, 1)) * n));
                PrimitivesHash.Reduce(context, Tweak.LamportNode, address.Tree, address.Index, 0, leaves, 2 * Bits);
                leaves.AsSpan(0, n).CopyTo(publicKey);
                return true;
            }
            finally
            {
                Pool.Return(revealed);
                Pool.Return(leaves);
            }
        }
    }
}
