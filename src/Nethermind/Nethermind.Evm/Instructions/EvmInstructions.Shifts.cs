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
        ref UInt256 value = ref As<byte, UInt256>(ref topRef);
        TOpShift.Operation(in a, in value, out value);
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
        Shift(in shift, in value, Instruction.SAR, out value);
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
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result) =>
            Shift(in a, in b, Instruction.SHL, out result);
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
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result) =>
            Shift(in a, in b, Instruction.SHR, out result);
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
        if ((shift & 128) != 0)
        {
            v3 = v1; v2 = v0; v1 = 0; v0 = 0;
        }
        if ((shift & 64) != 0)
        {
            v3 = v2; v2 = v1; v1 = v0; v0 = 0;
        }

        if ((shift & 63) != 0)
        {
            int carry = -shift; // A 64-bit shift masks the count to six bits.
            v3 = (v3 << shift) | (v2 >> carry);
            v2 = (v2 << shift) | (v1 >> carry);
            v1 = (v1 << shift) | (v0 >> carry);
            v0 <<= shift;
        }

        result = new UInt256(v0, v1, v2, v3);
    }

    /// <summary>Right shift of a 256-bit value by <paramref name="shift"/> in [0, 255].</summary>
    /// <remarks>
    /// Limb 0 is the least significant. Inline for the same reason as <see cref="ShiftLeft"/>, and equally safe to
    /// write over the slot the limbs came from.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShiftRight(ulong v0, ulong v1, ulong v2, ulong v3, int shift, bool signed, out UInt256 result)
    {
        ulong fill = signed ? (ulong)((long)v3 >> 63) : 0;
        if ((shift & 128) != 0)
        {
            v0 = v2; v1 = v3; v2 = fill; v3 = fill;
        }
        if ((shift & 64) != 0)
        {
            v0 = v1; v1 = v2; v2 = v3; v3 = fill;
        }

        if ((shift & 63) != 0)
        {
            int carry = -shift; // A 64-bit shift masks the count to six bits.
            v0 = (v0 >> shift) | (v1 << carry);
            v1 = (v1 >> shift) | (v2 << carry);
            v2 = (v2 >> shift) | (v3 << carry);
            v3 = signed ? (ulong)((long)v3 >> shift) : v3 >> shift;
        }

        result = new UInt256(v0, v1, v2, v3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Shift(in UInt256 shift, in UInt256 value, Instruction op, out UInt256 result)
    {
        if (Avx2.IsSupported)
        {
            Vector256<ulong> shifted = ShiftVector(
                BitCast<UInt256, Vector256<ulong>>(value), BitCast<UInt256, Vector256<ulong>>(shift), op);
            result = BitCast<Vector256<ulong>, UInt256>(shifted);
            return;
        }

        ulong amount = shift.u0;
        if (((amount >> 8) | shift.u1 | shift.u2 | shift.u3) == 0)
        {
            if (op == Instruction.SHL)
                ShiftLeft(value.u0, value.u1, value.u2, value.u3, (int)amount, out result);
            else
                ShiftRight(value.u0, value.u1, value.u2, value.u3, (int)amount, op == Instruction.SAR, out result);
            return;
        }

        ulong fill = op == Instruction.SAR ? (ulong)((long)value.u3 >> 63) : 0;
        result = new UInt256(fill, fill, fill, fill);
    }

    /// <summary>Applies a logical shift with a known one-byte amount.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ShiftLogical(ref UInt256 value, byte amount, bool left)
    {
        if (Avx2.IsSupported)
        {
            Vector256<ulong> shifted = ShiftVector(BitCast<UInt256, Vector256<ulong>>(value),
                Vector256.CreateScalar((ulong)amount), left ? Instruction.SHL : Instruction.SHR, checkRange: false);
            value = BitCast<Vector256<ulong>, UInt256>(shifted);
        }
        else if (left)
            ShiftLeft(value.u0, value.u1, value.u2, value.u3, amount, out value);
        else
            ShiftRight(value.u0, value.u1, value.u2, value.u3, amount, false, out value);
    }

    /// <summary>Shifts the word one slot above <paramref name="slot"/> right logically by <paramref name="amount"/> in [0, 255] into <paramref name="slot"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void ShiftRightLogicalNeighbor(ref byte slot, byte amount)
    {
        if (Avx2.IsSupported)
        {
            Vector256<ulong> shifted = ShiftVector(Vector256.LoadUnsafe(ref As<byte, ulong>(ref slot), 4),
                Vector256.CreateScalar((ulong)amount), Instruction.SHR, checkRange: false);
            shifted.AsByte().StoreUnsafe(ref slot);
        }
        else
        {
            ref readonly UInt256 val = ref Add(ref As<byte, UInt256>(ref slot), 1);
            ShiftRight(val.u0, val.u1, val.u2, val.u3, amount, signed: false, out UInt256 result);
            EvmStack.WriteUInt256ToSlot(ref slot, in result);
        }
    }

    /// <summary>Shifts four limbs together, using the neighboring limb for bits that cross a word boundary.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> ShiftVector(Vector256<ulong> value, Vector256<ulong> shift, Instruction op, bool checkRange = true)
    {
        bool left = op == Instruction.SHL;
        Vector256<ulong> fill = op == Instruction.SAR
            ? Avx2.Permute4x64(
                (Avx512F.VL.IsSupported
                    ? Avx512F.VL.ShiftRightArithmetic(value.AsInt64(), 63)
                    : Avx2.CompareGreaterThan(Vector256<long>.Zero, value.AsInt64())).AsUInt64(),
                0xff)
            : Vector256<ulong>.Zero;
        if (checkRange && !Avx.TestZ(shift, ~Vector256.CreateScalar(255UL))) return fill;

        Vector256<ulong> main;
        Vector256<ulong> adjacent;
        if (Avx512F.VL.IsSupported)
        {
            // The low three index bits select a limb from value (0..3) or fill (4..7).
            // Subtracting for SHL wraps negative indices into the fill half.
            Vector256<ulong> words = Avx2.BroadcastScalarToVector256(shift.GetLower()) >> 6;
            Vector256<ulong> indices = left ? Vector256<ulong>.Indices - words : Vector256<ulong>.Indices + words;
            main = Avx512F.VL.PermuteVar4x64x2(value, indices, fill);
            adjacent = left ? Avx512F.VL.AlignRight64(main, fill, 3) : Avx512F.VL.AlignRight64(fill, main, 1);
        }
        else
        {
            // AVX2 permutes pairs of 32-bit lanes. Replace wrapped lanes with zero or sign bits.
            Vector256<int> offset = Avx2.BroadcastScalarToVector256(shift.GetLower().AsInt32()) >> 6;
            offset <<= 1;
            Vector256<int> indices = left ? Vector256<int>.Indices - offset : Vector256<int>.Indices + offset;
            Vector256<int> invalid = left ? indices >> 31 : Avx2.CompareGreaterThan(indices, Vector256.Create(7));
            Vector256<int> words = Avx2.PermuteVar8x32(value.AsInt32(), indices);
            main = op == Instruction.SAR
                ? Avx2.BlendVariable(words, fill.AsInt32(), invalid).AsUInt64()
                : Avx2.AndNot(invalid, words).AsUInt64();
            adjacent = left
                ? Avx2.Blend(Avx2.Permute4x64(main, 0x90).AsUInt32(), fill.AsUInt32(), 0x03).AsUInt64()
                : Avx2.Blend(Avx2.Permute4x64(main, 0xf9).AsUInt32(), fill.AsUInt32(), 0xc0).AsUInt64();
        }

        // A vector shift by 64 produces zero, so exact limb shifts take no carry from the adjacent limb.
        // The six-bit complement plus one gives 64 - count independently of the main shift.
        Vector128<ulong> mask = Vector128.Create(63UL);
        Vector128<ulong> count = shift.GetLower() & mask;
        Vector128<ulong> carry = Vector128.AndNot(mask, shift.GetLower()) + Vector128<ulong>.One;
        return left
            ? Avx2.ShiftLeftLogical(main, count) | Avx2.ShiftRightLogical(adjacent, carry)
            : Avx2.ShiftRightLogical(main, count) | Avx2.ShiftLeftLogical(adjacent, carry);
    }
}
