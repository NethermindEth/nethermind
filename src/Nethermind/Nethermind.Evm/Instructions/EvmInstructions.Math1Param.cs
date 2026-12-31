// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Evm.GasPolicy;
using static System.Runtime.CompilerServices.Unsafe;

namespace Nethermind.Evm;

public static partial class EvmInstructions
{
    /// <summary>
    /// Interface for single-parameter mathematical operations on 256‐bit vectors.
    /// Implementations provide a specific operation that takes one 256‐bit operand and returns a 256‐bit result.
    /// </summary>
    public interface IOpMath1Param : IGasCost
    {
        /// <summary>
        /// The gas cost for executing the operation.
        /// </summary>
        static ulong IGasCost.GasCost => GasCostOf.VeryLow;

        /// <summary>
        /// Executes the operation on the provided 256‐bit operand.
        /// </summary>
        /// <param name="value">The input 256‐bit vector.</param>
        /// <returns>The result of the operation as a 256‐bit vector.</returns>
        abstract static EvmWord Operation(EvmWord value);
    }

    /// <summary>
    /// Executes a single-parameter mathematical operation on the top element of the EVM stack.
    /// The operation is defined by the generic parameter <typeparamref name="TOpMath"/>,
    /// which implements <see cref="IOpMath1Param"/>.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpMath">A struct implementing <see cref="IOpMath1Param"/> for the specific math operation.</typeparam>
    /// <typeparam name="TTracingInst">A compile-time flag indicating whether instruction tracing is active.</typeparam>
    /// <param name="_">An unused virtual machine instance.</param>
    /// <param name="stack">The EVM stack from which the operand is read and where the result is written.</param>
    /// <param name="gas">Reference to the gas state, updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if the operation completes successfully; otherwise,
    /// <see cref="EvmExceptionType.StackUnderflow"/> if the stack is empty.
    /// </returns>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionMath1Param<TGasPolicy, TOpMath, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> _)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpMath : struct, IOpMath1Param
        where TTracingInst : struct, IFlag
    {
        // Deduct the gas cost associated with the math operation.
        if (!TGasPolicy.UpdateGas<TOpMath>(ref gas)) return EvmExceptionType.OutOfGas;

        return Math1ParamCore<TOpMath, TTracingInst, OnFlag>(ref stack);
    }

    /// <summary>Gas-free body of <see cref="InstructionMath1Param{TGasPolicy, TOpMath, TTracingInst}"/>.</summary>
    /// <remarks>When <typeparamref name="TCheckDepth"/> is inactive, the caller must have verified at least 1 stack item.</remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType Math1ParamCore<TOpMath, TTracingInst, TCheckDepth>(ref EvmStack stack)
        where TOpMath : struct, IOpMath1Param
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        // Folding a word down to a scalar through an EvmWord value makes the operand address-taken, so
        // targets with no 256-bit register home it on the frame and read it back limb by limb. Test the
        // slot where it lies instead.
        if (!Vector256.IsHardwareAccelerated && typeof(TOpMath) == typeof(OpIsZero))
        {
            if (TCheckDepth.IsActive && !stack.EnsureDepth(1))
                return EvmExceptionType.StackUnderflow;

            ref byte slot = ref stack.PeekBytesByRefUnchecked();
            EvmStack.WriteSmallWordToSlot(ref slot, EvmStack.IsSlotZero(ref slot) ? 1UL : 0UL);
            if (TTracingInst.IsActive) stack.ReportPushWord(ref slot);
            return EvmExceptionType.None;
        }

        if (!Vector128.IsHardwareAccelerated && typeof(TOpMath) == typeof(OpNot))
        {
            if (TCheckDepth.IsActive && !stack.EnsureDepth(1))
                return EvmExceptionType.StackUnderflow;

            ref byte valueBytes = ref stack.PeekBytesByRefUnchecked();

            ref ulong value = ref As<byte, ulong>(ref valueBytes);
            value = ~value;
            Add(ref value, 1) = ~Add(ref value, 1);
            Add(ref value, 2) = ~Add(ref value, 2);
            Add(ref value, 3) = ~Add(ref value, 3);
            if (TTracingInst.IsActive) stack.ReportPushWord(ref valueBytes);
            return EvmExceptionType.None;
        }

        // Peek at the top element of the stack without removing it.
        // This avoids an unnecessary pop/push sequence.
        if (TCheckDepth.IsActive && !stack.EnsureDepth(1)) goto StackUnderflow;
        ref byte bytesRef = ref stack.PeekBytesByRefUnchecked();

        // Read a 256-bit value from unaligned memory on the stack.
        EvmWord result = TOpMath.Operation(ReadUnaligned<EvmWord>(ref bytesRef));

        // Write the computed result directly back to the stack slot.
        WriteUnaligned(ref bytesRef, result);
        if (TTracingInst.IsActive) stack.ReportPushWord(ref bytesRef);

        return EvmExceptionType.None;
        // Label for error handling when the stack does not have the required element.
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Implements the bitwise NOT operation.
    /// Computes the ones' complement of the input 256‐bit vector.
    /// </summary>
    public struct OpNot : IOpMath1Param
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmWord Operation(EvmWord value) => Vector256.OnesComplement(value);
    }

    /// <summary>
    /// Implements the ISZERO operation.
    /// Compares the input 256‐bit vector to zero and returns a predefined marker if the value is zero;
    /// otherwise, returns a zero vector.
    /// </summary>
    public struct OpIsZero : IOpMath1Param
    {
        /// <remarks>Reached only where a 256-bit register exists; otherwise ISZERO never builds a value.</remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static EvmWord Operation(EvmWord value) => value == default ? OpBitwiseEq.One : default;
    }

    /// <summary>
    /// Implements the CLZ opcode (EIP-7939): counts the leading zero bits of the word on the stack.
    /// </summary>
    /// <remarks>
    /// The count is read and written through the stack slot on every target. Passing the word by value
    /// would make it address-taken, which on the 256-bit path homed it on the frame, called the counter
    /// out of line to index its first non-zero byte, and reassembled the result through the frame again.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType CountLeadingZerosCore<TTracingInst, TCheckDepth>(ref EvmStack stack)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        if (TCheckDepth.IsActive && !stack.EnsureDepth(1))
            return EvmExceptionType.StackUnderflow;

        ref byte slot = ref stack.PeekBytesByRefUnchecked();
        // The counter already answers 256 for a zero word, so no special case is needed for it.
        ulong count = (ulong)CountLeadingZeroBitsOfLimbs(ref slot);
        EvmStack.WriteSmallWordToSlot(ref slot, count);
        if (TTracingInst.IsActive) stack.ReportPushWord(ref slot);
        return EvmExceptionType.None;
    }

    /// <summary>
    /// Implements the BYTE opcode.
    /// Extracts a byte from a 256-bit word at the position specified by the stack.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionByte<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        return ByteCore<TTracingInst, OnFlag>(ref stack);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType ByteCore<TTracingInst, TCheckDepth>(ref EvmStack stack)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) return EvmExceptionType.StackUnderflow;
        ref byte topRef = ref stack.Pop1Peek32BytesUnchecked();

        ref ulong position = ref As<byte, ulong>(ref Add(ref topRef, EvmStack.WordSize));
        // Limb layout: the index is limb 0, and big-endian byte `index` is slot byte `31 - index`.
        // Test all 256 bits unsigned so any index >= 32 (including bit 63 set) yields zero.
        bool inRange = Vector256.IsHardwareAccelerated
            ? (Vector256.LoadUnsafe(ref position) & ~Vector256.CreateScalar(31UL)) == Vector256<ulong>.Zero
            : ((position >> 5) | Add(ref position, 1) | Add(ref position, 2) | Add(ref position, 3)) == 0;
        ulong selected = inRange
            ? Add(ref topRef, EvmStack.WordSize - 1 - (nint)position)
            : 0UL;
        EvmStack.WriteSmallWordToSlot(ref topRef, selected);

        if (TTracingInst.IsActive) stack.ReportPushWord(ref topRef);
        return EvmExceptionType.None;
    }

    /// <summary>
    /// Implements the SIGNEXTEND opcode.
    /// Performs sign extension on a 256-bit integer in-place based on a specified byte index.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TTracingInst">A compile-time flag indicating whether instruction tracing is active.</typeparam>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionSignExtend<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<LowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        return SignExtendCore<TTracingInst, OnFlag>(ref stack);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType SignExtendCore<TTracingInst, TCheckDepth>(ref EvmStack stack)
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        // The index and the word it applies to are adjacent, so one depth check covers both.
        if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) return EvmExceptionType.StackUnderflow;
        ref byte bytesRef = ref stack.Pop1Peek32BytesUnchecked();

        // Limb layout: the index is limb 0; big-endian byte `31 - index` is slot byte `index`, which
        // carries the sign, and every byte above it takes the fill. Position 31 shifts by 0 and leaves
        // no limb above limb 3, so testing <= 31 with a power-of-two mask preserves the word unchanged.
        ref ulong index = ref As<byte, ulong>(ref Add(ref bytesRef, EvmStack.WordSize));
        bool inRange = Vector256.IsHardwareAccelerated
            ? (Vector256.LoadUnsafe(ref index) & ~Vector256.CreateScalar(31UL)) == Vector256<ulong>.Zero
            : ((index >> 5) | Add(ref index, 1) | Add(ref index, 2) | Add(ref index, 3)) == 0;
        if (!inRange)
        {
            if (TTracingInst.IsActive) stack.ReportPushWord(ref bytesRef);
            return EvmExceptionType.None;
        }

        ulong position = index;
        if (!Vector128.IsHardwareAccelerated && position == EvmStack.WordSize - 1)
        {
            if (TTracingInst.IsActive) stack.ReportPushWord(ref bytesRef);
            return EvmExceptionType.None;
        }

        long limbIndex = (long)(position >> 3);
        ref byte limb = ref Add(ref bytesRef, (nint)(position & ~(sizeof(ulong) - 1UL)));
        int shift = (int)(~position & (sizeof(ulong) - 1UL)) << 3;
        long extended = (ReadUnaligned<long>(ref limb) << shift) >> shift;
        long fill = extended >> 63;

        if (Vector256.IsHardwareAccelerated)
        {
            Vector256<long> orig = Vector256.LoadUnsafe(ref As<byte, long>(ref bytesRef));
            Vector256<long> idx = Vector256.Create(limbIndex);
            Vector256<long> lanes = Vector256.Create(0L, 1L, 2L, 3L);
            Vector256<long> res = Vector256.ConditionalSelect(
                Vector256.Equals(lanes, idx),
                Vector256.Create(extended),
                Vector256.ConditionalSelect(Vector256.GreaterThan(lanes, idx), Vector256.Create(fill), orig));
            res.AsByte().StoreUnsafe(ref bytesRef);
        }
        else if (Vector128.IsHardwareAccelerated)
        {
            ref long word = ref As<byte, long>(ref bytesRef);
            Vector128<long> idx = Vector128.Create(limbIndex);
            Vector128<long> extVec = Vector128.Create(extended);
            Vector128<long> fillVec = Vector128.Create(fill);
            Vector128<long> loLanes = Vector128.Create(0L, 1L);
            Vector128<long> hiLanes = Vector128.Create(2L, 3L);
            Vector128<long> lo = Vector128.ConditionalSelect(
                Vector128.Equals(loLanes, idx),
                extVec,
                Vector128.ConditionalSelect(Vector128.GreaterThan(loLanes, idx), fillVec, Vector128.LoadUnsafe(ref word)));
            Vector128<long> hi = Vector128.ConditionalSelect(
                Vector128.Equals(hiLanes, idx),
                extVec,
                Vector128.ConditionalSelect(Vector128.GreaterThan(hiLanes, idx), fillVec, Vector128.LoadUnsafe(ref word, 2)));
            lo.AsByte().StoreUnsafe(ref bytesRef);
            hi.AsByte().StoreUnsafe(ref bytesRef, 16);
        }
        else
        {
            WriteUnaligned(ref limb, extended);
            ref long word = ref As<byte, long>(ref bytesRef);
            if (position < 16)
            {
                if (position < 8) Add(ref word, 1) = fill;
                Add(ref word, 2) = fill;
                Add(ref word, 3) = fill;
            }
            else if (position < 24)
            {
                Add(ref word, 3) = fill;
            }
        }

        if (TTracingInst.IsActive) stack.ReportPushWord(ref bytesRef);
        return EvmExceptionType.None;
    }

    /// <summary>Leading zero bits of a word in UInt256 limb layout: limb 3 is the most significant.</summary>
    /// <remarks>
    /// Scalar on every target. A vector form exists - compare against zero, take the mask, index the
    /// first non-zero limb - but its dependency chain runs through a mask extraction, and measured
    /// against this chain it lost on every word distribution: 21% on uniformly random magnitudes, 45%
    /// on full-width words, and about 2x inside the interpreter, where the operation sits on the
    /// critical path rather than overlapping across loop iterations. On the guest it would lose again,
    /// ILC expanding a <see cref="Vector256{T}"/> comparison a byte at a time.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int CountLeadingZeroBitsOfLimbs(ref byte slot)
    {
        ref ulong limbs = ref As<byte, ulong>(ref slot);
        ulong upper = Add(ref limbs, 2) | Add(ref limbs, 3);
        if (upper == 0)
        {
            ulong limb1 = Add(ref limbs, 1);
            return limb1 != 0 ? 128 + Bytes.LeadingZeroBits(limb1) : 192 + Bytes.LeadingZeroBits(limbs);
        }

        ulong limb3 = Add(ref limbs, 3);
        return limb3 == 0 ? 64 + Bytes.LeadingZeroBits(upper) : Bytes.LeadingZeroBits(limb3);
    }
}
