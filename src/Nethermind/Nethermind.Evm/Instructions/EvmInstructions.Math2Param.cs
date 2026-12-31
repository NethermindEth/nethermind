// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Evm.GasPolicy;
using static System.Runtime.CompilerServices.Unsafe;

namespace Nethermind.Evm;

using Int256;

public static partial class EvmInstructions
{
    /// <summary>
    /// Interface for two-parameter mathematical operations on 256-bit unsigned integers.
    /// Implementers define a specific binary math operation (e.g. addition, subtraction).
    /// </summary>
    public interface IOpMath2Param : IGasCost
    {
        /// <summary>
        /// The gas cost for executing this math operation.
        /// </summary>
        static ulong IGasCost.GasCost => GasCostOf.VeryLow;
        /// <summary>
        /// Executes the math operation on two 256-bit operands.
        /// </summary>
        /// <param name="a">The first operand.</param>
        /// <param name="b">The second operand.</param>
        /// <param name="result">The result of the operation.</param>
        abstract static void Operation(in UInt256 a, in UInt256 b, out UInt256 result);
    }

    /// <summary>
    /// Executes a two-parameter mathematical operation.
    /// This method pops two UInt256 operands from the stack, applies the operation,
    /// and then pushes the result onto the stack.
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TOpMath">A struct implementing <see cref="IOpMath2Param"/> that defines the specific operation.</typeparam>
    /// <param name="stack">The execution stack.</param>
    /// <param name="gas">The gas state which is updated by the operation's cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> if the operation completes successfully;
    /// otherwise, <see cref="EvmExceptionType.StackUnderflow"/> if insufficient stack elements are available.
    /// </returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionMath2Param<TGasPolicy, TOpMath, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpMath : struct, IOpMath2Param
        where TTracingInst : struct, IFlag
    {
        // Deduct the gas cost for the specific math operation.
        if (!TGasPolicy.UpdateGas<TOpMath>(ref gas)) return EvmExceptionType.OutOfGas;

        return Math2ParamCore<TOpMath, TTracingInst, OnFlag>(ref stack);
    }

    /// <summary>Executes MUL and adds the product directly to the accumulator of a following ADD.</summary>
    /// <remarks>
    /// Dispatch must charge MUL and check for two operands. If a following ADD has no
    /// accumulator or not enough gas, the product is stored and ordinary dispatch executes ADD.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void MultiplyAndAdd(ref EvmStack stack, ref ulong gas, ref nint pc, ref nint opCodeCount)
    {
        ref byte slot = ref stack.Pop1Peek32BytesUnchecked();
        ref UInt256 factor = ref As<byte, UInt256>(ref slot);
        ref UInt256 source = ref Add(ref factor, 1);
        UInt256.Multiply(in source, in factor, out UInt256 product);
        if ((Instruction)Add(ref stack.Code, pc) == Instruction.ADD && stack.Head >= 2 && gas >= GasCost<OpAdd>())
        {
            ref UInt256 accumulator = ref As<byte, UInt256>(ref stack.Pop1Peek32BytesUnchecked());
            UInt256.Add(in accumulator, in product, out accumulator);
            gas -= GasCost<OpAdd>();
            pc++;
            opCodeCount++;
        }
        else
        {
            EvmStack.WriteUInt256ToSlot(ref slot, in product);
        }

        static ulong GasCost<TOp>() where TOp : struct, IGasCost => TOp.GasCost;
    }

    /// <summary>Gas-free body of <see cref="InstructionMath2Param{TGasPolicy, TOpMath, TTracingInst}"/>.</summary>
    /// <remarks>When <typeparamref name="TCheckDepth"/> is inactive, the caller must have verified at least 2 stack items.</remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType Math2ParamCore<TOpMath, TTracingInst, TCheckDepth>(ref EvmStack stack)
        where TOpMath : struct, IOpMath2Param
        where TTracingInst : struct, IFlag
        where TCheckDepth : struct, IFlag
    {
        // UInt256.Add and UInt256.Subtract inline with no call left, so with Vector256 both work on the
        // slots in place; the scalar limb paths below serve the targets without it.
        if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated &&
            (typeof(TOpMath) == typeof(OpAdd) || typeof(TOpMath) == typeof(OpSub)))
        {
            if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) goto StackUnderflow;
            ref byte arithmeticTopRef = ref stack.Pop1Peek32BytesUnchecked();
            ref UInt256 arithmeticB = ref As<byte, UInt256>(ref arithmeticTopRef);
            ref UInt256 arithmeticA = ref Add(ref arithmeticB, 1);
            TOpMath.Operation(in arithmeticA, in arithmeticB, out arithmeticB);
            if (TTracingInst.IsActive) stack.ReportPushWord(ref arithmeticTopRef);
            return EvmExceptionType.None;
        }

        if (typeof(TOpMath) == typeof(OpAdd))
        {
            if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) goto StackUnderflow;
            ref byte addTopRef = ref stack.Pop1Peek32BytesUnchecked();

            ref ulong top = ref As<byte, ulong>(ref addTopRef);
            ref ulong popped = ref Add(ref top, EvmStack.WordSize / sizeof(ulong));
            // Limb layout: limb 0 is the least significant, so the carry runs upward. It is tracked
            // in a ulong rather than through UInt128, whose shift down by 64 reaches a software
            // helper on the guest.
            ulong augend = top;
            ulong limb = augend + popped;
            ulong carry = limb < augend ? 1UL : 0UL;
            top = limb;
            // Spelled out rather than looped, so the guest gets straight-line code. The two carries
            // are mutually exclusive: a wrap on augend + addend leaves a result below both, which
            // cannot then be ulong.MaxValue and wrap again on the incoming carry.
            augend = Add(ref top, 1);
            limb = augend + Add(ref popped, 1);
            ulong wrapped = limb < augend ? 1UL : 0UL;
            limb += carry;
            carry = wrapped + (limb < carry ? 1UL : 0UL);
            Add(ref top, 1) = limb;
            augend = Add(ref top, 2);
            limb = augend + Add(ref popped, 2);
            wrapped = limb < augend ? 1UL : 0UL;
            limb += carry;
            carry = wrapped + (limb < carry ? 1UL : 0UL);
            Add(ref top, 2) = limb;
            Add(ref top, 3) = Add(ref top, 3) + Add(ref popped, 3) + carry;
            if (TTracingInst.IsActive) stack.ReportPushWord(ref addTopRef);
            return EvmExceptionType.None;
        }

        if (typeof(TOpMath) == typeof(OpSub))
        {
            if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) goto StackUnderflow;
            ref byte subtractTopRef = ref stack.Pop1Peek32BytesUnchecked();

            ref ulong subtrahend = ref As<byte, ulong>(ref subtractTopRef);
            ref ulong minuend = ref Add(ref subtrahend, EvmStack.WordSize / sizeof(ulong));
            // Limb layout: limb 0 is the least significant, so the borrow runs upward.
            ulong minuendPart = minuend;
            ulong difference = minuendPart - subtrahend;
            ulong borrow = difference > minuendPart ? 1UL : 0UL;
            subtrahend = difference;
            minuendPart = Add(ref minuend, 1);
            difference = minuendPart - Add(ref subtrahend, 1);
            ulong withoutBorrow = difference;
            difference -= borrow;
            borrow = (withoutBorrow > minuendPart ? 1U : 0U) | (difference > withoutBorrow ? 1U : 0U);
            Add(ref subtrahend, 1) = difference;
            minuendPart = Add(ref minuend, 2);
            difference = minuendPart - Add(ref subtrahend, 2);
            withoutBorrow = difference;
            difference -= borrow;
            borrow = (withoutBorrow > minuendPart ? 1U : 0U) | (difference > withoutBorrow ? 1U : 0U);
            Add(ref subtrahend, 2) = difference;
            Add(ref subtrahend, 3) = Add(ref minuend, 3) - Add(ref subtrahend, 3) - borrow;
            if (TTracingInst.IsActive) stack.ReportPushWord(ref subtractTopRef);
            return EvmExceptionType.None;
        }

        if (typeof(TOpMath) == typeof(OpLt) ||
            typeof(TOpMath) == typeof(OpGt) ||
            typeof(TOpMath) == typeof(OpSLt) ||
            typeof(TOpMath) == typeof(OpSGt))
        {
            if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) goto StackUnderflow;
            ref byte rawTopRef = ref stack.Pop1Peek32BytesUnchecked();

            ref ulong resultParts = ref As<byte, ulong>(ref rawTopRef);
            bool comparison = CompareWords<TOpMath>(
                ref Add(ref resultParts, EvmStack.WordSize / sizeof(ulong)), ref resultParts);
            EvmStack.WriteSmallWordToSlot(ref rawTopRef, comparison ? 1UL : 0UL);

            if (TTracingInst.IsActive) stack.ReportPushWord(ref rawTopRef);
            return EvmExceptionType.None;
        }

        // Pop a and peek the new top slot for in-place write; skips the push's overflow check
        // since the net stack delta (-1) cannot overflow a previously non-overflowing stack.
        if (TCheckDepth.IsActive && !stack.EnsureDepth(2)) goto StackUnderflow;
        ref byte topRef = ref stack.Pop1Peek32BytesUnchecked();

        // Operands are read in place: slots hold the UInt256 limb layout and the popped slot stays intact
        // until the next push. The result goes to a local because the Int256 routines behind MUL/DIV/MOD
        // are not guaranteed alias-safe.
        ref UInt256 b = ref As<byte, UInt256>(ref topRef);
        TOpMath.Operation(in Add(ref b, 1), in b, out UInt256 result);
        EvmStack.WriteUInt256ToSlot(ref topRef, in result);

        if (TTracingInst.IsActive) stack.ReportPushWord(ref topRef);
        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <remarks>
    /// Limbs lie in host order, most significant last. The highest differing limb decides the result.
    /// In the vector masks, its bit outweighs all lower bits combined.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CompareWords<TOpMath>(ref ulong a, ref ulong b)
        where TOpMath : struct, IOpMath2Param
    {
        bool signed = typeof(TOpMath) == typeof(OpSLt) || typeof(TOpMath) == typeof(OpSGt);
        bool lessThan = typeof(TOpMath) == typeof(OpLt) || typeof(TOpMath) == typeof(OpSLt);

        if (Avx2.IsSupported)
        {
            Vector256<ulong> left = As<ulong, Vector256<ulong>>(ref a);
            Vector256<ulong> right = As<ulong, Vector256<ulong>>(ref b);
            uint lt, gt;
            if (signed)
            {
                // Compare all lanes as signed, biasing the three unsigned limbs.
                Vector256<long> bias = Vector256.Create(long.MinValue, long.MinValue, long.MinValue, 0L);
                Vector256<long> x = left.AsInt64() ^ bias;
                Vector256<long> y = right.AsInt64() ^ bias;
                lt = Vector256.LessThan(x, y).ExtractMostSignificantBits();
                gt = Vector256.GreaterThan(x, y).ExtractMostSignificantBits();
            }
            else
            {
                lt = Vector256.LessThan(left, right).ExtractMostSignificantBits();
                gt = Vector256.GreaterThan(left, right).ExtractMostSignificantBits();
            }
            return lessThan ? lt > gt : gt > lt;
        }

        if (ArmBase.Arm64.IsSupported)
        {
            ulong x0 = a, y0 = b;
            ulong x1 = Add(ref a, 1), y1 = Add(ref b, 1);
            ulong x2 = Add(ref a, 2), y2 = Add(ref b, 2);
            ulong bias = signed ? 1UL << 63 : 0;
            ulong x3 = Add(ref a, 3) ^ bias, y3 = Add(ref b, 3) ^ bias;

            // Select the highest differing limb. Keeping each side together lets the JIT use CSEL throughout.
            ulong x = x1 == y1 ? x0 : x1;
            x = x2 == y2 ? x : x2;
            x = x3 == y3 ? x : x3;
            ulong y = x1 == y1 ? y0 : y1;
            y = x2 == y2 ? y : y2;
            y = x3 == y3 ? y : y3;
            return CompareLimb(x, y, lessThan);
        }

        // Limb layout: limb 3 is the most significant and the only one that carries the sign; the
        // rest always compare unsigned.
        ulong aHigh = Add(ref a, 3);
        ulong bHigh = Add(ref b, 3);
        if (aHigh != bHigh)
        {
            bool less = signed ? (long)aHigh < (long)bHigh : aHigh < bHigh;
            return lessThan ? less : !less;
        }
        if (Add(ref a, 2) != Add(ref b, 2))
            return CompareLimb(Add(ref a, 2), Add(ref b, 2), lessThan);
        if (Add(ref a, 1) != Add(ref b, 1))
            return CompareLimb(Add(ref a, 1), Add(ref b, 1), lessThan);
        return CompareLimb(a, b, lessThan);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CompareLimb(ulong a, ulong b, bool lessThan)
        => lessThan ? a < b : a > b;

    /// <summary>
    /// Implements addition of two 256-bit unsigned integers.
    /// </summary>
    public struct OpAdd : IOpMath2Param
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
            => UInt256.Add(in a, in b, out result);
    }

    /// <summary>
    /// Implements subtraction of two 256-bit unsigned integers.
    /// </summary>
    public struct OpSub : IOpMath2Param
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
            => UInt256.Subtract(in a, in b, out result);
    }

    /// <summary>
    /// Implements multiplication of two 256-bit unsigned integers.
    /// Uses a higher gas cost due to the increased computational complexity.
    /// </summary>
    public struct OpMul : IOpMath2Param
    {
        static ulong IGasCost.GasCost => GasCostOf.Low;
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
            => UInt256.Multiply(in a, in b, out result);
    }

    /// <summary>
    /// Implements division of two 256-bit unsigned integers.
    /// If the divisor is zero, returns zero per EVM semantics.
    /// </summary>
    public struct OpDiv : IOpMath2Param
    {
        static ulong IGasCost.GasCost => GasCostOf.Low;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
        {
            if (b.IsZero)
            {
                // Division by zero yields a result of zero.
                result = default;
            }
            else
            {
                Divide256(in a, in b, out result);
            }
        }
    }

    /// <summary>
    /// Implements signed division of two 256-bit integers.
    /// Special cases:
    /// - Division by zero yields zero.
    /// - When dividing the minimum negative value by -1, returns the minimum negative value (to avoid overflow).
    /// Otherwise, performs a signed division.
    /// </summary>
    public struct OpSDiv : IOpMath2Param
    {
        static ulong IGasCost.GasCost => GasCostOf.Low;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
        {
            if (b.IsZero)
            {
                // Division by zero: result is zero.
                result = default;
            }
            else if (b == UInt256.MaxValue && (a.u0 | a.u1 | a.u2 | (a.u3 ^ (1UL << 63))) == 0)
            {
                // The signed overflow case -2^255 / -1 wraps to the dividend.
                result = a;
            }
            else
            {
                SignedDivide256(in a, in b, out result);
            }
        }
    }

    /// <summary>
    /// Implements the modulo operation for 256-bit unsigned integers.
    /// </summary>
    public struct OpMod : IOpMath2Param
    {
        static ulong IGasCost.GasCost => GasCostOf.Low;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
        {
            if (b.IsZeroOrOne)
            {
                // Modulo with 0 or 1 yields zero.
                result = default;
            }
            else
            {
                Mod256(in a, in b, out result);
            }
        }
    }

    /// <summary>
    /// Implements the signed modulo operation.
    /// If the divisor is zero or one, the result is defined as zero.
    /// Otherwise, performs the modulo operation on the signed representations.
    /// </summary>
    public struct OpSMod : IOpMath2Param
    {
        static ulong IGasCost.GasCost => GasCostOf.Low;
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result)
        {
            if (b.IsZeroOrOne)
            {
                // Modulo with 0 or 1 yields zero.
                result = default;
            }
            else
            {
                SignedMod256(in a, in b, out result);
            }
        }
    }

    /// <summary>
    /// Implements the less-than comparison.
    /// Returns 1 if the first operand is less than the second; otherwise, returns 0.
    /// </summary>
    public struct OpLt : IOpMath2Param
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result) => result = a < b ? UInt256.One : default;
    }

    /// <summary>
    /// Implements the greater-than comparison.
    /// Returns 1 if the first operand is greater than the second; otherwise, returns 0.
    /// </summary>
    public struct OpGt : IOpMath2Param
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result) => result = a > b ? UInt256.One : default;
    }

    /// <summary>
    /// Implements the signed less-than comparison.
    /// Converts unsigned operands to signed representations and returns 1 if the first is less than the second.
    /// </summary>
    public struct OpSLt : IOpMath2Param
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result) => result = As<UInt256, Int256>(ref AsRef(in a))
                .CompareTo(As<UInt256, Int256>(ref AsRef(in b))) < 0 ?
                UInt256.One :
                default;
    }

    /// <summary>
    /// Implements the signed greater-than comparison.
    /// Converts unsigned operands to signed representations and returns 1 if the first is greater than the second.
    /// </summary>
    public struct OpSGt : IOpMath2Param
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void Operation(in UInt256 a, in UInt256 b, out UInt256 result) => result = As<UInt256, Int256>(ref AsRef(in a))
                .CompareTo(As<UInt256, Int256>(ref AsRef(in b))) > 0 ?
                UInt256.One :
                default;
    }

    /// <summary>
    /// Implements the EXP opcode to perform exponentiation.
    /// The operation deducts gas based on the size of the exponent and computes the result.
    /// </summary>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The execution stack where the program counter is pushed.</param>
    /// <param name="gas">Reference to the gas state; updated by the gas cost.</param>
    /// <returns>
    /// <see cref="EvmExceptionType.None"/> on success; or <see cref="EvmExceptionType.StackUnderflow"/> if not enough items on stack.
    /// </returns>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionExp<TGasPolicy, TTracingInst, Eip160>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where Eip160 : struct, IFlag
    {
        // Charge the fixed gas cost for exponentiation.
        if (!TGasPolicy.UpdateGas<ExpGasCost>(ref gas))
        {
            if (TTracingInst.IsActive) TraceExpBaseOutOfGas<TGasPolicy, Eip160>(in stack, vm);
            return EvmExceptionType.OutOfGas;
        }

        if (!stack.EnsureDepth(2)) goto StackUnderflow;
        ref byte topRef = ref stack.Pop1Peek32BytesUnchecked();
        ref UInt256 exponent = ref As<byte, UInt256>(ref topRef);
        ref UInt256 a = ref Add(ref exponent, 1);

        // Determine the effective byte-length of the exponent.
        int leadingZeros = CountLeadingZeroBitsOfLimbs(ref topRef) >> 3;
        if (leadingZeros == 32)
        {
            if (TTracingInst.IsActive) vm.TraceOperationReady(ExpGasCost.GasCost);
            // Exponent is zero, so the result is 1.
            return WriteSmallExpResult<TGasPolicy, TTracingInst>(ref topRef, 1UL, in stack, vm);
        }

        ulong expSize = (ulong)(32 - leadingZeros);
        // Charge for each significant byte of the exponent.
        if (!TGasPolicy.TryConsumeExpBytes<Eip160>(ref gas, vm.Spec, expSize))
        {
            if (TTracingInst.IsActive) vm.TraceOperationGasCost(ExpCost<Eip160>(expSize));
            return EvmExceptionType.OutOfGas;
        }

        if (TTracingInst.IsActive) vm.TraceOperationReady(ExpCost<Eip160>(expSize));

        if (a.IsUint64)
        {
            ulong baseVal = a.u0;
            if (baseVal <= 1)
            {
                return WriteSmallExpResult<TGasPolicy, TTracingInst>(ref topRef, baseVal, in stack, vm);
            }

            // Only the base-2 shortcut reports an overflowing result as a single zero byte when tracing.
            if (TTracingInst.IsActive ? baseVal == 2 : (baseVal & (baseVal - 1)) == 0)
            {
                // The base is greater than one. An exponent of 256 or more always shifts its bit out.
                if (expSize > 1)
                {
                    return WriteSmallExpResult<TGasPolicy, TTracingInst>(ref topRef, 0UL, in stack, vm);
                }

                uint bit = (uint)(ulong.TrailingZeroCount(baseVal) * exponent.u0);
                if (Avx2.IsSupported)
                {
                    // Subtract each limb start. VPSLLVQ clears lanes with counts of 64 or more,
                    // including unsigned underflow, so only the containing limb can be nonzero.
                    Vector256<ulong> counts = Vector256.Create((ulong)bit) - Vector256.Create(0UL, 64UL, 128UL, 192UL);
                    Avx2.ShiftLeftLogicalVariable(Vector256.Create(1UL), counts).AsByte().StoreUnsafe(ref topRef);
                }
                else
                {
                    // The stack stores the low limb first. An out-of-range bit leaves the word zero.
                    EvmStack.WriteSmallWordToSlot(ref topRef, 0);
                    if (bit < 256)
                    {
                        Add(ref As<byte, ulong>(ref topRef), (int)(bit >> 6)) = 1UL << (int)bit;
                    }
                }

                if (TTracingInst.IsActive) stack.ReportPushWord(ref topRef);
                return EvmExceptionType.None;
            }

            if (baseVal == 10UL && exponent.IsUint64 && exponent.u0 <= 19UL)
            {
                ulong power = Add(ref MemoryMarshal.GetArrayDataReference(DecimalPowers.Table), (nuint)exponent.u0);
                EvmStack.WriteSmallWordToSlot(ref topRef, power);
                if (TTracingInst.IsActive) stack.ReportPushWord(ref topRef);
                return EvmExceptionType.None;
            }
        }

        // The result goes to a local first: the exponent it overwrites is still an input.
        Exp256(in a, in exponent, out UInt256 expResult);
        EvmStack.WriteUInt256ToSlot(ref topRef, in expResult);
        if (TTracingInst.IsActive) stack.ReportPushWord(ref topRef);
        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    private static class DecimalPowers
    {
        internal static readonly ulong[] Table =
        [
            1UL,
            10UL,
            100UL,
            1_000UL,
            10_000UL,
            100_000UL,
            1_000_000UL,
            10_000_000UL,
            100_000_000UL,
            1_000_000_000UL,
            10_000_000_000UL,
            100_000_000_000UL,
            1_000_000_000_000UL,
            10_000_000_000_000UL,
            100_000_000_000_000UL,
            1_000_000_000_000_000UL,
            10_000_000_000_000_000UL,
            100_000_000_000_000_000UL,
            1_000_000_000_000_000_000UL,
            10_000_000_000_000_000_000UL,
        ];
    }

    private static ulong ExpCost<Eip160>(ulong expSize) where Eip160 : struct, IFlag =>
        ExpGasCost.GasCost + (Eip160.IsActive ? GasCostOf.ExpByteEip160 : GasCostOf.ExpByte) * expSize;

    /// <summary>
    /// Reports the full cost of an EXP that cannot pay its base cost, including the exponent-byte cost.
    /// </summary>
    /// <remarks>
    /// Geth charges both parts as one dynamic cost, so its struct log never shows the base cost alone.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void TraceExpBaseOutOfGas<TGasPolicy, Eip160>(in EvmStack stack, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where Eip160 : struct, IFlag
    {
        ulong expSize = 0;
        if (stack.EnsureDepth(2))
        {
            ref byte exponentSlot = ref Subtract(ref stack.PeekBytesByRefUnchecked(), EvmStack.WordSize);
            expSize = (ulong)(32 - (CountLeadingZeroBitsOfLimbs(ref exponentSlot) >> 3));
        }

        vm.TraceOperationGasCost(ExpCost<Eip160>(expSize));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static EvmExceptionType WriteSmallExpResult<TGasPolicy, TTracingInst>(ref byte slot, ulong value, in EvmStack stack, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        EvmStack.WriteSmallWordToSlot(ref slot, value);
        if (TTracingInst.IsActive && stack.TracesPushes) vm.TxTracer.ReportStackPush(value == 0 ? Bytes.ZeroByteSpan : Bytes.OneByteSpan);
        return EvmExceptionType.None;
    }
}
