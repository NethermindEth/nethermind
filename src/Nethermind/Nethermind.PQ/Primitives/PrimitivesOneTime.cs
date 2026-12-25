// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Security.Cryptography;

namespace Nethermind.PQ.Primitives;

/// <summary>One kind of one-time signature as the Merkle scheme and the public classes see it.</summary>
internal abstract class OneTimeKind
{
    /// <summary>The length of a signature in bytes.</summary>
    internal abstract int SignatureLength(PrimitivesContext context);

    /// <summary>How many public keys <see cref="PublicKeys"/> should be asked for at once.</summary>
    internal abstract int KeyBatch { get; }

    /// <summary>Computes the public keys of <paramref name="count"/> keys with consecutive indices (n lanes each).</summary>
    internal abstract void PublicKeys(PrimitivesContext context, ReadOnlySpan<ulong> seed, uint tree, uint firstKey, int count, Span<ulong> publicKeys);

    /// <summary>Signs; <paramref name="attempts"/> is the number of randomizers tried (1 for schemes without retries).</summary>
    internal abstract void Sign(PrimitivesContext context, ReadOnlySpan<ulong> seed, ReadOnlySpan<byte> message, KeyAddress address, Span<byte> signature, out int attempts);

    /// <summary>Computes the public key that a signature leads to; false when the signature is malformed or its encoding is rejected.</summary>
    internal abstract bool Recover(PrimitivesContext context, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address, Span<ulong> publicKey);

    internal void GenerateKey(PrimitivesContext context, ReadOnlySpan<byte> seed, Span<byte> publicKey, KeyAddress address)
    {
        if (publicKey.Length != context.N) throw new ArgumentException("The public key buffer must have n bytes.", nameof(publicKey));
        Span<ulong> seedLanes = stackalloc ulong[4], pk = stackalloc ulong[4];
        try
        {
            Lanes.LoadSeed(seed, seedLanes);
            PublicKeys(context, seedLanes, address.Tree, address.Index, 1, pk[..context.NLanes]);
            Lanes.Store(pk[..context.NLanes], publicKey);
        }
        finally { CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(seedLanes)); }
    }

    internal void Sign(PrimitivesContext context, ReadOnlySpan<byte> seed, ReadOnlySpan<byte> message, Span<byte> signature, KeyAddress address, out int attempts)
    {
        if (signature.Length != SignatureLength(context)) throw new ArgumentException("The signature buffer has the wrong length.", nameof(signature));
        Span<ulong> seedLanes = stackalloc ulong[4];
        try
        {
            Lanes.LoadSeed(seed, seedLanes);
            Sign(context, seedLanes, message, address, signature, out attempts);
        }
        finally { CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(seedLanes)); }
    }

    internal bool Verify(PrimitivesContext context, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, KeyAddress address)
    {
        if (publicKey.Length != context.N || signature.Length != SignatureLength(context)) return false;
        Span<ulong> pk = stackalloc ulong[4];
        Span<byte> recovered = stackalloc byte[32];
        if (!Recover(context, message, signature, address, pk[..context.NLanes])) return false;
        Lanes.Store(pk[..context.NLanes], recovered[..context.N]);
        return CryptographicOperations.FixedTimeEquals(recovered[..context.N], publicKey);
    }
}

/// <summary>Buffers from the shared pool that are wiped when they go back.</summary>
internal static class Pool
{
    internal static ulong[] Ulongs(int length) => System.Buffers.ArrayPool<ulong>.Shared.Rent(length);

    internal static int[] Ints(int length) => System.Buffers.ArrayPool<int>.Shared.Rent(length);

    internal static void Return(ulong[] array, bool secret = false) => System.Buffers.ArrayPool<ulong>.Shared.Return(array, secret);

    internal static void Return(int[] array) => System.Buffers.ArrayPool<int>.Shared.Return(array);
}
