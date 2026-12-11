// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.GmpBindings;

namespace Nethermind.Evm.Precompiles;

public unsafe partial class ModExpPrecompile
{
    /// <summary>
    /// The largest operand, in bytes, computed with the per-thread GMP scratch. Larger operands use
    /// short-lived integers, so that a single large input does not keep a large buffer alive on the thread.
    /// </summary>
    private const uint ScratchMaxOperandBytes = 128;

    [ThreadStatic]
    private static GmpScratch? _scratch;

    public static Address Address { get; } = Address.FromNumber(5);

    public partial Result<byte[]> Run(ReadOnlyMemory<byte> inputData, IReleaseSpec releaseSpec)
    {
        if (!TryPrepareInput(
            inputData,
            releaseSpec,
            out ReadOnlySpan<byte> inputSpan,
            out uint baseLength,
            out uint expLength,
            out uint modulusLength,
            out Result<byte[]> errorOrEmpty))
        {
            return errorOrEmpty;
        }

        ulong expOffset = 96UL + baseLength;
        ulong modulusOffset = expOffset + expLength;
        uint expStart = expOffset > uint.MaxValue ? uint.MaxValue : (uint)expOffset;
        uint modulusStart = modulusOffset > uint.MaxValue ? uint.MaxValue : (uint)modulusOffset;

        // Contracts invert field elements as base^(p - 2) mod p; for well-known primes an inversion gives the same result far faster
        if (modulusLength == PrimeFieldInverse.Size && expLength == PrimeFieldInverse.Size && baseLength <= PrimeFieldInverse.Size &&
            PrimeFieldInverse.TryInvert(
                inputSpan.SliceWithZeroPaddingEmptyOnError(96U, baseLength),
                inputSpan.SliceWithZeroPaddingEmptyOnError(expStart, expLength),
                inputSpan.SliceWithZeroPaddingEmptyOnError(modulusStart, modulusLength),
                out byte[]? inverse))
        {
            return inverse;
        }

        if (baseLength <= ScratchMaxOperandBytes && expLength <= ScratchMaxOperandBytes && modulusLength <= ScratchMaxOperandBytes)
            return RunWithScratch(inputSpan, baseLength, expLength, modulusLength, expStart, modulusStart);

        using mpz_t modulusInt = mpz_t.Create();

        ReadOnlySpan<byte> modulusDataSpan = inputSpan.SliceWithZeroPaddingEmptyOnError(modulusStart, modulusLength);

        if (modulusDataSpan.Length > 0)
        {
            fixed (byte* modulusData = &MemoryMarshal.GetReference(modulusDataSpan))
                Gmp.mpz_import(modulusInt, modulusLength, 1, 1, 1, nuint.Zero, modulusData);
        }

        if (Gmp.mpz_sgn(modulusInt) == 0)
            return new byte[modulusLength];

        using mpz_t baseInt = mpz_t.Create();
        using mpz_t expInt = mpz_t.Create();
        using mpz_t powmResult = mpz_t.Create();

        ReadOnlySpan<byte> baseDataSpan = inputSpan.SliceWithZeroPaddingEmptyOnError(96U, baseLength);

        if (baseDataSpan.Length > 0)
        {
            fixed (byte* baseData = &MemoryMarshal.GetReference(baseDataSpan))
                Gmp.mpz_import(baseInt, baseLength, 1, 1, 1, nuint.Zero, baseData);
        }

        ReadOnlySpan<byte> expDataSpan = inputSpan.SliceWithZeroPaddingEmptyOnError(expStart, expLength);

        if (expDataSpan.Length > 0)
        {
            fixed (byte* expData = &MemoryMarshal.GetReference(expDataSpan))
                Gmp.mpz_import(expInt, expLength, 1, 1, 1, nuint.Zero, expData);
        }

        // Reduce the base before exponentiating. EIP-198 leaves the result unchanged, but a base that
        // falls to 0 or 1 makes the whole ladder constant, and the adversarial vectors in the execution-spec
        // benchmark suite are exactly that shape: the base is either equal to the modulus or one above it.
        Gmp.mpz_mod(baseInt, baseInt, modulusInt);

        if (Gmp.mpz_cmp_ui(baseInt, 1) <= 0 && Gmp.mpz_sgn(expInt) != 0)
        {
            byte[] trivial = new byte[modulusLength];
            // A reduced base of 1 raises to 1, which the modulus cannot be here since it would have reduced to 0.
            if (Gmp.mpz_sgn(baseInt) != 0)
                trivial[modulusLength - 1] = 1;
            return trivial;
        }

        Gmp.mpz_powm(powmResult, baseInt, expInt, modulusInt);

        nint powmResultLen = (nint)(Gmp.mpz_sizeinbase(powmResult, 2) + 7) / 8;
        nint offset = (int)modulusLength - powmResultLen;

        byte[] result = new byte[modulusLength];
        fixed (byte* ptr = &MemoryMarshal.GetArrayDataReference(result))
            Gmp.mpz_export(ptr + offset, out _, 1, 1, 1, nuint.Zero, powmResult);

        return result;
    }

    /// <remarks>
    /// Kept out of <see cref="Run"/> so that the path for large operands compiles the same as before the scratch was added.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte[] RunWithScratch(ReadOnlySpan<byte> inputSpan, uint baseLength, uint expLength, uint modulusLength, uint expStart, uint modulusStart)
    {
        GmpScratch scratch = _scratch ??= new GmpScratch();
        return Compute(
            inputSpan.SliceWithZeroPaddingEmptyOnError(96U, baseLength),
            inputSpan.SliceWithZeroPaddingEmptyOnError(expStart, expLength),
            inputSpan.SliceWithZeroPaddingEmptyOnError(modulusStart, modulusLength),
            modulusLength, scratch.Base, scratch.Exp, scratch.Modulus, scratch.Result);
    }

    private static byte[] Compute(
        ReadOnlySpan<byte> baseDataSpan,
        ReadOnlySpan<byte> expDataSpan,
        ReadOnlySpan<byte> modulusDataSpan,
        uint modulusLength,
        in mpz_t baseInt,
        in mpz_t expInt,
        in mpz_t modulusInt,
        in mpz_t powmResult)
    {
        Import(modulusInt, modulusDataSpan);

        if (Gmp.mpz_sgn(modulusInt) == 0)
            return new byte[modulusLength];

        Import(baseInt, baseDataSpan);
        Import(expInt, expDataSpan);

        // Reduce the base before exponentiating. EIP-198 leaves the result unchanged, but a base that
        // falls to 0 or 1 makes the whole ladder constant, and the adversarial vectors in the execution-spec
        // benchmark suite are exactly that shape: the base is either equal to the modulus or one above it.
        Gmp.mpz_mod(baseInt, baseInt, modulusInt);

        if (Gmp.mpz_cmp_ui(baseInt, 1) <= 0 && Gmp.mpz_sgn(expInt) != 0)
        {
            byte[] trivial = new byte[modulusLength];
            // A reduced base of 1 raises to 1, which the modulus cannot be here since it would have reduced to 0.
            if (Gmp.mpz_sgn(baseInt) != 0)
                trivial[modulusLength - 1] = 1;
            return trivial;
        }

        Gmp.mpz_powm(powmResult, baseInt, expInt, modulusInt);

        nint powmResultLen = (nint)(Gmp.mpz_sizeinbase(powmResult, 2) + 7) / 8;
        nint offset = (int)modulusLength - powmResultLen;

        byte[] result = new byte[modulusLength];
        fixed (byte* ptr = &MemoryMarshal.GetArrayDataReference(result))
            Gmp.mpz_export(ptr + offset, out _, 1, 1, 1, nuint.Zero, powmResult);

        return result;
    }

    /// <remarks>
    /// Sets an empty span to zero explicitly, as the target may hold a value from an earlier call.
    /// </remarks>
    private static void Import(in mpz_t target, ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            Gmp.mpz_set_ui(target, nuint.Zero);
            return;
        }

        fixed (byte* ptr = &MemoryMarshal.GetReference(data))
            Gmp.mpz_import(target, (nuint)data.Length, 1, 1, 1, nuint.Zero, ptr);
    }

    /// <summary>
    /// Per-thread GMP integers reused across calls, to avoid <c>mpz_init</c>/<c>mpz_clear</c> on each call.
    /// </summary>
    /// <remarks>
    /// Only the owning thread references an instance, so the finalizer runs after that thread has exited
    /// and cannot race with a computation.
    /// </remarks>
    private sealed class GmpScratch
    {
        private MpzStorage _base;
        private MpzStorage _exp;
        private MpzStorage _modulus;
        private MpzStorage _result;

        public GmpScratch()
        {
            Gmp.mpz_init(Base);
            Gmp.mpz_init(Exp);
            Gmp.mpz_init(Modulus);
            Gmp.mpz_init(Result);
        }

        ~GmpScratch()
        {
            Gmp.mpz_clear(Base);
            Gmp.mpz_clear(Exp);
            Gmp.mpz_clear(Modulus);
            Gmp.mpz_clear(Result);
        }

        public ref mpz_t Base => ref Unsafe.As<MpzStorage, mpz_t>(ref _base);
        public ref mpz_t Exp => ref Unsafe.As<MpzStorage, mpz_t>(ref _exp);
        public ref mpz_t Modulus => ref Unsafe.As<MpzStorage, mpz_t>(ref _modulus);
        public ref mpz_t Result => ref Unsafe.As<MpzStorage, mpz_t>(ref _result);
    }

    /// <summary>
    /// Heap-storable mirror of the <see cref="mpz_t"/> layout, which as a ref struct cannot be a class field.
    /// </summary>
    /// <remarks>
    /// The fields must match <c>__mpz_struct</c> (<c>int _mp_alloc</c>, <c>int _mp_size</c>, <c>mp_limb_t* _mp_d</c>),
    /// as <see cref="GmpScratch"/> reinterprets this struct as <see cref="mpz_t"/>.
    /// </remarks>
    [StructLayout(LayoutKind.Sequential)]
    private struct MpzStorage
    {
        private int _alloc;
        private int _size;
        private nint _limbs;
    }
}
