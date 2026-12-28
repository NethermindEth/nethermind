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
/// Every operand is a 256-bit integer as four 64-bit limbs, least significant first. The results of the modular
/// operations and <see cref="Exp"/> must not alias an operand, and the modulus must not be zero; the other results
/// may alias either operand.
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

    /// <summary>Computes <c>power ^ exponent mod 2^256</c> into <paramref name="result"/>, which aliases neither operand.</summary>
    /// <param name="power">The base, above one.</param>
    /// <param name="exponent">The exponent, not zero.</param>
    /// <param name="result">The word to receive the power.</param>
    public static void Exp(ulong* power, ulong* exponent, ulong* result) => WordPower.Exp<Arith256Product>(power, exponent, result);

    /// <summary>The <c>arith256</c> precompile as the product of <see cref="WordPower"/>.</summary>
    private readonly struct Arith256Product : IWordProduct
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void MultiplyAdd(Accelerators.Arith256Parameters* block) => Accelerators.Arith256(block);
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

    /// <summary>Computes <c>a / b</c> into <paramref name="quotient"/>, which may alias either operand, if the executor's hint checks out.</summary>
    /// <param name="a">The dividend.</param>
    /// <param name="b">The divisor, not zero.</param>
    /// <param name="quotient">The word to receive the quotient.</param>
    /// <returns>Whether the hint checked out; if not, nothing is written and the caller divides another way.</returns>
    /// <remarks>
    /// The executor gives the quotient and the remainder as a hint (<c>FCALL_UINT256_DIV</c>), and one <c>arith256</c>
    /// checks them: <c>q * b + r</c> must equal <paramref name="a"/> with a zero high half, and <c>r</c> must be below
    /// <paramref name="b"/>. Only the true pair passes. The JIT emits the hint in place, so with no call a handler keeps
    /// the registers it holds, where the library routine is a call. A hint that fails is not thrown on here, as a call
    /// to throw would give the handler a frame.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryDivide(ulong* a, ulong* b, ulong* quotient)
    {
        DivisionBlock* block = (DivisionBlock*)Unsafe.AsPointer(ref s_division);
        Debug.Assert(block->Product.A is not null, $"{nameof(SetUpDivision)} must run before the first division.");
        ulong* words = (ulong*)block;
        DivisionHint(a, b, words);
        block->Product.B = b;
        Accelerators.Arith256(&block->Product);
        // The quotient, the remainder, then the product's low and high halves.
        if (CompareWords(words + 8, a) != 0 || CompareWords(words + 12, (ulong*)&block->Zero) != 0 ||
            !IsRemainderBelow(words, b))
        {
            return false;
        }

        Unsafe.CopyBlock(quotient, words, 32);
        return true;
    }

    /// <summary>Computes the signed quotient <c>a / b</c>, rounded toward zero, into <paramref name="quotient"/>, which may alias either operand.</summary>
    /// <param name="a">The dividend, as two's complement.</param>
    /// <param name="b">The divisor, as two's complement, not zero.</param>
    /// <param name="quotient">The word to receive the quotient.</param>
    /// <returns>Whether the hint checked out; if not, nothing is written and the caller divides another way.</returns>
    /// <remarks>
    /// Divides the magnitudes as <see cref="TryDivide"/> does and negates the quotient when the signs differ. The
    /// overflowing case, -2^255 / -1, needs no test: the magnitude 2^255 negates to itself.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TrySignedDivide(ulong* a, ulong* b, ulong* quotient)
    {
        DivisionBlock* block = (DivisionBlock*)Unsafe.AsPointer(ref s_division);
        ulong* magnitudes = (ulong*)&block->Magnitudes;
        ulong* zero = (ulong*)&block->Zero;
        bool negativeDividend = (long)a[3] < 0;
        bool negativeDivisor = (long)b[3] < 0;
        if (negativeDividend)
        {
            U256Sub(zero, a, magnitudes);
            a = magnitudes;
        }

        if (negativeDivisor)
        {
            U256Sub(zero, b, magnitudes + 4);
            b = magnitudes + 4;
        }

        if (!TryDivide(a, b, quotient))
            return false;

        if (negativeDividend != negativeDivisor)
            U256Sub(zero, quotient, quotient);

        return true;
    }

    /// <summary>The hint's words and the <c>arith256</c> block that checks them, which only the divisor changes in.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DivisionBlock
    {
        public Words16 Words;
        public Accelerators.Arith256Parameters Product;
        public UInt256 Zero;

        /// <summary>The magnitudes of the negative operands of a signed division.</summary>
        public Words8 Magnitudes;
    }

    [InlineArray(8)]
    private struct Words8
    {
        private ulong _element;
    }

    // Written only through pointers: the hint's copy and the product's fields.
#pragma warning disable CS0649
    private static DivisionBlock s_division;
#pragma warning restore CS0649

    [InlineArray(16)]
    private struct Words16
    {
        private ulong _element;
    }

    /// <summary>Presets the product block of <see cref="TryDivide"/>; call once before the first division.</summary>
    /// <remarks>The paired handler table's build calls it, and every dispatch goes through that table.</remarks>
    public static void SetUpDivision()
    {
        DivisionBlock* block = (DivisionBlock*)Unsafe.AsPointer(ref s_division);
        ulong* words = (ulong*)block;
        block->Product.A = words;
        block->Product.C = words + 4;
        block->Product.Low = words + 8;
        block->Product.High = words + 12;
    }

    /// <summary>Whether the hint's remainder, the second of its words, is below <paramref name="b"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsRemainderBelow(ulong* words, ulong* b)
    {
        if (words[7] != b[3]) return words[7] < b[3];
        if (words[6] != b[2]) return words[6] < b[2];
        if (words[5] != b[1]) return words[5] < b[1];
        return words[4] < b[0];
    }

    // The JIT emits the hint in place: the two operands as the fcall's parameters, then one 64-byte input copy of the
    // quotient and the remainder to the third argument.
    [DllImport("*", EntryPoint = "zisk_division_hint"), SuppressGCTransition]
    private static extern void DivisionHint(ulong* a, ulong* b, ulong* quotientAndRemainder);

    /// <summary>Whether the 32-byte words at <paramref name="a"/> and <paramref name="b"/> are equal, by one DMA compare.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool AreEqualWords(ulong* a, ulong* b) => CompareWords(a, b) == 0;

    // The JIT emits one 32-byte DMA compare in place, which gives zero for equal words.
    [DllImport("*", EntryPoint = "zisk_compare_words"), SuppressGCTransition]
    private static extern nint CompareWords(ulong* a, ulong* b);
}
