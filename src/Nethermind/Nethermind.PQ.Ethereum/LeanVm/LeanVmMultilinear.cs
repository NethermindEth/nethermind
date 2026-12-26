// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Numerics;

namespace Nethermind.PQ.Ethereum.LeanVm;

/// <summary>Where something sits in the stacked cube: a claim's point fills the low <see cref="Variables"/>
/// coordinates, the bits of <see cref="Index"/> fixing the rest (<c>multilinear.rs</c>).</summary>
internal readonly record struct Placement(int Variables, ulong Index)
{
    public E[] StackPoint(ReadOnlySpan<E> point, int stackLog)
    {
        E[] result = new E[point.Length + stackLog - Variables];
        point.CopyTo(result);
        Multilinear.SelectorPoint(Index >> Variables, result.AsSpan(point.Length));
        return result;
    }

    /// <summary>The eq weight of the coordinates above the window.</summary>
    public E EqAbove(ReadOnlySpan<E> point)
    {
        E[] bits = new E[point.Length - Variables];
        Multilinear.SelectorPoint(Index >> Variables, bits);
        return Multilinear.EqEval(bits, point[Variables..]);
    }
}

/// <summary>Multilinear and stacking helpers (<c>multilinear.rs</c>; <c>formal/Spec/Verifier/Multilinear.lean</c>).</summary>
internal static class Multilinear
{
    /// <summary><c>eq(i, point)</c> for every index <c>i</c>, LSB-first, at one product per entry.</summary>
    public static E[] EqKernel(ReadOnlySpan<E> point)
    {
        E[] result = new E[1 << point.Length];
        EqKernel(point, result);
        return result;
    }

    /// <summary><see cref="EqKernel(ReadOnlySpan{E})"/> into the first <c>2^point.Length</c> entries of
    /// <paramref name="result"/>.</summary>
    public static void EqKernel(ReadOnlySpan<E> point, Span<E> result)
    {
        result[0] = E.One;
        for (int k = 0; k < point.Length; k++)
        {
            E r = point[k];
            int half = 1 << k;
            for (int i = 0; i < half; i++)
            {
                E high = result[i] * r;
                result[half + i] = high;
                result[i] += high;
            }
        }
    }

    /// <summary>The multilinear extension of <paramref name="table"/> at <paramref name="point"/>, LSB-first.</summary>
    public static E Evaluate(ReadOnlySpan<E> table, ReadOnlySpan<E> point)
    {
        LeanVmRejection.Require(point.Length < 64 && (ulong)table.Length == 1UL << point.Length, LeanVmVerifierError.MultilinearSize);
        E[] current = table.ToArray();
        int length = current.Length;
        foreach (E r in point)
        {
            length /= 2;
            for (int i = 0; i < length; i++) current[i] = current[2 * i] + r * (current[2 * i] + current[2 * i + 1]);
        }
        return current[0];
    }

    public static int Log2Ceil(ulong value) => 64 - BitOperations.LeadingZeroCount(value == 0 ? 0 : value - 1);

    public static int Log2Strict(ulong value)
    {
        LeanVmRejection.Require(BitOperations.IsPow2(value), LeanVmVerifierError.NotPowerOfTwo);
        return BitOperations.TrailingZeroCount(value);
    }

    public static E EqEval(ReadOnlySpan<E> left, ReadOnlySpan<E> right)
    {
        if (left.Length != right.Length) throw new ArgumentException("eq of points of different lengths");
        E result = E.One;
        for (int i = 0; i < left.Length; i++) result *= E.One + left[i] + right[i];
        return result;
    }

    public static E Dot(ReadOnlySpan<E> left, ReadOnlySpan<E> right)
    {
        if (left.Length != right.Length) throw new ArgumentException("dot of vectors of different lengths");
        E result = E.Zero;
        for (int i = 0; i < left.Length; i++) result += left[i] * right[i];
        return result;
    }

    /// <summary><c>pad_n(point)</c>, the multilinear extension of <c>[z &gt;= n]</c>, <c>n &lt;= 2^len(point)</c>.</summary>
    public static E PaddingWeight(ReadOnlySpan<E> point, ulong n)
    {
        E Bit(int k) => k < 64 ? new E((n >> k) & 1, 0) : E.Zero;
        E low = E.One;
        for (int k = 0; k < point.Length; k++) low = (E.One + Bit(k)) * point[k] + (E.One + Bit(k) + point[k]) * low;
        return (E.One + Bit(point.Length)) * low;
    }

    /// <summary>The MLE of <c>[1, g, g^2, ...]</c> at an LSB-first point.</summary>
    public static E IndexMle(ReadOnlySpan<E> point)
    {
        E result = E.One;
        E generatorPower = E.Gen;
        foreach (E challenge in point)
        {
            result *= E.One + challenge * (E.One + generatorPower);
            generatorPower = generatorPower.Square();
        }
        return result;
    }

    /// <summary>A polynomial at <paramref name="point"/>, by Horner over its coefficients, constant first.</summary>
    public static E PolyEval(ReadOnlySpan<E> coefficients, E point)
    {
        E result = E.Zero;
        for (int i = coefficients.Length - 1; i >= 0; i--) result = result * point + coefficients[i];
        return result;
    }

    /// <summary>Blocks of <c>2^size</c> laid end to end, largest first, ties by index: their offsets, and the total's
    /// log2, rounded up.</summary>
    public static (ulong[] Offsets, int TotalLog) StackOffsets(ReadOnlySpan<int> sizes)
    {
        int[] order = new int[sizes.Length];
        for (int i = 0; i < order.Length; i++) order[i] = i;
        int[] sizesCopy = sizes.ToArray();
        Array.Sort(order, (a, b) => sizesCopy[a] != sizesCopy[b] ? sizesCopy[b].CompareTo(sizesCopy[a]) : a.CompareTo(b));
        ulong[] offsets = new ulong[sizes.Length];
        ulong total = 0;
        foreach (int index in order)
        {
            offsets[index] = total;
            total += 1UL << sizesCopy[index];
        }
        return (offsets, Log2Ceil(total));
    }

    public static void SelectorPoint(ulong selector, Span<E> destination)
    {
        for (int bit = 0; bit < destination.Length; bit++) destination[bit] = bit < 64 ? new E((selector >> bit) & 1, 0) : E.Zero;
    }

    public static E[] Concat(ReadOnlySpan<E> first, ReadOnlySpan<E> second)
    {
        E[] result = new E[first.Length + second.Length];
        first.CopyTo(result);
        second.CopyTo(result.AsSpan(first.Length));
        return result;
    }
}
