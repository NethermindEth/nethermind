// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// One width-24 Poseidon1 state on AVX-512, vectorised inside the state: elements 0..15 in a 512-bit register and
/// 16..23 in a 256-bit one. Full rounds: vector S-boxes and the matrix product as a sum over columns (each input
/// broadcast and centred, times a column of centred constants, four signed products per reduction). Partial rounds: the S-box of
/// element 0 in scalar code, the first-row dot product as vector products, a Montgomery reduction per pair and a
/// horizontal sum, the column update as one vector product with a broadcast. Same tables, same internal form and
/// bit for bit the same results as <see cref="LeanSigPoseidon.Permute24"/>.
/// </summary>
internal static class LeanSigPoseidonSingle
{
    private const int T = 24;

    /// <summary>A matrix by columns, for the even and the odd output lanes of each part (constants in the low halves).</summary>
    private sealed class Columns
    {
        public readonly Vector512<ulong>[] EvenA = new Vector512<ulong>[T], OddA = new Vector512<ulong>[T];
        public readonly Vector256<ulong>[] EvenB = new Vector256<ulong>[T], OddB = new Vector256<ulong>[T];

        /// <param name="entry">Entry (i, j) of the matrix for output i and input j.</param>
        public Columns(Func<int, int, ulong> entry)
        {
            for (int j = 0; j < T; j++)
            {
                EvenA[j] = Vector512.Create(entry(0, j), entry(2, j), entry(4, j), entry(6, j), entry(8, j), entry(10, j), entry(12, j), entry(14, j));
                OddA[j] = Vector512.Create(entry(1, j), entry(3, j), entry(5, j), entry(7, j), entry(9, j), entry(11, j), entry(13, j), entry(15, j));
                EvenB[j] = Vector256.Create(entry(16, j), entry(18, j), entry(20, j), entry(22, j));
                OddB[j] = Vector256.Create(entry(17, j), entry(19, j), entry(21, j), entry(23, j));
            }
        }
    }

    private static readonly PoseidonTables Tables = PoseidonTables.Width24;
    // The full-round matrices with centred entries (two's complement in the low halves) for signed products.
    private static readonly Columns Mds = new((i, j) => (ulong)Tables.MdsCentered[i * T + j]);
    private static readonly Columns Merged = new((i, j) => (ulong)Tables.MergedCentered[i * T + j]);

    // Partial round r: Row[r] holds the first row (corner, then the Montgomery-form row) and Column[r] the first
    // column (0, then the plain column), each as one "column" of a Columns-like layout: index r instead of j.
    private static readonly Columns Rows = new((i, r) => r >= Tables.PartialRounds ? 0 : i == 0 ? Tables.SparseCorner : Tables.SparseRows[r * (T - 1) + i - 1]);
    private static readonly Columns SparseColumns = new((i, r) => r >= Tables.PartialRounds || i == 0 ? 0 : Tables.SparseColumns[r * (T - 1) + i - 1]);

    private static readonly Vector512<uint>[] RoundA = new Vector512<uint>[2 * PoseidonTables.HalfFullRounds];
    private static readonly Vector256<uint>[] RoundB = new Vector256<uint>[2 * PoseidonTables.HalfFullRounds];

    static LeanSigPoseidonSingle()
    {
        if (Tables.PartialRounds > T) throw new InvalidOperationException();
        for (int r = 0; r < RoundA.Length; r++)
        {
            RoundA[r] = Vector512.Create(Tables.FullConstants.AsSpan(r * T, 16));
            RoundB[r] = Vector256.Create(Tables.FullConstants.AsSpan(r * T + 16, 8));
        }
    }

    /// <summary>Whether this path can run here.</summary>
    public static bool IsSupported => Avx512F.IsSupported;

    private static Vector512<uint> PZ { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create(LeanSigField.P); }
    private static Vector256<uint> PY { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector256.Create(LeanSigField.P); }
    private static Vector512<uint> MuZ { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create(LeanSigField.Mu); }
    private static Vector256<uint> MuY { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector256.Create(LeanSigField.Mu); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> AddZ(Vector512<uint> a, Vector512<uint> b)
    {
        Vector512<uint> t = a + b;
        return Avx512F.Min(t, t - PZ);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> AddY(Vector256<uint> a, Vector256<uint> b)
    {
        Vector256<uint> t = a + b;
        return Avx2.Min(t, t - PY);
    }

    /// <summary>Montgomery reduction of the even and the odd 64-bit values (each below p 2^32), interleaved back.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> ReduceZ(Vector512<ulong> even, Vector512<ulong> odd)
    {
        Vector512<ulong> qpEven = Avx512F.Multiply(Avx512F.Multiply(even.AsUInt32(), MuZ).AsUInt32(), PZ);
        Vector512<ulong> qpOdd = Avx512F.Multiply(Avx512F.Multiply(odd.AsUInt32(), MuZ).AsUInt32(), PZ);
        Vector512<ulong> dEven = even - qpEven, dOdd = odd - qpOdd;
        Vector512<uint> t = Avx512F.TernaryLogic(Vector512.Create(0xFFFFFFFF_00000000UL).AsUInt32(), dOdd.AsUInt32(), Avx512F.ShiftRightLogical(dEven, 32).AsUInt32(), 0xCA);
        return Avx512F.Min(t, t + PZ);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> ReduceY(Vector256<ulong> even, Vector256<ulong> odd)
    {
        Vector256<ulong> qpEven = Avx2.Multiply(Avx2.Multiply(even.AsUInt32(), MuY).AsUInt32(), PY);
        Vector256<ulong> qpOdd = Avx2.Multiply(Avx2.Multiply(odd.AsUInt32(), MuY).AsUInt32(), PY);
        Vector256<ulong> dEven = even - qpEven, dOdd = odd - qpOdd;
        Vector256<uint> t = Avx2.Blend(Avx2.ShiftRightLogical(dEven, 32).AsUInt32(), dOdd.AsUInt32(), 0b10101010);
        return Avx2.Min(t, t + PY);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> MulZ(Vector512<uint> a, Vector512<uint> b) =>
        ReduceZ(Avx512F.Multiply(a, b), Avx512F.Multiply(Avx512F.ShiftRightLogical(a.AsUInt64(), 32).AsUInt32(), Avx512F.ShiftRightLogical(b.AsUInt64(), 32).AsUInt32()));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> MulY(Vector256<uint> a, Vector256<uint> b) =>
        ReduceY(Avx2.Multiply(a, b), Avx2.Multiply(Avx2.ShiftRightLogical(a.AsUInt64(), 32).AsUInt32(), Avx2.ShiftRightLogical(b.AsUInt64(), 32).AsUInt32()));

    /// <summary>Permutes one width-24 state in internal form, in place.</summary>
    [SkipLocalsInit]
    public static void Permute24(Span<uint> state)
    {
        if (state.Length < T) throw new ArgumentException("The state needs 24 elements.", nameof(state));
        ref uint s = ref MemoryMarshal.GetReference(state);
        Vector512<uint> a = Vector512.LoadUnsafe(ref s);
        Vector256<uint> b = Vector256.LoadUnsafe(ref s, 16);
        Span<uint> buffer = stackalloc uint[T];
        ref uint x = ref MemoryMarshal.GetReference(buffer);

        for (int r = 0; r < PoseidonTables.HalfFullRounds; r++)
            FullRound(ref a, ref b, RoundA[r], RoundB[r], r == PoseidonTables.HalfFullRounds - 1 ? Merged : Mds, ref x);

        Columns rows = Rows, columns = SparseColumns;
        uint[] partial = Tables.PartialConstants;
        uint s0 = a.ToScalar();
        for (int r = 0; r < partial.Length; r++)
        {
            uint t0 = LeanSigField.Add(s0, partial[r]);
            uint y0 = LeanSigField.Mul(LeanSigField.Mul(t0, t0), t0);
            Vector512<uint> ay = a.WithElement(0, y0);

            // The dot product of the first row with (y0, s1, ..., s23): products of even and odd lanes summed in
            // pairs (below 2 p^2), reduced, then the twelve canonical values summed as 64-bit numbers.
            Vector512<ulong> pa = Avx512F.Multiply(ay, rows.EvenA[r].AsUInt32()) + Avx512F.Multiply(Avx512F.ShiftRightLogical(ay.AsUInt64(), 32).AsUInt32(), rows.OddA[r].AsUInt32());
            Vector256<ulong> pb = Avx2.Multiply(b, rows.EvenB[r].AsUInt32()) + Avx2.Multiply(Avx2.ShiftRightLogical(b.AsUInt64(), 32).AsUInt32(), rows.OddB[r].AsUInt32());
            Vector512<ulong> da = pa - Avx512F.Multiply(Avx512F.Multiply(pa.AsUInt32(), MuZ).AsUInt32(), PZ);
            Vector256<ulong> db = pb - Avx2.Multiply(Avx2.Multiply(pb.AsUInt32(), MuY).AsUInt32(), PY);
            Vector512<uint> ta = Avx512F.ShiftRightLogical(da, 32).AsUInt32();
            Vector256<uint> tb = Avx2.ShiftRightLogical(db, 32).AsUInt32();
            ta = Avx512F.Min(ta, ta + PZ);   // the zero upper halves stay zero
            tb = Avx2.Min(tb, tb + PY);
            Vector256<ulong> sum4 = ta.AsUInt64().GetLower() + ta.AsUInt64().GetUpper() + tb.AsUInt64();
            Vector128<ulong> sum2 = sum4.GetLower() + sum4.GetUpper();
            ulong total = sum2.ToScalar() + sum2.GetElement(1);

            // The column update s_j += c_j y0 (c_0 = 0).
            Vector512<uint> yz = Vector512.Create(y0);
            Vector256<uint> yy = Vector256.Create(y0);
            a = AddZ(a, ReduceZ(Avx512F.Multiply(yz, columns.EvenA[r].AsUInt32()), Avx512F.Multiply(yz, columns.OddA[r].AsUInt32())));
            b = AddY(b, ReduceY(Avx2.Multiply(yy, columns.EvenB[r].AsUInt32()), Avx2.Multiply(yy, columns.OddB[r].AsUInt32())));
            s0 = (uint)(total % LeanSigField.P);
        }
        a = a.WithElement(0, s0);

        for (int r = PoseidonTables.HalfFullRounds; r < 2 * PoseidonTables.HalfFullRounds; r++)
            FullRound(ref a, ref b, RoundA[r], RoundB[r], Mds, ref x);
        a.StoreUnsafe(ref s);
        b.StoreUnsafe(ref s, 16);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void FullRound(ref Vector512<uint> a, ref Vector256<uint> b, Vector512<uint> ca, Vector256<uint> cb, Columns m, ref uint x)
    {
        Vector512<uint> va = AddZ(a, ca);
        Vector256<uint> vb = AddY(b, cb);
        va = MulZ(MulZ(va, va), va);
        vb = MulY(MulY(vb, vb), vb);
        // Centred inputs and entries: four signed products per output share one reduction.
        Lanes16Avx512.Center(va).StoreUnsafe(ref x);
        Lanes16Avx2.Center1(vb).StoreUnsafe(ref x, 16);

        QuadColumns(m, 0, ref x, out Vector512<uint> accA0, out Vector256<uint> accB0);
        QuadColumns(m, 4, ref x, out Vector512<uint> accA1, out Vector256<uint> accB1);
        for (int j = 8; j < T; j += 8)
        {
            QuadColumns(m, j, ref x, out Vector512<uint> ra0, out Vector256<uint> rb0);
            QuadColumns(m, j + 4, ref x, out Vector512<uint> ra1, out Vector256<uint> rb1);
            accA0 = AddZ(accA0, ra0);
            accB0 = AddY(accB0, rb0);
            accA1 = AddZ(accA1, ra1);
            accB1 = AddY(accB1, rb1);
        }
        a = AddZ(accA0, accA1);
        b = AddY(accB0, accB1);
    }

    /// <summary>Columns j..j + 3 times the centred inputs j..j + 3: signed products summed per output, reduced once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void QuadColumns(Columns m, int j, ref uint x, out Vector512<uint> ra, out Vector256<uint> rb)
    {
        Vector512<int> x0 = Vector512.Create(Unsafe.Add(ref x, j)).AsInt32(), x1 = Vector512.Create(Unsafe.Add(ref x, j + 1)).AsInt32();
        Vector512<int> x2 = Vector512.Create(Unsafe.Add(ref x, j + 2)).AsInt32(), x3 = Vector512.Create(Unsafe.Add(ref x, j + 3)).AsInt32();
        Vector512<long> even = Avx512F.Multiply(x0, m.EvenA[j].AsInt32()) + Avx512F.Multiply(x1, m.EvenA[j + 1].AsInt32())
            + (Avx512F.Multiply(x2, m.EvenA[j + 2].AsInt32()) + Avx512F.Multiply(x3, m.EvenA[j + 3].AsInt32()));
        Vector512<long> odd = Avx512F.Multiply(x0, m.OddA[j].AsInt32()) + Avx512F.Multiply(x1, m.OddA[j + 1].AsInt32())
            + (Avx512F.Multiply(x2, m.OddA[j + 2].AsInt32()) + Avx512F.Multiply(x3, m.OddA[j + 3].AsInt32()));
        ra = Lanes16Avx512.ReduceSignedParts(even.AsUInt64(), odd.AsUInt64());
        Vector256<int> y0 = x0.GetLower(), y1 = x1.GetLower(), y2 = x2.GetLower(), y3 = x3.GetLower();
        Vector256<long> evenB = Avx2.Multiply(y0, m.EvenB[j].AsInt32()) + Avx2.Multiply(y1, m.EvenB[j + 1].AsInt32())
            + (Avx2.Multiply(y2, m.EvenB[j + 2].AsInt32()) + Avx2.Multiply(y3, m.EvenB[j + 3].AsInt32()));
        Vector256<long> oddB = Avx2.Multiply(y0, m.OddB[j].AsInt32()) + Avx2.Multiply(y1, m.OddB[j + 1].AsInt32())
            + (Avx2.Multiply(y2, m.OddB[j + 2].AsInt32()) + Avx2.Multiply(y3, m.OddB[j + 3].AsInt32()));
        rb = Lanes16Avx2.ReduceSigned1(evenB.AsUInt64(), oddB.AsUInt64());
    }
}
