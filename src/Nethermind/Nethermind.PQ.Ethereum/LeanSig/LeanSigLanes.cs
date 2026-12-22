// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>
/// Montgomery arithmetic on a group of KoalaBear elements, one per lane. The Poseidon permutation is written once
/// against this interface and compiled for one lane (scalar) and for sixteen lanes (AVX-512, AVX2); without AVX2 the sixteen states run one at a time on the scalar path.
/// </summary>
/// <typeparam name="V">A group of elements in [0, p).</typeparam>
/// <typeparam name="X">A group prepared for wide products (for vectors: the even and the odd lanes apart).</typeparam>
/// <typeparam name="W">A group of 64-bit products or sums of products, before Montgomery reduction.</typeparam>
internal interface IMontyLanes<V, X, W>
    where V : unmanaged where X : unmanaged where W : unmanaged
{
    static abstract V Broadcast(uint value);
    static abstract V Add(V a, V b);
    static abstract V Sub(V a, V b);

    /// <summary>The Montgomery product a b / 2^32.</summary>
    static abstract V Mul(V a, V b);

    static abstract X Split(V a);

    /// <summary>The 64-bit products a c for a constant c &lt; p held in the low half of the ulong.</summary>
    static abstract W MulWide(X a, ulong c);

    static abstract W AddWide(W a, W b);

    /// <summary>Montgomery reduction of values below p 2^32: one product, two products, or many small ones.</summary>
    static abstract V Reduce(W a);

    /// <summary>The group centred into (-p/2, p/2], as signed values ready for <see cref="MulWideSigned"/>.</summary>
    static abstract X SplitCentered(V a);

    /// <summary>Signed 64-bit products a c of centred values and a centred constant |c| &lt; p/2.</summary>
    static abstract W MulWideSigned(X a, long c);

    /// <summary>Signed Montgomery reduction of values with |a| &lt; p 2^31 (up to four centred products).</summary>
    static abstract V ReduceSigned(W a);
}

/// <summary>One element: the scalar path.</summary>
internal struct Lanes1 : IMontyLanes<uint, ulong, ulong>
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint Broadcast(uint value) => value;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint Add(uint a, uint b) => LeanSigField.Add(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint Sub(uint a, uint b) => LeanSigField.Sub(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint Mul(uint a, uint b) => LeanSigField.Mul(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong Split(uint a) => a;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong MulWide(ulong a, ulong c) => a * c;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong AddWide(ulong a, ulong b) => a + b;
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint Reduce(ulong a) => LeanSigField.Reduce(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong SplitCentered(uint a) => (ulong)(long)LeanSigField.Center(a);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static ulong MulWideSigned(ulong a, long c) => (ulong)((long)a * c);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] public static uint ReduceSigned(ulong a) => LeanSigField.ReduceSigned((long)a);
}

/// <summary>Even and odd lanes of a 512-bit group, each lane in the low half of a 64-bit lane.</summary>
internal struct Split512
{
    public Vector512<uint> Even, Odd;
}

/// <summary>64-bit values of the even and the odd lanes of a 512-bit group.</summary>
internal struct Wide512
{
    public Vector512<ulong> Even, Odd;
}

/// <summary>
/// Sixteen elements in one <see cref="Vector512{T}"/>, in the manner of Plonky3's PackedMontyField31AVX512:
/// addition and subtraction with a minimum, multiplication from vpmuludq on the even and the odd lanes.
/// </summary>
internal struct Lanes16Avx512 : IMontyLanes<Vector512<uint>, Split512, Wide512>
{
    private static Vector512<uint> PV { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create(LeanSigField.P); }
    private static Vector512<uint> MuV { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create(LeanSigField.Mu); }
    private static Vector512<uint> OddMask { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector512.Create(0xFFFFFFFF_00000000UL).AsUInt32(); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> Broadcast(uint value) => Vector512.Create(value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> Add(Vector512<uint> a, Vector512<uint> b)
    {
        Vector512<uint> t = a + b;
        return Avx512F.Min(t, t - PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> Sub(Vector512<uint> a, Vector512<uint> b)
    {
        Vector512<uint> t = a - b;
        return Avx512F.Min(t, t + PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector512<uint> ReduceParts(Vector512<ulong> even, Vector512<ulong> odd)
    {
        Vector512<ulong> qpEven = Avx512F.Multiply(Avx512F.Multiply(even.AsUInt32(), MuV).AsUInt32(), PV);
        Vector512<ulong> qpOdd = Avx512F.Multiply(Avx512F.Multiply(odd.AsUInt32(), MuV).AsUInt32(), PV);
        // The low halves cancel, so the 64-bit differences hold the results in their upper halves.
        Vector512<ulong> dEven = even - qpEven, dOdd = odd - qpOdd;
        // Odd lanes from dOdd (upper halves already in place), even lanes from dEven shifted down.
        Vector512<uint> t = Avx512F.TernaryLogic(OddMask, dOdd.AsUInt32(), Avx512F.ShiftRightLogical(dEven, 32).AsUInt32(), 0xCA);
        return Avx512F.Min(t, t + PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> Mul(Vector512<uint> a, Vector512<uint> b)
    {
        Vector512<ulong> even = Avx512F.Multiply(a, b);
        Vector512<ulong> odd = Avx512F.Multiply(Avx512F.ShiftRightLogical(a.AsUInt64(), 32).AsUInt32(), Avx512F.ShiftRightLogical(b.AsUInt64(), 32).AsUInt32());
        return ReduceParts(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Split512 Split(Vector512<uint> a) =>
        new() { Even = a, Odd = Avx512F.ShiftRightLogical(a.AsUInt64(), 32).AsUInt32() };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide512 MulWide(Split512 a, ulong c)
    {
        Vector512<uint> cv = Vector512.Create(c).AsUInt32();
        return new() { Even = Avx512F.Multiply(a.Even, cv), Odd = Avx512F.Multiply(a.Odd, cv) };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide512 AddWide(Wide512 a, Wide512 b) => new() { Even = a.Even + b.Even, Odd = a.Odd + b.Odd };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> Reduce(Wide512 a) => ReduceParts(a.Even, a.Odd);

    /// <summary>a - p where a &gt; (p - 1)/2, as signed values.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<uint> Center(Vector512<uint> a)
    {
        Vector512<uint> above = Avx512F.ShiftRightArithmetic((Vector512.Create(LeanSigField.P / 2) - a).AsInt32(), 31).AsUInt32();
        return a - (above & PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Split512 SplitCentered(Vector512<uint> a)
    {
        Vector512<uint> c = Center(a);
        return new() { Even = c, Odd = Avx512F.ShiftRightLogical(c.AsUInt64(), 32).AsUInt32() };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide512 MulWideSigned(Split512 a, long c)
    {
        Vector512<int> cv = Vector512.Create(c).AsInt32();
        return new() { Even = Avx512F.Multiply(a.Even.AsInt32(), cv).AsUInt64(), Odd = Avx512F.Multiply(a.Odd.AsInt32(), cv).AsUInt64() };
    }

    /// <summary>Signed Montgomery reduction: q = x mu mod 2^32 as a signed value, so that |x - q p| &lt; p 2^32.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector512<uint> ReduceSignedParts(Vector512<ulong> even, Vector512<ulong> odd)
    {
        Vector512<ulong> qpEven = Avx512F.Multiply(Avx512F.Multiply(even.AsUInt32(), MuV).AsInt32(), PV.AsInt32()).AsUInt64();
        Vector512<ulong> qpOdd = Avx512F.Multiply(Avx512F.Multiply(odd.AsUInt32(), MuV).AsInt32(), PV.AsInt32()).AsUInt64();
        Vector512<ulong> dEven = even - qpEven, dOdd = odd - qpOdd;
        Vector512<uint> t = Avx512F.TernaryLogic(OddMask, dOdd.AsUInt32(), Avx512F.ShiftRightLogical(dEven, 32).AsUInt32(), 0xCA);
        return Avx512F.Min(t, t + PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector512<uint> ReduceSigned(Wide512 a) => ReduceSignedParts(a.Even, a.Odd);
}

/// <summary>Sixteen elements as two <see cref="Vector256{T}"/>; the same 64-byte layout as one 512-bit vector.</summary>
internal struct Pair256
{
    public Vector256<uint> A, B;
}

/// <summary>Even and odd lanes of two 256-bit groups.</summary>
internal struct Split256x2
{
    public Vector256<uint> AEven, AOdd, BEven, BOdd;
}

/// <summary>64-bit values of the even and odd lanes of two 256-bit groups.</summary>
internal struct Wide256x2
{
    public Vector256<ulong> AEven, AOdd, BEven, BOdd;
}

/// <summary>Sixteen elements on AVX2, in the manner of Plonky3's PackedMontyField31AVX2.</summary>
internal struct Lanes16Avx2 : IMontyLanes<Pair256, Split256x2, Wide256x2>
{
    private static Vector256<uint> PV { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector256.Create(LeanSigField.P); }
    private static Vector256<uint> MuV { [MethodImpl(MethodImplOptions.AggressiveInlining)] get => Vector256.Create(LeanSigField.Mu); }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pair256 Broadcast(uint value) => new() { A = Vector256.Create(value), B = Vector256.Create(value) };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Add1(Vector256<uint> a, Vector256<uint> b)
    {
        Vector256<uint> t = a + b;
        return Avx2.Min(t, t - PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Sub1(Vector256<uint> a, Vector256<uint> b)
    {
        Vector256<uint> t = a - b;
        return Avx2.Min(t, t + PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Reduce1(Vector256<ulong> even, Vector256<ulong> odd)
    {
        Vector256<ulong> qpEven = Avx2.Multiply(Avx2.Multiply(even.AsUInt32(), MuV).AsUInt32(), PV);
        Vector256<ulong> qpOdd = Avx2.Multiply(Avx2.Multiply(odd.AsUInt32(), MuV).AsUInt32(), PV);
        Vector256<ulong> dEven = even - qpEven, dOdd = odd - qpOdd;
        Vector256<uint> t = Avx2.Blend(Avx2.ShiftRightLogical(dEven, 32).AsUInt32(), dOdd.AsUInt32(), 0b10101010);
        return Avx2.Min(t, t + PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Mul1(Vector256<uint> a, Vector256<uint> b)
    {
        Vector256<ulong> even = Avx2.Multiply(a, b);
        Vector256<ulong> odd = Avx2.Multiply(Avx2.ShiftRightLogical(a.AsUInt64(), 32).AsUInt32(), Avx2.ShiftRightLogical(b.AsUInt64(), 32).AsUInt32());
        return Reduce1(even, odd);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pair256 Add(Pair256 a, Pair256 b) => new() { A = Add1(a.A, b.A), B = Add1(a.B, b.B) };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pair256 Sub(Pair256 a, Pair256 b) => new() { A = Sub1(a.A, b.A), B = Sub1(a.B, b.B) };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pair256 Mul(Pair256 a, Pair256 b) => new() { A = Mul1(a.A, b.A), B = Mul1(a.B, b.B) };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Split256x2 Split(Pair256 a) => new()
    {
        AEven = a.A,
        AOdd = Avx2.ShiftRightLogical(a.A.AsUInt64(), 32).AsUInt32(),
        BEven = a.B,
        BOdd = Avx2.ShiftRightLogical(a.B.AsUInt64(), 32).AsUInt32(),
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide256x2 MulWide(Split256x2 a, ulong c)
    {
        Vector256<uint> cv = Vector256.Create(c).AsUInt32();
        return new()
        {
            AEven = Avx2.Multiply(a.AEven, cv),
            AOdd = Avx2.Multiply(a.AOdd, cv),
            BEven = Avx2.Multiply(a.BEven, cv),
            BOdd = Avx2.Multiply(a.BOdd, cv),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide256x2 AddWide(Wide256x2 a, Wide256x2 b) => new()
    {
        AEven = a.AEven + b.AEven,
        AOdd = a.AOdd + b.AOdd,
        BEven = a.BEven + b.BEven,
        BOdd = a.BOdd + b.BOdd,
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pair256 Reduce(Wide256x2 a) => new() { A = Reduce1(a.AEven, a.AOdd), B = Reduce1(a.BEven, a.BOdd) };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<uint> Center1(Vector256<uint> a)
    {
        Vector256<uint> above = Avx2.ShiftRightArithmetic((Vector256.Create(LeanSigField.P / 2) - a).AsInt32(), 31).AsUInt32();
        return a - (above & PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static Vector256<uint> ReduceSigned1(Vector256<ulong> even, Vector256<ulong> odd)
    {
        Vector256<ulong> qpEven = Avx2.Multiply(Avx2.Multiply(even.AsUInt32(), MuV).AsInt32(), PV.AsInt32()).AsUInt64();
        Vector256<ulong> qpOdd = Avx2.Multiply(Avx2.Multiply(odd.AsUInt32(), MuV).AsInt32(), PV.AsInt32()).AsUInt64();
        Vector256<ulong> dEven = even - qpEven, dOdd = odd - qpOdd;
        Vector256<uint> t = Avx2.Blend(Avx2.ShiftRightLogical(dEven, 32).AsUInt32(), dOdd.AsUInt32(), 0b10101010);
        return Avx2.Min(t, t + PV);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Split256x2 SplitCentered(Pair256 a)
    {
        Vector256<uint> ca = Center1(a.A), cb = Center1(a.B);
        return new()
        {
            AEven = ca,
            AOdd = Avx2.ShiftRightLogical(ca.AsUInt64(), 32).AsUInt32(),
            BEven = cb,
            BOdd = Avx2.ShiftRightLogical(cb.AsUInt64(), 32).AsUInt32(),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Wide256x2 MulWideSigned(Split256x2 a, long c)
    {
        Vector256<int> cv = Vector256.Create(c).AsInt32();
        return new()
        {
            AEven = Avx2.Multiply(a.AEven.AsInt32(), cv).AsUInt64(),
            AOdd = Avx2.Multiply(a.AOdd.AsInt32(), cv).AsUInt64(),
            BEven = Avx2.Multiply(a.BEven.AsInt32(), cv).AsUInt64(),
            BOdd = Avx2.Multiply(a.BOdd.AsInt32(), cv).AsUInt64(),
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Pair256 ReduceSigned(Wide256x2 a) => new() { A = ReduceSigned1(a.AEven, a.AOdd), B = ReduceSigned1(a.BEven, a.BOdd) };
}

/// <summary>Element-wise field operations on spans, sixteen elements at a time where vectors allow.</summary>
internal static class LeanSigVectors
{
    /// <summary>values[i] = values[i] factor / 2^32 (Montgomery product with a constant).</summary>
    public static void MulConstant(Span<uint> values, uint factor)
    {
        ref uint r = ref MemoryMarshal.GetReference(values);
        int i = 0, n = values.Length;
        if (Avx512F.IsSupported)
        {
            Vector512<uint> f = Vector512.Create(factor);
            for (; i + 16 <= n; i += 16) Lanes16Avx512.Mul(Vector512.LoadUnsafe(ref r, (nuint)i), f).StoreUnsafe(ref r, (nuint)i);
        }
        else if (Avx2.IsSupported)
        {
            Pair256 f = Lanes16Avx2.Broadcast(factor);
            for (; i + 16 <= n; i += 16)
            {
                Pair256 v = new() { A = Vector256.LoadUnsafe(ref r, (nuint)i), B = Vector256.LoadUnsafe(ref r, (nuint)(i + 8)) };
                v = Lanes16Avx2.Mul(v, f);
                v.A.StoreUnsafe(ref r, (nuint)i);
                v.B.StoreUnsafe(ref r, (nuint)(i + 8));
            }
        }
        for (; i < n; i++) Unsafe.Add(ref r, i) = LeanSigField.Mul(Unsafe.Add(ref r, i), factor);
    }

    /// <summary>target[i] = target[i] + other[i] mod p.</summary>
    public static void Add(Span<uint> target, ReadOnlySpan<uint> other)
    {
        ref uint t = ref MemoryMarshal.GetReference(target);
        ref uint o = ref MemoryMarshal.GetReference(other);
        int i = 0, n = Math.Min(target.Length, other.Length);
        if (Avx512F.IsSupported)
            for (; i + 16 <= n; i += 16) Lanes16Avx512.Add(Vector512.LoadUnsafe(ref t, (nuint)i), Vector512.LoadUnsafe(ref o, (nuint)i)).StoreUnsafe(ref t, (nuint)i);
        else if (Avx2.IsSupported)
            for (; i + 8 <= n; i += 8)
            {
                Vector256<uint> s = Vector256.LoadUnsafe(ref t, (nuint)i) + Vector256.LoadUnsafe(ref o, (nuint)i);
                Avx2.Min(s, s - Vector256.Create(LeanSigField.P)).StoreUnsafe(ref t, (nuint)i);
            }
        for (; i < n; i++) Unsafe.Add(ref t, i) = LeanSigField.Add(Unsafe.Add(ref t, i), Unsafe.Add(ref o, i));
    }
}
