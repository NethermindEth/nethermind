// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;

namespace Nethermind.Zkvm.Abstractions;

public static partial class Accelerators
{
    /// <summary>
    /// Computes <c>(a * b) mod 2^256</c>.
    /// </summary>
    /// <param name="result">The buffer to receive the result.</param>
    /// <param name="a">The multiplicand.</param>
    /// <param name="b">The multiplier.</param>
    /// <remarks>
    /// One instruction of OpenVM's bigint extension. Every argument points to a 256-bit integer stored as four
    /// 64-bit limbs, least significant first. Unchecked for hot paths: the caller guarantees 32 bytes at each
    /// pointer, 8-byte aligned. Both operands are read before the result is written, so
    /// <paramref name="result"/> may alias either.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256Mul(ulong* result, ulong* a, ulong* b) => zkvm_u256_mul(result, a, b);

    /// <summary>Computes <c>(a + b) mod 2^256</c>.</summary>
    /// <remarks>One instruction of OpenVM's bigint extension, with the contract of <see cref="UInt256Mul"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256Add(ulong* result, ulong* a, ulong* b) => zkvm_u256_add(result, a, b);

    /// <summary>Computes <c>(a - b) mod 2^256</c>.</summary>
    /// <remarks>One instruction of OpenVM's bigint extension, with the contract of <see cref="UInt256Mul"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256Sub(ulong* result, ulong* a, ulong* b) => zkvm_u256_sub(result, a, b);

    /// <summary>Computes <c>a</c> shifted left by <c>b</c>, which must be below 256.</summary>
    /// <remarks>One instruction of OpenVM's bigint extension, with the contract of <see cref="UInt256Mul"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256ShiftLeft(ulong* result, ulong* a, ulong* b) => zkvm_u256_sll(result, a, b);

    /// <summary>Computes <c>a</c> shifted right by <c>b</c>, which must be below 256, filling with zeros.</summary>
    /// <remarks>One instruction of OpenVM's bigint extension, with the contract of <see cref="UInt256Mul"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256ShiftRight(ulong* result, ulong* a, ulong* b) => zkvm_u256_srl(result, a, b);

    /// <summary>Computes <c>a</c> shifted right by <c>b</c>, which must be below 256, filling with the sign bit.</summary>
    /// <remarks>One instruction of OpenVM's bigint extension, with the contract of <see cref="UInt256Mul"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256ShiftRightArithmetic(ulong* result, ulong* a, ulong* b) => zkvm_u256_sra(result, a, b);

    /// <summary>Writes 1 if <c>a &lt; b</c> as two's complement integers, else 0, as a 256-bit integer.</summary>
    /// <remarks>One instruction of OpenVM's bigint extension, with the contract of <see cref="UInt256Mul"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256LessThanSigned(ulong* result, ulong* a, ulong* b) => zkvm_u256_slt(result, a, b);

    /// <summary>Writes 1 if <c>a &lt; b</c> as unsigned integers, else 0, as a 256-bit integer.</summary>
    /// <remarks>One instruction of OpenVM's bigint extension, with the contract of <see cref="UInt256Mul"/>.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void UInt256LessThan(ulong* result, ulong* a, ulong* b) => zkvm_u256_sltu(result, a, b);

    /// <summary>
    /// XORs <paramref name="len"/> bytes of <paramref name="input"/> into the Keccak-f[1600] state <paramref name="buffer"/>.
    /// </summary>
    /// <param name="buffer">The 25-lane state.</param>
    /// <param name="input">The bytes to absorb.</param>
    /// <param name="len">The number of bytes, at most the 136-byte rate: a longer run executes but fails to prove.</param>
    /// <remarks>
    /// One instruction of OpenVM's Keccak extension, the absorb step of a sponge without the permutation.
    /// Unchecked for hot paths: the caller guarantees both pointers are 8-byte aligned and hold
    /// <paramref name="len"/> bytes.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void KeccakXorin(ulong* buffer, byte* input, nuint len) => zkvm_keccak_xorin(buffer, input, len);

    /// <summary>
    /// Performs the SHA-256 compression function on a state and one 64-byte block.
    /// </summary>
    /// <param name="state">The eight 32-bit state words, as four 64-bit lanes with the lower-indexed word in the low half.</param>
    /// <param name="input">The message block, as its 64 bytes in order.</param>
    /// <param name="output">The buffer to receive the new state, in the layout of <paramref name="state"/>; it may alias <paramref name="state"/>.</param>
    /// <remarks>
    /// One instruction of OpenVM's SHA-2 extension. Every pointer must be 8-byte aligned. Padding the message is
    /// up to the caller.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe void OpenVMSha256Compress(ulong* state, ulong* input, ulong* output) => zkvm_sha256_compress(state, input, output);
}
