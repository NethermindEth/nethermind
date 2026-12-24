// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Nethermind.PQ.Hashing;

namespace Nethermind.PQ.MlDsa;

/// <summary>Pure ML-DSA-44 signature verification (FIPS 204, Algorithms 3 and 8).</summary>
public static class MlDsa44
{
    /// <summary>Size in bytes of the encoded public key, rho followed by t1.</summary>
    public const int PublicKeySize = 1312;
    /// <summary>Size in bytes of the encoded signature, challenge seed followed by z and the hint.</summary>
    public const int SignatureSize = 2420;

    private const int N = 256;
    private const int Q = 8380417;
    private const int Dimension = 4;
    private const int Gamma1 = 1 << 17;
    private const int Gamma2 = (Q - 1) / 88;
    private const int Tau = 39;
    private const int Beta = 2 * Tau;
    private const int Omega = 80;
    private const int ZBytes = N * 18 / 8;
    private const int T1Bytes = N * 10 / 8;
    private static readonly int[] Roots = CreateRoots();

    /// <summary>Checks an encoded signature over the message with the given context (empty by default in Ethereum).</summary>
    /// <returns>False for malformed keys or signatures, contexts over 255 bytes and signatures that do not verify.</returns>
    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != PublicKeySize || signature.Length != SignatureSize || context.Length > 255) return false;
        ReadOnlySpan<byte> hint = signature[^(Omega + Dimension)..];
        if (!ValidHint(hint)) return false;

        Span<int> z = stackalloc int[Dimension * N];
        for (int i = 0; i < Dimension; i++)
        {
            Span<int> polynomial = z.Slice(i * N, N);
            if (!DecodeZ(signature.Slice(32 + i * ZBytes, ZBytes), polynomial)) return false;
            Transform(polynomial);
        }

        Span<byte> digest = stackalloc byte[64];
        Keccak.Shake256(publicKey, digest);
        KeccakSponge mu = new(Keccak.Rate256, Keccak.ShakeSuffix);
        mu.Absorb(digest);
        mu.Absorb([0, (byte)context.Length]);
        mu.Absorb(context);
        mu.Absorb(message);
        mu.Squeeze(digest);

        Span<int> challenge = stackalloc int[N];
        SampleInBall(signature[..32], challenge);
        Transform(challenge);

        KeccakSponge commitment = new(Keccak.Rate256, Keccak.ShakeSuffix);
        commitment.Absorb(digest);
        Span<int> t1 = stackalloc int[N];
        Span<int> rows = stackalloc int[2 * N];
        Span<byte> packed = stackalloc byte[N * 6 / 8];
        int start = 0;
        for (int pair = 0; pair < Dimension; pair += 2)
        {
            // Recover two rows of A*z - c*t1*2^d together. Each pair uses eight SHAKE128 streams.
            rows.Clear();
            AddProducts(publicKey[..32], pair, z, rows);
            for (int i = pair; i < pair + 2; i++)
            {
                Span<int> row = rows.Slice((i - pair) * N, N);
                DecodeT1(publicKey.Slice(32 + i * T1Bytes, T1Bytes), t1);
                Transform(t1);
                for (int j = 0; j < N; j++) row[j] -= Multiply(challenge[j], t1[j]);
                InverseTransform(row);

                int end = hint[Omega + i];
                EncodeHighBits(row, hint[start..end], packed);
                commitment.Absorb(packed);
                start = end;
            }
        }
        commitment.Squeeze(digest[..32]);
        return digest[..32].SequenceEqual(signature[..32]);
    }

    private static bool ValidHint(ReadOnlySpan<byte> hint)
    {
        int start = 0;
        foreach (byte end in hint[Omega..])
        {
            if (end < start || end > Omega) return false;
            for (int j = start + 1; j < end; j++)
                if (hint[j] <= hint[j - 1]) return false;
            start = end;
        }
        return !hint[start..Omega].ContainsAnyExcept((byte)0);
    }

    private static bool DecodeZ(ReadOnlySpan<byte> source, Span<int> z)
    {
        for (int i = 0; i < N; i += 4, source = source[9..])
        {
            ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(source);
            z[i] = Gamma1 - (int)(bits & 0x3ffff);
            z[i + 1] = Gamma1 - (int)((bits >> 18) & 0x3ffff);
            z[i + 2] = Gamma1 - (int)((bits >> 36) & 0x3ffff);
            z[i + 3] = Gamma1 - (int)((bits >> 54) | ((ulong)source[8] << 10));
        }
        return !z.ContainsAnyExceptInRange(-Gamma1 + Beta + 1, Gamma1 - Beta - 1);
    }

    private static void DecodeT1(ReadOnlySpan<byte> source, Span<int> t1)
    {
        for (int i = 0; i < N; i += 4, source = source[5..])
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(source);
            t1[i] = (int)(bits & 1023) << 13;
            t1[i + 1] = (int)((bits >> 10) & 1023) << 13;
            t1[i + 2] = (int)((bits >> 20) & 1023) << 13;
            t1[i + 3] = (int)((bits >> 30) | ((uint)source[4] << 2)) << 13;
        }
    }

    private static void SampleInBall(ReadOnlySpan<byte> seed, Span<int> c)
    {
        c.Clear();
        KeccakSponge stream = new(Keccak.Rate256, Keccak.ShakeSuffix);
        stream.Absorb(seed);
        Span<byte> block = stackalloc byte[Keccak.Rate256];
        stream.Squeeze(block);
        ulong signs = BinaryPrimitives.ReadUInt64LittleEndian(block);
        int next = 8;
        for (int i = N - Tau; i < N; i++)
        {
            int j;
            do
            {
                if (next == block.Length)
                {
                    stream.Squeeze(block);
                    next = 0;
                }
                j = block[next++];
            } while (j > i);
            c[i] = c[j];
            c[j] = 1 - 2 * (int)(signs & 1);
            signs >>= 1;
        }
    }

    // ExpandA samples directly in the transform domain from SHAKE128(rho || column || row).
    private static void AddProducts(ReadOnlySpan<byte> seed, int firstRow, ReadOnlySpan<int> z, Span<int> rows)
    {
        const int width = KeccakF1600.Width;
        const int lanes = Keccak.Rate128 / 8;
        Span<ulong> state = stackalloc ulong[width * KeccakF1600.Lanes];
        state.Clear();
        for (int i = 0; i < 4; i++)
            state.Slice(i * width, width).Fill(BinaryPrimitives.ReadUInt64LittleEndian(seed[(8 * i)..]));
        for (int i = 0; i < width; i++)
            state[4 * width + i] = (uint)((i % Dimension) | ((firstRow + i / Dimension) << 8) | Keccak.ShakeSuffix << 16);
        state.Slice((lanes - 1) * width, width).Fill(1UL << 63);

        Span<int> offsets = stackalloc int[width];
        offsets.Clear();
        Span<byte> block = stackalloc byte[Keccak.Rate128];
        int remaining = width;
        while (remaining != 0)
        {
            KeccakF1600.PermuteX8(ref state[0]);
            for (int i = 0; i < width; i++)
            {
                int k = offsets[i];
                if (k == N) continue;
                for (int j = 0; j < lanes; j++)
                    BinaryPrimitives.WriteUInt64LittleEndian(block[(8 * j)..], state[width * j + i]);
                Span<int> row = rows.Slice(i / Dimension * N, N);
                ReadOnlySpan<int> column = z.Slice(i % Dimension * N, N);
                for (int b = 0; b < block.Length; b += 3)
                {
                    int a = block[b] | block[b + 1] << 8 | (block[b + 2] & 127) << 16;
                    if (a >= Q) continue;
                    row[k] += Multiply(a, column[k]);
                    if (++k == N)
                    {
                        remaining--;
                        break;
                    }
                }
                offsets[i] = k;
            }
        }
    }

    private static void EncodeHighBits(ReadOnlySpan<int> row, ReadOnlySpan<byte> indices, Span<byte> packed)
    {
        int next = 0, offset = 0, word = 0;
        for (int j = 0; j < N; j++)
        {
            int r = row[j];
            if (r < 0) r += Q;
            int high = (r + Gamma2 - 1) / (2 * Gamma2);
            int low = r - high * (2 * Gamma2);
            if (high == 44) high = 0;
            if (next < indices.Length && indices[next] == j)
            {
                high = low > 0 ? (high + 1) % 44 : (high + 43) % 44;
                next++;
            }
            word |= high << (6 * (j & 3));
            if ((j & 3) == 3)
            {
                packed[offset++] = (byte)word;
                packed[offset++] = (byte)(word >> 8);
                packed[offset++] = (byte)(word >> 16);
                word = 0;
            }
        }
    }

    // Montgomery product a*b/2^32 modulo q. 58728449 is the inverse of q modulo 2^32.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Multiply(int a, int b)
    {
        long product = (long)a * b;
        int factor = unchecked((int)product * 58728449);
        return (int)((product - (long)factor * Q) >> 32);
    }

    private static int[] CreateRoots()
    {
        int[] roots = new int[N];
        long power = (1L << 32) % Q;
        for (int i = 0; i < N; i++)
        {
            int reversed = 0;
            for (int bit = 0; bit < 8; bit++) reversed = (reversed << 1) | ((i >> bit) & 1);
            roots[reversed] = (int)power;
            power = power * 1753 % Q;
        }
        return roots;
    }

    private static void Transform(Span<int> polynomial)
    {
        int index = 0;
        for (int width = N / 2; width > 0; width >>= 1)
        {
            for (int start = 0; start < N; start += 2 * width)
            {
                int root = Roots[++index];
                for (int j = start; j < start + width; j++)
                {
                    int t = Multiply(root, polynomial[j + width]);
                    polynomial[j + width] = polynomial[j] - t;
                    polynomial[j] += t;
                }
            }
        }
    }

    private static void InverseTransform(Span<int> polynomial)
    {
        // Reduce the pointwise sums first. The eight additions can grow these to 256*(q-1), within Int32.
        for (int i = 0; i < N; i++) polynomial[i] %= Q;
        int index = N;
        for (int width = 1; width < N; width <<= 1)
        {
            for (int start = 0; start < N; start += 2 * width)
            {
                int root = -Roots[--index];
                for (int j = start; j < start + width; j++)
                {
                    int t = polynomial[j];
                    polynomial[j] = t + polynomial[j + width];
                    polynomial[j + width] = Multiply(root, t - polynomial[j + width]);
                }
            }
        }
        // 2^64 / 256 mod q removes the pointwise product's Montgomery factor as well as scaling the inverse.
        for (int i = 0; i < N; i++) polynomial[i] = Multiply(41978, polynomial[i]);
    }
}
