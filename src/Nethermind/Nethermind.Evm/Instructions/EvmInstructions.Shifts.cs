// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;
using static System.Runtime.CompilerServices.Unsafe;

namespace Nethermind.Evm;

using Int256;

public static partial class EvmInstructions
{
    /// <summary>
    /// Interface for shift operations.
    /// Implementers define a shift operation that uses a shift amount (provided as a UInt256)
    /// to shift a second UInt256 value, returning the shifted result.
    /// </summary>
    internal interface IOpShift : IGasCost
    {
        /// <summary>
        /// The gas cost for executing a shift operation.
        /// </summary>
        static ulong IGasCost.GasCost => GasCostOf.VeryLow;

        /// <summary>
        /// Performs the shift operation.
        /// An amount of 256 or more (including any amount above 64 bits) yields zero.
        /// </summary>
        /// <remarks>The value operand and result may alias. A zero shift must preserve the value.</remarks>
        /// <param name="a">The shift amount.</param>
        /// <param name="b">The value to be shifted.</param>
        /// <param name="result">The resulting shifted value.</param>
        abstract static void Operation(in UInt256 a, in UInt256 b, out UInt256 result);
    }

    /// <summary>
    /// Executes a shift operation on the EVM stack using the specified <typeparamref name="TOpShift"/>.
    /// The operation pops the shift amount and the value to shift, unless the shift amount is 256 or more.
    /// In that case, the value operand is discarded and zero is pushed as the result.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpShift">The specific shift operation (e.g. left or right shift).</typeparam>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The gas state which is updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if the operation completes successfully;
    /// otherwise, <see cref="EvmExceptionType.StackUnderflow"/> if there are insufficient stack elements.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType InstructionShift<TGasPolicy, TOpShift, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpShift : struct, IOpShift
        where TTracingInst : struct, IFlag
    {
        // Deduct gas cost specific to the shift operation.
        if (!TGasPolicy.UpdateGas<TOpShift>(ref gas)) return EvmExceptionType.OutOfGas;

        return ShiftCore<TOpShift, TTracingInst, OnFlag>(ref stack);
    }

    /// <summary>Gas-free body of <see cref="InstructionShift{TGasPolicy, TOpShift, TTracingInst}"/>.</summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType ShiftCore<TOpShift, TTracingInst, TCheckDepth>(ref EvmStack stack)
        where TOpShift : struct, IOpShift
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) goto StackUnderflow;
        ref byte topRef = ref stack.Pop1Peek32BytesUnchecked();
        ref UInt256 a = ref As<byte, UInt256>(ref Add(ref topRef, EvmStack.WordSize));

        // Direct limb access avoids the full 256-bit vector compare the JIT emits for `a >= 256`.
        if (!a.IsUint64 || a.u0 >= 256)
        {
            EvmStack.WriteUInt256ToSlot(ref topRef, in UInt256.Zero);
            if (TTracingInst.IsActive) stack.ReportPushWord(ref topRef);
            return EvmExceptionType.None;
        }

        // Perform the shift operation using the specific implementation.
        if (a.u0 != 0)
        {
            ref UInt256 value = ref As<byte, UInt256>(ref topRef);
            TOpShift.Operation(in a, in value, out value);
        }
        if (TTracingInst.IsActive) stack.ReportPushWord(ref topRef);
        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Executes an arithmetic right shift (SAR) operation.
    /// Pops a shift amount and a value from the stack, interprets the value as signed,
    /// and performs an arithmetic right shift.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <param name="stack">The EVM stack used for operands and result storage.</param>
    /// <param name="gas">The gas state which is updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if successful; otherwise, <see cref="EvmExceptionType.StackUnderflow"/>
    /// if insufficient stack elements are available.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionSar<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        return SarCore<TTracingInst, OnFlag>(ref stack);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType SarCore<TTracingInst, TCheckDepth>(ref EvmStack stack)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) return EvmExceptionType.StackUnderflow;
        ref byte slot = ref stack.Pop1Peek32BytesUnchecked(out UInt256 shift);
        ref UInt256 value = ref As<byte, UInt256>(ref slot);
        if (!shift.IsUint64 || shift.u0 >= 256)
            value = (long)value.u3 < 0 ? UInt256.MaxValue : UInt256.Zero;
        else if (shift.u0 != 0)
        {
            ref Int256 signed = ref As<UInt256, Int256>(ref value);
            signed.RightShift((int)shift.u0, out signed);
        }
        if (TTracingInst.IsActive) stack.ReportPushWord(ref slot);
        return EvmExceptionType.None;
    }

    /// <summary>
    /// Implements a left shift operation.
    /// The shift amount is the first operand (256 or more yields zero), and the value is the second operand.
    /// </summary>
    internal struct OpShl : IOpShift
    {
        /// <summary>
        /// Performs a left shift: shifts <paramref name="b"/> left by the number of bits specified in <paramref name="a"/>.
        /// </summary>
        /// <param name="a">The shift amount; 256 or more yields zero.</param>
        /// <param name="b">The value to be shifted.</param>
        /// <param name="result">The result of the left shift operation.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
        {
            if (!a.IsUint64 || a.u0 >= 256)
            {
                result = default;
                return;
            }

            if (Avx2.IsSupported)
                ShiftLeftVector(in b, (int)a.u0, out result);
            else
                ShiftLeft(b.u0, b.u1, b.u2, b.u3, (int)a.u0, out result);
        }
    }

    /// <summary>
    /// Implements a right shift operation.
    /// The shift amount is the first operand (256 or more yields zero), and the value is the second operand.
    /// </summary>
    internal struct OpShr : IOpShift
    {
        /// <summary>
        /// Performs a logical right shift: shifts <paramref name="b"/> right by the number of bits specified in <paramref name="a"/>.
        /// </summary>
        /// <param name="a">The shift amount; 256 or more yields zero.</param>
        /// <param name="b">The value to be shifted.</param>
        /// <param name="result">The result of the right shift operation.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
        {
            if (!a.IsUint64 || a.u0 >= 256)
            {
                result = default;
                return;
            }

            if (Avx2.IsSupported)
                ShiftRightVector(in b, (int)a.u0, out result);
            else
                ShiftRight(b.u0, b.u1, b.u2, b.u3, (int)a.u0, out result);
        }
    }

    /// <summary>Logical left shift of a 256-bit value by <paramref name="shift"/> in [0, 255].</summary>
    /// <remarks>
    /// Limb 0 is the least significant. The limbs are shifted inline because <c>UInt256.LeftShift</c> reaches an
    /// out-of-line helper, and one call anywhere in an opcode handler makes the JIT save and restore the callee-saved
    /// registers on every execution of that handler (it does not shrink-wrap). The limbs arrive as values, so the
    /// result may be written to the slot they came from.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShiftLeft(ulong v0, ulong v1, ulong v2, ulong v3, int shift, out UInt256 result)
    {
        int words = shift >> 6;
        int bits = shift & 63;
        if (words == 1)
        {
            v3 = v2; v2 = v1; v1 = v0; v0 = 0;
        }
        else if (words == 2)
        {
            v3 = v1; v2 = v0; v1 = 0; v0 = 0;
        }
        else if (words == 3)
        {
            v3 = v0; v2 = 0; v1 = 0; v0 = 0;
        }

        if (bits != 0)
        {
            int carry = 64 - bits;
            v3 = (v3 << bits) | (v2 >> carry);
            v2 = (v2 << bits) | (v1 >> carry);
            v1 = (v1 << bits) | (v0 >> carry);
            v0 <<= bits;
        }

        result = new UInt256(v0, v1, v2, v3);
    }

    /// <summary>Logical right shift of a 256-bit value by <paramref name="shift"/> in [0, 255].</summary>
    /// <remarks>
    /// Limb 0 is the least significant. Inline for the same reason as <see cref="ShiftLeft"/>, and equally safe to
    /// write over the slot the limbs came from.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShiftRight(ulong v0, ulong v1, ulong v2, ulong v3, int shift, out UInt256 result)
    {
        int words = shift >> 6;
        int bits = shift & 63;
        if (words == 1)
        {
            v0 = v1; v1 = v2; v2 = v3; v3 = 0;
        }
        else if (words == 2)
        {
            v0 = v2; v1 = v3; v2 = 0; v3 = 0;
        }
        else if (words == 3)
        {
            v0 = v3; v1 = 0; v2 = 0; v3 = 0;
        }

        if (bits != 0)
        {
            int carry = 64 - bits;
            v0 = (v0 >> bits) | (v1 << carry);
            v1 = (v1 >> bits) | (v2 << carry);
            v2 = (v2 >> bits) | (v3 << carry);
            v3 >>= bits;
        }

        result = new UInt256(v0, v1, v2, v3);
    }

    /// <summary><see cref="ShiftLeft"/> on one 256-bit register.</summary>
    /// <remarks>
    /// The four limbs and their carries need more registers than the caller-saved ones, so the scalar form makes a
    /// handler save and restore callee-saved registers on every run; this form needs none. Lane i of
    /// <c>words</c> is limb i - shift/64 (zero below limb 0); <c>carries</c> is the same moved up one more limb.
    /// A count of 64 shifts a lane out entirely, which is what a zero bit count needs of the carries.
    /// The value is read whole before the result is written, so they may alias.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShiftLeftVector(in UInt256 value, int shift, out UInt256 result)
    {
        Vector256<uint> v = As<UInt256, Vector256<uint>>(ref AsRef(in value));
        Vector256<int> source = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7) - Vector256.Create((shift >> 6) << 1);
        Vector256<ulong> words = (Avx2.PermuteVar8x32(v, source.AsUInt32()) & ~Vector256.LessThan(source, Vector256<int>.Zero).AsUInt32()).AsUInt64();
        Vector256<ulong> carries = Avx2.Blend(Avx2.Permute4x64(words, 0b10_01_00_00).AsUInt32(), Vector256<uint>.Zero, 0b0000_0011).AsUInt64();
        int bits = shift & 63;
        SkipInit(out result);
        As<UInt256, Vector256<ulong>>(ref result) =
            Avx2.ShiftLeftLogical(words, Vector128.CreateScalar((ulong)bits)) | Avx2.ShiftRightLogical(carries, Vector128.CreateScalar((ulong)(64 - bits)));
    }

    /// <summary><see cref="ShiftRight"/> on one 256-bit register; see <see cref="ShiftLeftVector"/>.</summary>
    /// <remarks>Lane i of <c>words</c> is limb i + shift/64 (zero past limb 3).</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShiftRightVector(in UInt256 value, int shift, out UInt256 result)
    {
        Vector256<uint> v = As<UInt256, Vector256<uint>>(ref AsRef(in value));
        Vector256<int> source = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7) + Vector256.Create((shift >> 6) << 1);
        Vector256<ulong> words = (Avx2.PermuteVar8x32(v, source.AsUInt32()) & Vector256.LessThan(source, Vector256.Create(8)).AsUInt32()).AsUInt64();
        Vector256<ulong> carries = Avx2.Blend(Avx2.Permute4x64(words, 0b11_11_10_01).AsUInt32(), Vector256<uint>.Zero, 0b1100_0000).AsUInt64();
        int bits = shift & 63;
        SkipInit(out result);
        As<UInt256, Vector256<ulong>>(ref result) =
            Avx2.ShiftRightLogical(words, Vector128.CreateScalar((ulong)bits)) | Avx2.ShiftLeftLogical(carries, Vector128.CreateScalar((ulong)(64 - bits)));
    }
}
