// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using static Nethermind.PQ.Ethereum.LeanSig.LeanSigField;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// The tables of one width of the Poseidon1 permutation, rearranged for speed. The result is bit-identical to the
/// textbook permutation of the specification (add round constants, cube, multiply by the circulant MDS matrix;
/// four full rounds, the partial rounds, four full rounds).
/// </summary>
/// <remarks>
/// <para>
/// Partial rounds use the equivalent form of the Poseidon paper (appendix B): the round constants of the
/// partial rounds are moved forward so that each partial round adds one constant to element 0 only (the rest is
/// added to the first terminal full round), and the products of the MDS matrix are refactored into one dense
/// matrix, applied once at the end of the last initial full round, and one sparse matrix per partial round
/// (first row, first column and the identity), which costs 2t - 1 products instead of t^2.
/// </para>
/// <para>
/// Elements inside the permutation are held as x s mod p with s = 2^48. With Montgomery products (a b / 2^32),
/// cubing x s gives x^3 s 2^32, and the matrix products with plain (not Montgomery) constants followed by one
/// Montgomery reduction bring it back to scale s, because s^2 = 2^96. So the small entries of the width-16 MDS
/// matrix stay small: a row is summed in 64 bits and reduced once. Callers convert with <see cref="ToInternal"/>
/// and <see cref="FromInternal"/>, and can stay in the internal form across many permutations.
/// </para>
/// <para>
/// Matrices with large entries (the width-24 MDS matrix and both merged matrices) are applied with inputs and
/// entries centred into (-p/2, p/2]: a signed product is at most p^2/4 in size, so four of them sum below p 2^31
/// and share one signed Montgomery reduction, half as many reductions as with unsigned pairs.
/// </para>
/// </remarks>
internal sealed class PoseidonTables
{
    public const int HalfFullRounds = 4;

    public readonly int Width;
    public readonly int PartialRounds;

    /// <summary>Round constants of the eight full rounds, internal form; terminal round 0 includes the carry.</summary>
    public readonly uint[] FullConstants;

    /// <summary>The MDS matrix, row-major, plain entries.</summary>
    public readonly ulong[] Mds;

    /// <summary>Whether a whole MDS row can be summed in 64 bits before one reduction.</summary>
    public readonly bool MdsIsSmall;

    /// <summary>The MDS matrix of the last initial full round times the dense factor of the partial rounds.</summary>
    public readonly ulong[] Merged;

    /// <summary>The constants added to element 0 in the partial rounds, internal form.</summary>
    public readonly uint[] PartialConstants;

    /// <summary>Entry (0, 0) of every sparse matrix, plain.</summary>
    public readonly ulong SparseCorner;

    /// <summary>The first rows (without the corner) of the sparse matrices, Montgomery form.</summary>
    public readonly ulong[] SparseRows;

    /// <summary>The first columns (without the corner) of the sparse matrices, plain.</summary>
    public readonly ulong[] SparseColumns;

    /// <summary>s 2^32 mod p: Montgomery-multiplying a canonical value by it gives the internal form.</summary>
    public static readonly uint ToInternalFactor = PowPlain(2, 80);

    /// <summary>2^32 / s mod p: Montgomery-multiplying an internal form by it gives the canonical value.</summary>
    public static readonly uint FromInternalFactor = InversePlain(PowPlain(2, 16));

    private static readonly uint Scale = PowPlain(2, 48);
    private static readonly uint MontyR = PowPlain(2, 32);

    public static readonly PoseidonTables Width16 = new(16, 20, LeanSigPoseidonConstants.RoundConstants16, LeanSigPoseidonConstants.MdsFirstRow16);
    public static readonly PoseidonTables Width24 = new(24, 23, LeanSigPoseidonConstants.RoundConstants24, LeanSigPoseidonConstants.MdsFirstRow24);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint ToInternal(uint canonical) => Mul(canonical, ToInternalFactor);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint FromInternal(uint value) => Mul(value, FromInternalFactor);

    private PoseidonTables(int width, int partialRounds, uint[] roundConstants, uint[] mdsFirstRow)
    {
        int t = width, rp = partialRounds;
        Width = t;
        PartialRounds = rp;
        if (roundConstants.Length != (2 * HalfFullRounds + rp) * t || mdsFirstRow.Length != t) throw new InvalidOperationException();

        // The circulant matrix: row i is the first row rolled right by i, so M[i, j] = r[(j - i) mod t].
        uint[,] m = new uint[t, t];
        for (int i = 0; i < t; i++)
            for (int j = 0; j < t; j++)
                m[i, j] = mdsFirstRow[((j - i) % t + t) % t] % P;
        Mds = new ulong[t * t];
        ulong maxRowSum = 0;
        for (int i = 0; i < t; i++)
        {
            ulong rowSum = 0;
            for (int j = 0; j < t; j++) { Mds[i * t + j] = m[i, j]; rowSum += m[i, j]; }
            maxRowSum = Math.Max(maxRowSum, rowSum);
        }
        MdsIsSmall = maxRowSum < (1UL << 31);

        // Partial-round constants: move all but element 0 forward through the MDS matrix.
        uint[] carry = new uint[t];
        uint[] partial = new uint[rp];
        for (int r = 0; r < rp; r++)
        {
            int offset = (HalfFullRounds + r) * t;
            uint[] v = new uint[t];
            for (int i = 0; i < t; i++) v[i] = (uint)((roundConstants[offset + i] % P + (ulong)carry[i]) % P);
            partial[r] = v[0];
            v[0] = 0;
            carry = MatVec(m, v);
        }
        FullConstants = new uint[2 * HalfFullRounds * t];
        for (int r = 0; r < 2 * HalfFullRounds; r++)
        {
            int source = (r < HalfFullRounds ? r : r + rp) * t;
            for (int i = 0; i < t; i++)
            {
                ulong c = roundConstants[source + i] % P;
                if (r == HalfFullRounds) c = (c + carry[i]) % P;
                FullConstants[r * t + i] = MulPlain((uint)c, Scale);
            }
        }
        PartialConstants = new uint[rp];
        for (int r = 0; r < rp; r++) PartialConstants[r] = MulPlain(partial[r], Scale);

        // Sparse factorisation. With Mh the lower-right block of M, m0 its first row and mc its first column
        // (without the corner): row r of sparse matrix r is m0 Mh^-(rp - r), column r is Mh^(rp - 1 - r) mc,
        // and the dense factor applied before the partial rounds is diag(1, Mh^rp).
        int n = t - 1;
        uint[,] mh = new uint[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                mh[i, j] = m[i + 1, j + 1];
        uint[,] mhInverse = Inverse(mh);
        SparseCorner = m[0, 0];
        SparseRows = new ulong[rp * n];
        SparseColumns = new ulong[rp * n];
        uint[] row = new uint[n], column = new uint[n];
        for (int j = 0; j < n; j++) { row[j] = m[0, j + 1]; column[j] = m[j + 1, 0]; }
        row = VecMat(row, mhInverse);
        for (int r = rp - 1; r >= 0; r--)
        {
            for (int j = 0; j < n; j++)
            {
                SparseRows[r * n + j] = MulPlain(row[j], MontyR);
                SparseColumns[r * n + j] = column[j];
            }
            row = VecMat(row, mhInverse);
            column = MatVec(mh, column);
        }
        uint[,] dense = Identity(n);
        for (int r = 0; r < rp; r++) dense = MatMul(dense, mh);
        Merged = new ulong[t * t];
        for (int j = 0; j < t; j++) Merged[j] = m[0, j];
        for (int i = 1; i < t; i++)
            for (int j = 0; j < t; j++)
            {
                ulong sum = 0;
                for (int k = 0; k < n; k++) sum = (sum + (ulong)dense[i - 1, k] * m[k + 1, j]) % P;
                Merged[i * t + j] = sum;
            }
        MdsColumns = Transpose(Mds, t);
        MdsCentered = Centered(Mds);
        MergedCentered = Centered(Merged);
        MdsCenteredColumns = Centered(MdsColumns);
        MergedCenteredColumns = Centered(Transpose(Merged, t));
    }

    /// <summary>The MDS matrix, row-major, entries centred into (-p/2, p/2].</summary>
    public readonly long[] MdsCentered;

    /// <summary>The merged matrix, row-major, entries centred.</summary>
    public readonly long[] MergedCentered;

    /// <summary>The MDS matrix by columns, entries centred.</summary>
    public readonly long[] MdsCenteredColumns;

    /// <summary>The merged matrix by columns, entries centred.</summary>
    public readonly long[] MergedCenteredColumns;

    private static long[] Centered(ulong[] a) => a.Select(v => v > P / 2 ? (long)v - P : (long)v).ToArray();

    /// <summary>The MDS matrix stored by columns: entry (i, j) at j t + i.</summary>
    public readonly ulong[] MdsColumns;



    private static ulong[] Transpose(ulong[] a, int t)
    {
        ulong[] r = new ulong[t * t];
        for (int i = 0; i < t; i++)
            for (int j = 0; j < t; j++)
                r[j * t + i] = a[i * t + j];
        return r;
    }

    private static uint[] MatVec(uint[,] a, uint[] v)
    {
        int rows = a.GetLength(0), columns = a.GetLength(1);
        uint[] r = new uint[rows];
        for (int i = 0; i < rows; i++)
        {
            ulong sum = 0;
            for (int j = 0; j < columns; j++) sum = (sum + (ulong)a[i, j] * v[j]) % P;
            r[i] = (uint)sum;
        }
        return r;
    }

    private static uint[] VecMat(uint[] v, uint[,] a)
    {
        int rows = a.GetLength(0), columns = a.GetLength(1);
        uint[] r = new uint[columns];
        for (int j = 0; j < columns; j++)
        {
            ulong sum = 0;
            for (int i = 0; i < rows; i++) sum = (sum + (ulong)v[i] * a[i, j]) % P;
            r[j] = (uint)sum;
        }
        return r;
    }

    private static uint[,] MatMul(uint[,] a, uint[,] b)
    {
        int n = a.GetLength(0);
        uint[,] r = new uint[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
            {
                ulong sum = 0;
                for (int k = 0; k < n; k++) sum = (sum + (ulong)a[i, k] * b[k, j]) % P;
                r[i, j] = (uint)sum;
            }
        return r;
    }

    private static uint[,] Identity(int n)
    {
        uint[,] r = new uint[n, n];
        for (int i = 0; i < n; i++) r[i, i] = 1;
        return r;
    }

    private static uint[,] Inverse(uint[,] a)
    {
        int n = a.GetLength(0);
        uint[,] w = (uint[,])a.Clone(), r = Identity(n);
        for (int c = 0; c < n; c++)
        {
            int pivot = c;
            while (w[pivot, c] == 0) pivot++;
            for (int j = 0; j < n; j++)
            {
                (w[c, j], w[pivot, j]) = (w[pivot, j], w[c, j]);
                (r[c, j], r[pivot, j]) = (r[pivot, j], r[c, j]);
            }
            uint inverse = InversePlain(w[c, c]);
            for (int j = 0; j < n; j++) { w[c, j] = MulPlain(w[c, j], inverse); r[c, j] = MulPlain(r[c, j], inverse); }
            for (int i = 0; i < n; i++)
            {
                if (i == c || w[i, c] == 0) continue;
                uint f = w[i, c];
                for (int j = 0; j < n; j++)
                {
                    w[i, j] = (uint)((w[i, j] + (ulong)(P - MulPlain(f, w[c, j]))) % P);
                    r[i, j] = (uint)((r[i, j] + (ulong)(P - MulPlain(f, r[c, j]))) % P);
                }
            }
        }
        return r;
    }
}

/// <summary>The Poseidon1 permutation over KoalaBear, widths 16 and 24, for one state or sixteen at once.</summary>
internal static class LeanSigPoseidon
{
    /// <summary>The number of states that the batched permutations take at once.</summary>
    public const int Batch = 16;

    /// <summary>Permutes one state given as canonical values, in place (slow conversions; for tests).</summary>
    public static void PermuteCanonical(Span<uint> state)
    {
        PoseidonTables tables = state.Length switch
        {
            16 => PoseidonTables.Width16,
            24 => PoseidonTables.Width24,
            _ => throw new ArgumentException("The width must be 16 or 24.", nameof(state)),
        };
        for (int i = 0; i < state.Length; i++) state[i] = PoseidonTables.ToInternal(state[i]);
        Permute<Lanes1, uint, ulong, ulong>(state, tables);
        for (int i = 0; i < state.Length; i++) state[i] = PoseidonTables.FromInternal(state[i]);
    }

    /// <summary>Permutes one width-16 state in internal form.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Permute16(Span<uint> state) => Permute<Lanes1, uint, ulong, ulong>(state[..16], PoseidonTables.Width16);

    /// <summary>Permutes one width-24 state in internal form: vectorised inside the state on AVX-512, else scalar.</summary>
    public static void Permute24(Span<uint> state)
    {
        if (LeanSigPoseidonSingle.IsSupported) LeanSigPoseidonSingle.Permute24(state);
        else Permute24Scalar(state);
    }

    /// <summary>Permutes one width-24 state in internal form with scalar code.</summary>
    public static void Permute24Scalar(Span<uint> state) => Permute<Lanes1, uint, ulong, ulong>(state[..24], PoseidonTables.Width24);

    /// <summary>
    /// Permutes sixteen width-16 states in internal form, kept element by element: element i of state k is at
    /// 16 i + k.
    /// </summary>
    public static void Permute16X16(Span<uint> states) => PermuteX16(states[..(16 * 16)], PoseidonTables.Width16);

    /// <summary>Permutes sixteen width-24 states in internal form, kept element by element (24 i + k... see 16 i + k).</summary>
    public static void Permute24X16(Span<uint> states) => PermuteX16(states[..(24 * 16)], PoseidonTables.Width24);

    /// <summary>The instruction set used by the batched permutations: 2 for AVX-512, 1 for AVX2, 0 for none.</summary>
    public static int Level => Avx512F.IsSupported ? 2 : Avx2.IsSupported ? 1 : 0;

    internal static void PermuteX16(Span<uint> states, PoseidonTables tables, int level = -1)
    {
        if (level < 0) level = Level;
        if (level >= 2 && Avx512F.IsSupported)
            Permute<Lanes16Avx512, Vector512<uint>, Split512, Wide512>(MemoryMarshal.Cast<uint, Vector512<uint>>(states), tables);
        else if (level >= 1 && Avx2.IsSupported)
            Permute<Lanes16Avx2, Pair256, Split256x2, Wide256x2>(MemoryMarshal.Cast<uint, Pair256>(states), tables);
        else
        {
            // Without vectors, one state at a time is faster than sixteen lanes in plain code.
            int t = tables.Width;
            Span<uint> one = stackalloc uint[24];
            for (int k = 0; k < Batch; k++)
            {
                for (int i = 0; i < t; i++) one[i] = states[Batch * i + k];
                Permute<Lanes1, uint, ulong, ulong>(one[..t], tables);
                for (int i = 0; i < t; i++) states[Batch * i + k] = one[i];
            }
        }
    }

    [SkipLocalsInit]
    internal static void Permute<L, V, X, W>(Span<V> s, PoseidonTables tables)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged
    {
        int t = tables.Width;
        Span<X> xs = stackalloc X[24];
        uint[] full = tables.FullConstants;

        for (int r = 0; r < PoseidonTables.HalfFullRounds; r++)
        {
            bool merged = r == PoseidonTables.HalfFullRounds - 1;
            Sbox<L, V, X, W>(s, xs, full, r * t, t, centered: merged || !tables.MdsIsSmall);
            MatMul<L, V, X, W>(xs, s, tables, merged);
        }

        int n = t - 1;
        ulong corner = tables.SparseCorner;
        uint[] partial = tables.PartialConstants;
        ulong[] rows = tables.SparseRows, columns = tables.SparseColumns;
        for (int r = 0; r < tables.PartialRounds; r++)
        {
            V a = L.Add(s[0], L.Broadcast(partial[r]));
            X y0 = L.Split(L.Mul(L.Mul(a, a), a));
            int o = r * n;
            V first = L.Reduce(L.AddWide(L.MulWide(y0, corner), L.MulWide(L.Split(s[1]), rows[o])));
            for (int j = 2; j < t; j += 2)
                first = L.Add(first, L.Reduce(L.AddWide(L.MulWide(L.Split(s[j]), rows[o + j - 1]), L.MulWide(L.Split(s[j + 1]), rows[o + j]))));
            for (int j = 1; j < t; j++)
                s[j] = L.Add(s[j], L.Reduce(L.MulWide(y0, columns[o + j - 1])));
            s[0] = first;
        }

        for (int r = PoseidonTables.HalfFullRounds; r < 2 * PoseidonTables.HalfFullRounds; r++)
        {
            Sbox<L, V, X, W>(s, xs, full, r * t, t, centered: !tables.MdsIsSmall);
            MatMul<L, V, X, W>(xs, s, tables, merged: false);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Sbox<L, V, X, W>(Span<V> s, Span<X> xs, uint[] constants, int offset, int t, bool centered)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged
    {
        for (int i = 0; i < t; i++)
        {
            V a = L.Add(s[i], L.Broadcast(constants[offset + i]));
            V cube = L.Mul(L.Mul(a, a), a);
            xs[i] = centered ? L.SplitCentered(cube) : L.Split(cube);
        }
    }

    /// <summary>
    /// out = M x, with M the MDS matrix or the merged matrix of the last initial round. The scalar path keeps eight
    /// outputs in registers and walks the matrix by columns; the vector paths go row by row, since eight wide vector
    /// accumulators do not stay in registers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MatMul<L, V, X, W>(Span<X> xs, Span<V> output, PoseidonTables tables, bool merged)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged
    {
        int t = tables.Width;
        bool small = tables.MdsIsSmall && !merged;
        if (typeof(V) == typeof(uint))
        {
            if (small) MatMulSmall<L, V, X, W>(xs, output, tables.MdsColumns, t);
            else MatMulLarge<L, V, X, W>(xs, output, merged ? tables.MergedCenteredColumns : tables.MdsCenteredColumns, t);
        }
        else if (small) MatMulSmallRows<L, V, X, W>(xs, output, tables.Mds, t);
        else MatMulLargeRows<L, V, X, W>(xs, output, merged ? tables.MergedCentered : tables.MdsCentered, t);
    }

    /// <summary>out = M x row by row, each row summed in 64 bits before one reduction (matrix stored by rows).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MatMulSmallRows<L, V, X, W>(Span<X> xs, Span<V> output, ulong[] matrix, int t)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged
    {
        for (int i = 0; i < t; i++)
        {
            int o = i * t;
            W acc = L.MulWide(xs[0], matrix[o]);
            for (int j = 1; j < t; j++) acc = L.AddWide(acc, L.MulWide(xs[j], matrix[o + j]));
            output[i] = L.Reduce(acc);
        }
    }

    /// <summary>
    /// out = M x row by row for a matrix with large entries: inputs and entries centred into (-p/2, p/2], so four
    /// signed products sum below p 2^31 and share one reduction (matrix stored by rows, centred).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MatMulLargeRows<L, V, X, W>(Span<X> xs, Span<V> output, long[] matrix, int t)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged
    {
        for (int i = 0; i < t; i++)
        {
            int o = i * t;
            V acc = L.ReduceSigned(Quad<L, V, X, W>(xs, matrix, o, 0));
            for (int j = 4; j < t; j += 4) acc = L.Add(acc, L.ReduceSigned(Quad<L, V, X, W>(xs, matrix, o, j)));
            output[i] = acc;
        }
    }

    /// <summary>The sum of four signed products x[j + k] m[o + j + k], k = 0..3.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static W Quad<L, V, X, W>(Span<X> xs, long[] m, int o, int j)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged =>
        L.AddWide(L.AddWide(L.MulWideSigned(xs[j], m[o + j]), L.MulWideSigned(xs[j + 1], m[o + j + 1])),
                  L.AddWide(L.MulWideSigned(xs[j + 2], m[o + j + 2]), L.MulWideSigned(xs[j + 3], m[o + j + 3])));

    /// <summary>
    /// out = M x for a matrix whose rows can be summed in 64 bits before one reduction. The matrix is stored by
    /// columns (entry (i, j) at j t + i); eight outputs are accumulated at a time, so each input is loaded once
    /// per group and the accumulators stay in registers.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MatMulSmall<L, V, X, W>(Span<X> xs, Span<V> output, ulong[] columns, int t)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged
    {
        ref X x0 = ref MemoryMarshal.GetReference(xs);
        ref V o0 = ref MemoryMarshal.GetReference(output);
        ref ulong c0 = ref MemoryMarshal.GetArrayDataReference(columns);
        for (int group = 0; group < t; group += 8)
        {
            ref ulong c = ref Unsafe.Add(ref c0, group);
            X x = x0;
            W a0 = L.MulWide(x, c), a1 = L.MulWide(x, Unsafe.Add(ref c, 1)), a2 = L.MulWide(x, Unsafe.Add(ref c, 2)), a3 = L.MulWide(x, Unsafe.Add(ref c, 3));
            W a4 = L.MulWide(x, Unsafe.Add(ref c, 4)), a5 = L.MulWide(x, Unsafe.Add(ref c, 5)), a6 = L.MulWide(x, Unsafe.Add(ref c, 6)), a7 = L.MulWide(x, Unsafe.Add(ref c, 7));
            for (int j = 1; j < t; j++)
            {
                x = Unsafe.Add(ref x0, j);
                c = ref Unsafe.Add(ref c, t);
                a0 = L.AddWide(a0, L.MulWide(x, c));
                a1 = L.AddWide(a1, L.MulWide(x, Unsafe.Add(ref c, 1)));
                a2 = L.AddWide(a2, L.MulWide(x, Unsafe.Add(ref c, 2)));
                a3 = L.AddWide(a3, L.MulWide(x, Unsafe.Add(ref c, 3)));
                a4 = L.AddWide(a4, L.MulWide(x, Unsafe.Add(ref c, 4)));
                a5 = L.AddWide(a5, L.MulWide(x, Unsafe.Add(ref c, 5)));
                a6 = L.AddWide(a6, L.MulWide(x, Unsafe.Add(ref c, 6)));
                a7 = L.AddWide(a7, L.MulWide(x, Unsafe.Add(ref c, 7)));
            }
            ref V o = ref Unsafe.Add(ref o0, group);
            o = L.Reduce(a0);
            Unsafe.Add(ref o, 1) = L.Reduce(a1);
            Unsafe.Add(ref o, 2) = L.Reduce(a2);
            Unsafe.Add(ref o, 3) = L.Reduce(a3);
            Unsafe.Add(ref o, 4) = L.Reduce(a4);
            Unsafe.Add(ref o, 5) = L.Reduce(a5);
            Unsafe.Add(ref o, 6) = L.Reduce(a6);
            Unsafe.Add(ref o, 7) = L.Reduce(a7);
        }
    }

    /// <summary>
    /// out = M x for a matrix with large entries (stored by columns, centred): inputs centred, four signed products
    /// per reduction, eight outputs at a time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void MatMulLarge<L, V, X, W>(Span<X> xs, Span<V> output, long[] columns, int t)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged
    {
        ref X x0 = ref MemoryMarshal.GetReference(xs);
        ref V o0 = ref MemoryMarshal.GetReference(output);
        ref long cBase = ref MemoryMarshal.GetArrayDataReference(columns);
        for (int group = 0; group < t; group += 8)
        {
            V a0 = default, a1 = default, a2 = default, a3 = default, a4 = default, a5 = default, a6 = default, a7 = default;
            for (int j = 0; j < t; j += 4)
            {
                X x = Unsafe.Add(ref x0, j), y = Unsafe.Add(ref x0, j + 1), z = Unsafe.Add(ref x0, j + 2), w = Unsafe.Add(ref x0, j + 3);
                ref long c = ref Unsafe.Add(ref cBase, j * t + group);
                a0 = L.Add(a0, Column4<L, V, X, W>(x, y, z, w, ref c, t, 0));
                a1 = L.Add(a1, Column4<L, V, X, W>(x, y, z, w, ref c, t, 1));
                a2 = L.Add(a2, Column4<L, V, X, W>(x, y, z, w, ref c, t, 2));
                a3 = L.Add(a3, Column4<L, V, X, W>(x, y, z, w, ref c, t, 3));
                a4 = L.Add(a4, Column4<L, V, X, W>(x, y, z, w, ref c, t, 4));
                a5 = L.Add(a5, Column4<L, V, X, W>(x, y, z, w, ref c, t, 5));
                a6 = L.Add(a6, Column4<L, V, X, W>(x, y, z, w, ref c, t, 6));
                a7 = L.Add(a7, Column4<L, V, X, W>(x, y, z, w, ref c, t, 7));
            }
            ref V o = ref Unsafe.Add(ref o0, group);
            o = a0;
            Unsafe.Add(ref o, 1) = a1;
            Unsafe.Add(ref o, 2) = a2;
            Unsafe.Add(ref o, 3) = a3;
            Unsafe.Add(ref o, 4) = a4;
            Unsafe.Add(ref o, 5) = a5;
            Unsafe.Add(ref o, 6) = a6;
            Unsafe.Add(ref o, 7) = a7;
        }
    }

    /// <summary>Output k of four columns starting at c (column stride t) times inputs x, y, z, w, reduced once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static V Column4<L, V, X, W>(X x, X y, X z, X w, ref long c, int t, int k)
        where L : struct, IMontyLanes<V, X, W> where V : unmanaged where X : unmanaged where W : unmanaged =>
        L.ReduceSigned(L.AddWide(
            L.AddWide(L.MulWideSigned(x, Unsafe.Add(ref c, k)), L.MulWideSigned(y, Unsafe.Add(ref c, t + k))),
            L.AddWide(L.MulWideSigned(z, Unsafe.Add(ref c, 2 * t + k)), L.MulWideSigned(w, Unsafe.Add(ref c, 3 * t + k)))));
}
