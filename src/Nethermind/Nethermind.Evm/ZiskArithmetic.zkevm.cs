// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Int256;
using Nethermind.Zkvm.Abstractions;

namespace Nethermind.Evm;

/// <summary>The EVM's 256-bit arithmetic on ZisK's <c>arith256</c> and <c>arith256_mod</c> precompiles.</summary>
/// <remarks>
/// bflat lists both precompile P/Invokes in the JIT's <c>JitZkCsrPInvokes</c>, so each call below is the single CSR
/// write that runs the precompile, which changes no register. The library wrappers they replace are calls, around
/// which every handler saved and reloaded the state it carries. Only code behind <c>ZiskFlag</c> reaches this.
/// Every operand is a 256-bit integer as four 64-bit limbs, least significant first; a result must not alias an
/// operand, and the modulus must not be zero.
/// </remarks>
internal static unsafe class ZiskArithmetic
{
    /// <summary>Computes <c>(a * b) mod modulus</c> into <paramref name="result"/>, with the product taken over 512 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MulMod(ulong* a, ulong* b, ulong* modulus, ulong* result)
    {
        Debug.Assert((modulus[0] | modulus[1] | modulus[2] | modulus[3]) != 0);
        fixed (UInt256* zero = &Unsafe.AsRef(in UInt256.Zero))
            Accelerators.Arith256Mod(a, b, (ulong*)zero, modulus, result);
    }

    /// <summary>Computes <c>(a + b) mod modulus</c> into <paramref name="result"/>, with the sum taken over 257 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void AddMod(ulong* a, ulong* b, ulong* modulus, ulong* result)
    {
        Debug.Assert((modulus[0] | modulus[1] | modulus[2] | modulus[3]) != 0);
        fixed (UInt256* one = &Unsafe.AsRef(in UInt256.One))
            Accelerators.Arith256Mod(a, (ulong*)one, b, modulus, result);
    }

    /// <summary>Computes <c>a mod modulus</c> into <paramref name="result"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Mod(ulong* a, ulong* modulus, ulong* result)
    {
        Debug.Assert((modulus[0] | modulus[1] | modulus[2] | modulus[3]) != 0);
        fixed (UInt256* one = &Unsafe.AsRef(in UInt256.One), zero = &Unsafe.AsRef(in UInt256.Zero))
            Accelerators.Arith256Mod(a, (ulong*)one, (ulong*)zero, modulus, result);
    }

    /// <summary>Computes <c>(a + b) mod 2^256</c> into <paramref name="result"/>, which may alias either operand.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Add(ulong* a, ulong* b, ulong* result) => U256Add(a, b, result);

    /// <summary>Computes <c>(a - b) mod 2^256</c> into <paramref name="result"/>, which may alias either operand.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Subtract(ulong* a, ulong* b, ulong* result) => U256Sub(a, b, result);

    // Inline zkvmcalls: the JIT writes the id CSR and one argument CSR per later operand, and the transpiler expands
    // the routine in place. Each routine reads both operands before it writes the result.
    [DllImport("*", EntryPoint = "zkvm_u256_le_add"), SuppressGCTransition]
    private static extern void U256Add(ulong* a, ulong* b, ulong* result);

    [DllImport("*", EntryPoint = "zkvm_u256_le_sub"), SuppressGCTransition]
    private static extern void U256Sub(ulong* a, ulong* b, ulong* result);

    /// <summary>Computes the low 256 bits of <c>a * b</c> into <paramref name="low"/>, which may alias either operand.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void MultiplyLow(ulong* a, ulong* b, ulong* low) => U256Mul(a, b, low);

    [DllImport("*", EntryPoint = "zkvm_u256_le_mul"), SuppressGCTransition]
    private static extern void U256Mul(ulong* a, ulong* b, ulong* result);
}
