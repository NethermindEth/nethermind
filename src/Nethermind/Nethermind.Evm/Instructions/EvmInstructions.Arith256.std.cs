// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace Nethermind.Evm;

using Int256;

public static partial class EvmInstructions
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void AddMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
    {
        if (m.u3 == 0)
        {
            UInt256.AddMod(in a, in b, in m, out result);
            return;
        }

        // The lower limbs carry at most once. If ceil((a.u3 + b.u3) / 2) < m.u3, then a + b < 2m.
        ulong upper = (a.u3 | b.u3) - ((a.u3 ^ b.u3) >> 1);
        if (upper < m.u3)
        {
            bool carry = UInt256.AddOverflow(in a, in b, out UInt256 sum);
            if (carry || sum >= m)
                UInt256.Subtract(in sum, in m, out result);
            else
                result = sum;
            return;
        }

        UInt256.AddMod(in a, in b, in m, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void MulMod256(in UInt256 a, in UInt256 b, in UInt256 m, out UInt256 result)
        => UInt256.MultiplyMod(in a, in b, in m, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static partial void Divide256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Debug.Assert(!b.IsZero);
        UInt256.Divide(in a, in b, out result);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void Mod256(in UInt256 a, in UInt256 b, out UInt256 result)
        => UInt256.Mod(in a, in b, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void Exp256(in UInt256 a, in UInt256 exponent, out UInt256 result)
        => UInt256.Exp(in a, in exponent, out result);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void SignedDivide256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Unsafe.SkipInit(out result);
        Int256.Divide(
            in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in a)),
            in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in b)),
            out Unsafe.As<UInt256, Int256>(ref result));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static partial void SignedMod256(in UInt256 a, in UInt256 b, out UInt256 result)
    {
        Unsafe.SkipInit(out result);
        Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in a)).Mod(
            in Unsafe.As<UInt256, Int256>(ref Unsafe.AsRef(in b)),
            out Unsafe.As<UInt256, Int256>(ref result));
    }
}
