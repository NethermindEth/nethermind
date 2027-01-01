// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    private static partial class RawCalliHelper
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int DupDepth(ref EvmStack stack, nint pc) =>
            (Unsafe.Add(ref stack.Code, pc) & 15) + 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SwapDepth(ref EvmStack stack, nint pc) =>
            (Unsafe.Add(ref stack.Code, pc) & 15) + 1;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AddByte(ref byte result, ref byte source, ulong addend, bool inPlace)
        {
            ref readonly UInt256 word = ref Unsafe.As<byte, UInt256>(ref source);
            if (Vector256.IsHardwareAccelerated)
            {
                ulong sum0 = word.u0 + addend;
                Vector256<ulong> sum = Vector256.LoadUnsafe(ref source).AsUInt64() + Vector256.CreateScalar(addend);
                if (sum0 < addend)
                {
                    sum += word.u1 != ulong.MaxValue
                        ? Vector256.Create(0UL, 1UL, 0UL, 0UL)
                        : word.u2 != ulong.MaxValue
                            ? Vector256.Create(0UL, 1UL, 1UL, 0UL)
                            : Vector256.Create(0UL, 1UL, 1UL, 1UL);
                }
                sum.AsByte().StoreUnsafe(ref result);
                return;
            }

            if (Vector128.IsHardwareAccelerated)
            {
                ulong sum0 = word.u0 + addend;
                Vector128<ulong> lowSum = Vector128.LoadUnsafe(ref source).AsUInt64() + Vector128.CreateScalar(addend);
                if (sum0 < addend)
                {
                    lowSum += Vector128.Create(0UL, 1UL);
                    Vector128<ulong> highCarry = word.u1 != ulong.MaxValue
                        ? Vector128<ulong>.Zero
                        : word.u2 != ulong.MaxValue
                            ? Vector128.CreateScalar(1UL)
                            : Vector128.Create(1UL, 1UL);
                    (Vector128.LoadUnsafe(ref source, 16).AsUInt64() + highCarry).AsByte().StoreUnsafe(ref result, 16);
                }
                else if (!inPlace)
                {
                    Vector128.LoadUnsafe(ref source, 16).StoreUnsafe(ref result, 16);
                }
                lowSum.AsByte().StoreUnsafe(ref result);
                return;
            }

            if (!inPlace)
                EvmStack.WriteUInt256ToSlot(ref result, word);
            ref ulong limb = ref Unsafe.As<byte, ulong>(ref result);
            limb += addend;
            if (limb < addend && ++Unsafe.Add(ref limb, 1) == 0 && ++Unsafe.Add(ref limb, 2) == 0)
                ++Unsafe.Add(ref limb, 3);
        }

        /// <summary>Applies a PUSH1 shift directly to the top word.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType FastShift<TLeft>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TLeft : struct, IFlag
        {
            const ulong Cost = 2 * GasCostOf.VeryLow;
            if (gas < Cost || !FitsStack(stack.Head, 1, 1))
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            byte amount = Unsafe.Add(ref stack.Code, pc + 1);
            ref UInt256 value = ref Unsafe.As<byte, UInt256>(ref stack.PeekBytesByRefUnchecked());
            EvmInstructions.ShiftLogical(ref value, amount, TLeft.IsActive);
            pc += 3;
            return TailDispatch(ref stack, gas - Cost, ref state, pc, count + 2, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Adds a PUSH1 immediate or a duplicated word to the top word or a second duplicate.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType FastSum<TMode>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TMode : struct, EvmInstructions.IOpCount
        {
            bool immediate = TMode.Count is 1 or 2;
            bool duplicate = TMode.Count is 2 or 4;
            int ops = duplicate ? 3 : 2;
            ulong cost = (ulong)ops * GasCostOf.VeryLow;
            nint head = stack.Head;
            if (TMode.Count == 3)
            {
                nint leftSlot = head - 1 - (Unsafe.Add(ref stack.Code, pc) & 15);
                if (gas < cost || (nuint)(leftSlot | head) >= EvmStack.MaxStackSize - 1) goto Plain;
                ref UInt256 top = ref Unsafe.As<byte, UInt256>(ref Unsafe.Add(ref stack.StackBase, (head - 1) * EvmStack.WordSize));
                UInt256.Add(in Unsafe.As<byte, UInt256>(ref Unsafe.Add(ref stack.StackBase, leftSlot * EvmStack.WordSize)),
                    in top, out top);
            }
            else if (gas < cost || (nuint)(head - 1) >= (uint)(EvmStack.MaxStackSize - 1 - (duplicate ? 2 : 1)))
            {
                goto Plain;
            }
            else if (TMode.Count == 1)
            {
                ref byte top = ref Unsafe.Add(ref stack.StackBase, (head - 1) * EvmStack.WordSize);
                AddByte(ref top, ref top, Unsafe.Add(ref stack.Code, pc + 1), inPlace: true);
            }
            else if (TMode.Count == 2)
            {
                // The second DUP reads past the newly pushed word. The matcher accepts DUP2 through DUP16 here.
                nint rightSlot = head - (Unsafe.Add(ref stack.Code, pc + 2) & 15);
                if (rightSlot < 0) goto Plain;
                AddByte(ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize),
                    ref Unsafe.Add(ref stack.StackBase, rightSlot * EvmStack.WordSize),
                    Unsafe.Add(ref stack.Code, pc + 1), inPlace: false);
                stack.Head = head + 1;
            }
            else
            {
                ushort pair = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, pc));
                nint leftSlot = head - 1 - (pair & 15);
                nint rightSlot = head - ((pair >> 8) & 15);
                if ((leftSlot | rightSlot) < 0) goto Plain;
                UInt256.Add(
                    in Unsafe.As<byte, UInt256>(ref Unsafe.Add(ref stack.StackBase, leftSlot * EvmStack.WordSize)),
                    in Unsafe.As<byte, UInt256>(ref Unsafe.Add(ref stack.StackBase, rightSlot * EvmStack.WordSize)),
                    out Unsafe.As<byte, UInt256>(ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize)));
                stack.Head = head + 1;
            }
            pc += ops + (immediate ? 1 : 0);
            return TailDispatch(ref stack, gas - cost, ref state, pc, count + ops, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        /// <summary>Applies PUSH1 DUPn ADD SWAPm POP directly to the surviving destination.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ReplaceSum(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const ulong Cost = 4 * GasCostOf.VeryLow + GasCostOf.Base;
            // Load k, DUPn, ADD and SWAPm together. DUPn counts the pushed k, so its low nibble is the original depth.
            uint operands = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref stack.Code, pc + 1));
            nint head = stack.Head;
            nint sourceSlot = head - ((int)(operands >> 8) & 15);
            nint targetSlot = head - (((int)(operands >> 24) & 15) + 1);
            if (gas < Cost || (sourceSlot | targetSlot) < 0 || (nuint)head >= EvmStack.MaxStackSize - 2)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            ref byte result = ref Unsafe.Add(ref stack.StackBase, targetSlot * EvmStack.WordSize);
            ref byte origin = ref Unsafe.Add(ref stack.StackBase, sourceSlot * EvmStack.WordSize);
            AddByte(ref result, ref origin, (byte)operands, inPlace: sourceSlot == targetSlot);
            pc += 6;
            return TailDispatch(ref stack, gas - Cost, ref state, pc, count + 5, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Leaves the factors in place and pushes the low product and its no-overflow flag.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType CheckedMultiply(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const ulong Cost = 9 * GasCostOf.VeryLow + 2 * GasCostOf.Low;
            nint head = stack.Head;
            // All three sequences fit with five spare slots. The one duplicating after DIV can also run with four.
            if (gas < Cost || !FitsStack(head, 2, 5))
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            // For p = x*y mod 2^256, x == 0 || p/x == y holds exactly when the product fits.
            ref byte slot = ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize);
            ref UInt256 product = ref Unsafe.As<byte, UInt256>(ref slot);
            ref UInt256 x = ref Unsafe.Subtract(ref product, 2);
            ref UInt256 y = ref Unsafe.Subtract(ref product, 1);
            // Without a native high multiply, inlining the full product spills the dispatch state around software multiplies.
            bool overflow = X86Base.X64.IsSupported || ArmBase.Arm64.IsSupported
                ? UInt256.MultiplyOverflow(in x, in y, out product)
                : MultiplyWide(in x, in y, out product);
            EvmStack.WriteSmallWordToSlot(ref Unsafe.Add(ref slot, EvmStack.WordSize), overflow ? 0UL : 1UL);
            stack.Head = head + 2;
            pc += 11;
            return TailDispatch(ref stack, gas - Cost, ref state, pc, count + 11, NextHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool MultiplyWide(in UInt256 x, in UInt256 y, out UInt256 product) =>
            UInt256.MultiplyOverflow(in x, in y, out product);

        /// <summary>Constructs a mask, applies it in place or masks a duplicate of an existing stack word.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType FastMask<TWidth, TMode>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TWidth : struct, EvmInstructions.IOpCount
            where TMode : struct, EvmInstructions.IOpCount
        {
            Debug.Assert(TWidth.Count is sizeof(ulong) or EvmStack.AddressSize);
            int mode = TMode.Count;
            bool literal = mode >= 4;
            bool push = mode is 1 or 3 or 5;
            bool duplicate = mode is 3 or 5;
            int ops = mode == 4 ? 2 : mode == 5 ? 3 : 4 + mode;
            ulong cost = (ulong)ops * GasCostOf.VeryLow;
            nint head = stack.Head;
            nint sourceSlot = 0;
            if (duplicate)
            {
                if (gas < cost || (nuint)head >= (uint)(EvmStack.MaxStackSize - (mode == 5 ? 2 : 3)))
                    goto Plain;
                sourceSlot = head - (Unsafe.Add(ref stack.Code, pc + (mode == 5 ? TWidth.Count + 1 : 8)) & 15);
                if (sourceSlot < 0)
                    goto Plain;
            }
            else if (!FitsStack(head, mode == 1 ? 0 : 1, literal ? 1 : 3) || gas < cost)
            {
                goto Plain;
            }

            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (head - (push ? 0 : 1)) * EvmStack.WordSize);
            ref byte source = ref duplicate ? ref Unsafe.Add(ref stack.StackBase, sourceSlot * EvmStack.WordSize) : ref slot;
            // Store full vector halves or limbs without overlapping writes so the next 32-byte read forwards cleanly.
            bool wide = TWidth.Count == EvmStack.AddressSize;
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<byte> mask = (wide
                    ? Vector256.Create(ulong.MaxValue, ulong.MaxValue, uint.MaxValue, 0UL)
                    : Vector256.CreateScalar(ulong.MaxValue)).AsByte();
                Vector256<byte> value = mode == 1
                    ? mask
                    : Vector256.LoadUnsafe(ref source) & mask;
                value.StoreUnsafe(ref slot);
            }
            else if (Vector128.IsHardwareAccelerated)
            {
                if (wide)
                {
                    if (mode == 1)
                        Vector128<byte>.AllBitsSet.StoreUnsafe(ref slot);
                    else if (duplicate)
                        Vector128.LoadUnsafe(ref source).StoreUnsafe(ref slot);
                    Vector128<byte> highMask = Vector128.CreateScalar(uint.MaxValue).AsByte();
                    Vector128<byte> high = mode == 1
                        ? highMask
                        : Vector128.LoadUnsafe(ref source, 16) & highMask;
                    high.StoreUnsafe(ref slot, 16);
                }
                else
                {
                    Vector128<byte> lowMask = Vector128.CreateScalar(ulong.MaxValue).AsByte();
                    Vector128<byte> low = mode == 1
                        ? lowMask
                        : Vector128.LoadUnsafe(ref source) & lowMask;
                    low.StoreUnsafe(ref slot);
                    Vector128<byte>.Zero.StoreUnsafe(ref slot, 16);
                }
            }
            else
            {
                ref UInt256 destination = ref Unsafe.As<byte, UInt256>(ref slot);
                if (mode == 1)
                {
                    destination = wide
                        ? new UInt256(ulong.MaxValue, ulong.MaxValue, uint.MaxValue, 0UL)
                        : new UInt256(ulong.MaxValue);
                }
                else
                {
                    ref readonly UInt256 word = ref Unsafe.As<byte, UInt256>(ref source);
                    destination = wide
                        ? new UInt256(word.u0, word.u1, (uint)word.u2, 0UL)
                        : new UInt256(word.u0);
                }
            }
            if (push) stack.Head = head + 1;
            pc += literal ? TWidth.Count + (duplicate ? 3 : 2) : 7 + mode;
            return TailDispatch(ref stack, gas - cost, ref state, pc, count + ops, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        /// <summary>Loads a word from a memory array when the unsigned index passes the length check.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType CheckedArrayLoad(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const ulong CheckCost = 7 * GasCostOf.VeryLow + GasCostOf.JumpI;
            const ulong Cost = CheckCost + GasCostOf.JumpDest + 5 * GasCostOf.VeryLow + GasCostOf.Low;
            // A poll at the taken JUMPI observes the frame after the marker, before the index arithmetic.
            if (gas < Cost || count + 9 >= state.CancellationPollAt) goto Plain;

            nint head = stack.Head;
            nint arraySlot = head - DupDepth(ref stack, pc);
            nint indexSlot = head + 1 - DupDepth(ref stack, pc + 1);
            // Both inputs must exist and DUP2 before LT needs four spare slots.
            nint spare = EvmStack.MaxStackSize - 1 - head;
            if ((arraySlot | indexSlot | (spare - 4)) < 0) goto Plain;

            ref UInt256 slots = ref Unsafe.As<byte, UInt256>(ref stack.StackBase);
            ref UInt256 array = ref Unsafe.Add(ref slots, arraySlot);
            ref UInt256 index = ref Unsafe.Add(ref slots, indexSlot);
            // If both values fit in 26 bits, even the scaled index plus the base fits in uint.
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ulong> values = Vector256.LoadUnsafe(ref Unsafe.As<UInt256, ulong>(ref array))
                    | Vector256.LoadUnsafe(ref Unsafe.As<UInt256, ulong>(ref index));
                if ((values & ~Vector256.CreateScalar((1UL << 26) - 1)) != Vector256<ulong>.Zero) goto Plain;
            }
            else if ((((array.u0 | index.u0) >> 26) | array.u1 | array.u2 | array.u3 | index.u1 | index.u2 | index.u3) != 0)
                goto Plain;

            ulong offset = (index.u0 + 1) * EvmStack.WordSize;
            ref byte element = ref state.Memory.GetActiveInitializedWord(array.u0 + offset);
            if (Unsafe.IsNullRef(ref element)) goto Plain;

            // The initialized prefix includes the header. Its low limb usually proves the bound on its own.
            ref byte header = ref Unsafe.Subtract(ref element, (nint)offset);
            ulong length = BinaryPrimitives.ReverseEndianness(Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref header, 24)));
            if (index.u0 >= length && (Unsafe.ReadUnaligned<ulong>(ref header) |
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref header, 8)) |
                Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref header, 16))) == 0)
            {
                // An untaken JUMPI leaves the two duplicates, without charging the destination or polling.
                Unsafe.Add(ref slots, head) = array;
                Unsafe.Add(ref slots, head + 1) = index;
                stack.Head = head + 2;
                pc += 10;
                return TailDispatch(ref stack, gas - CheckCost, ref state, pc, count + 8, NextHandler(ref stack, ref state, pc));
            }

            EvmStack.WriteReversedWord(ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize), ref element);
            stack.Head = head + 1;
            pc = (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + 7)) + 9;
            return TailDispatch(ref stack, gas - Cost, ref state, pc, count + 15, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        /// <summary>Executes a PUSH0, PUSH1 or PUSH2 and the word access that consumes its offset.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ImmediateMemory<TWidth, TStore>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TWidth : struct, EvmInstructions.IOpCount
            where TStore : struct, IFlag
        {
            nint head = stack.Head;
            int width = TWidth.Count;
            ulong cost = GasCostOf.VeryLow + (width == 0 ? GasCostOf.Base : GasCostOf.VeryLow);
            if (!FitsStack(head, TStore.IsActive ? 1 : 0, 1) || gas < cost) goto Plain;

            ref byte immediate = ref Unsafe.Add(ref stack.Code, pc + 1);
            ulong offset = width == 2 ? EvmStack.ReadPush2(ref immediate) : width == 1 ? immediate : 0UL;
            ref byte memory = ref state.Memory.GetActiveInitializedWord(offset);
            if (Unsafe.IsNullRef(ref memory)) goto Plain;

            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (head - (TStore.IsActive ? 1 : 0)) * EvmStack.WordSize);
            if (TStore.IsActive)
                EvmStack.WriteReversedWord(ref memory, ref slot);
            else
                EvmStack.WriteReversedWord(ref slot, ref memory);

            stack.Head = head + (TStore.IsActive ? -1 : 1);
            pc += width + 2;
            return TailDispatch(ref stack, gas - cost, ref state, pc, count + 2, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        /// <summary>Loads a memory or call data word at the offset selected by DUP.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DupLoad(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            ushort pair = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, pc));
            nint head = stack.Head;
            const ulong Cost = 2 * GasCostOf.VeryLow;
            nint source = head - 1 - (pair & 15);
            if ((nuint)(source | head) >= EvmStack.MaxStackSize - 1 || gas < Cost) goto Plain;

            ref byte slot = ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize);
            ref ulong offset = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref stack.StackBase, source * EvmStack.WordSize));
            // Share the scalar limb checks. The vector test can branch directly to each load's fallback.
            if (!Vector256.IsHardwareAccelerated && !FitsMemoryOffset(ref offset)) goto Outside;

            scoped ref byte word = ref Unsafe.NullRef<byte>();
            if (pair >= (int)Instruction.MLOAD << 8)
            {
                if (Vector256.IsHardwareAccelerated && !FitsMemoryOffset(ref offset)) goto Plain;
                word = ref state.Memory.GetActiveInitializedWord(offset);
                if (Unsafe.IsNullRef(ref word)) goto Plain;
            }
            else
            {
                if (Vector256.IsHardwareAccelerated && !FitsMemoryOffset(ref offset)) goto Outside;
                long remaining = stack.InputDataLength - (long)offset;
                if (remaining < EvmStack.WordSize)
                {
                    if (remaining <= 0) goto Outside;
                    return ReadPaddedInput(ref stack, gas, ref state, pc, count);
                }
                word = ref Unsafe.Add(ref Unsafe.AsRef(in stack.InputData), (nuint)offset);
            }

            EvmStack.WriteReversedWord(ref slot, ref word);

        Loaded:
            stack.Head = head + 1;
            pc += 2;
            return TailDispatch(ref stack, gas - Cost, ref state, pc, count + 2, NextHandler(ref stack, ref state, pc));

        Outside:
            if (!Vector256.IsHardwareAccelerated && pair >= (int)Instruction.MLOAD << 8) goto Plain;
            Unsafe.InitBlockUnaligned(ref slot, 0, EvmStack.WordSize);
            goto Loaded;

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType ReadPaddedInput(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            nint head = stack.Head;
            nint source = head - 1 - (Unsafe.Add(ref stack.Code, pc) & 15);
            nuint offset = Unsafe.As<byte, nuint>(ref Unsafe.Add(ref stack.StackBase, source * EvmStack.WordSize));
            ref byte slot = ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize);
            ref byte tail = ref Unsafe.Add(ref Unsafe.AsRef(in stack.InputData), offset);
            _ = stack.WriteRightPaddedBytes<OffFlag>(ref slot, ref tail, (uint)((nuint)stack.InputDataLength - offset));
            stack.Head = head + 1;
            pc += 2;
            return TailDispatch(ref stack, gas - 2 * GasCostOf.VeryLow, ref state, pc, count + 2, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Stores the current top word at the offset selected by the preceding DUP.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType DupMStore(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            nint head = stack.Head;
            nint source = head - 1 - (Unsafe.Add(ref stack.Code, pc) & 15);
            // DUP still needs a free slot even though the pair consumes a word.
            if ((nuint)(source | head) >= EvmStack.MaxStackSize - 1 || gas < 2 * GasCostOf.VeryLow) goto Plain;

            ref ulong offset = ref Unsafe.As<byte, ulong>(ref Unsafe.Add(ref stack.StackBase, source * EvmStack.WordSize));
            if (!FitsMemoryOffset(ref offset)) goto Plain;

            ref byte destination = ref state.Memory.GetActiveInitializedWord(offset);
            if (Unsafe.IsNullRef(ref destination))
                return DupMStoreExpand(ref stack, gas, ref state, pc, count);

            nint top = head - 1;
            EvmStack.WriteReversedWord(ref destination, ref Unsafe.Add(ref stack.StackBase, top * EvmStack.WordSize));
            stack.Head = top;
            pc += 2;
            return TailDispatch(ref stack, gas - 2 * GasCostOf.VeryLow, ref state, pc, count + 2, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static EvmExceptionType DupMStoreExpand(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            nint head = stack.Head;
            nint source = head - 1 - (Unsafe.Add(ref stack.Code, pc) & 15);
            ulong offset = Unsafe.As<byte, ulong>(ref Unsafe.Add(ref stack.StackBase, source * EvmStack.WordSize));
            ulong remaining = gas - GasCostOf.VeryLow;
            ref byte destination = ref state.Memory.TryReserveStoreWord(offset, ref remaining);
            if (Unsafe.IsNullRef(ref destination))
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            nint top = head - 1;
            EvmStack.WriteReversedWord(ref destination, ref Unsafe.Add(ref stack.StackBase, top * EvmStack.WordSize));
            stack.Head = top;
            pc += 2;
            return TailDispatch(ref stack, remaining, ref state, pc, count + 2, NextHandler(ref stack, ref state, pc));
        }

        /// <summary>Executes PUSH1 followed by another PUSH1 or a DUP.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType FastPair<TSecondPush>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TSecondPush : struct, IFlag
        {
            const ulong Cost = 2 * GasCostOf.VeryLow;
            int depth = TSecondPush.IsActive ? 0 : Unsafe.Add(ref stack.Code, pc + 2) & 15;
            nint head = stack.Head;
            if (gas < Cost || head < depth || (nuint)head >= EvmStack.MaxStackSize - 2)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            ref byte first = ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize);
            ref byte second = ref Unsafe.Add(ref first, EvmStack.WordSize);
            // At depth zero DUP1 reads the slot written by PUSH1.
            EvmStack.WriteSmallWordToSlot(ref first, Unsafe.Add(ref stack.Code, pc + 1));
            if (TSecondPush.IsActive)
                EvmStack.WriteSmallWordToSlot(ref second, Unsafe.Add(ref stack.Code, pc + 3));
            else
                Unsafe.WriteUnaligned(ref second, Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Subtract(ref first, depth * EvmStack.WordSize)));
            stack.Head = head + 2;
            pc += TSecondPush.IsActive ? 4 : 3;
            return TailDispatch(ref stack, gas - Cost, ref state, pc, count + 2, NextHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ShuffleDups(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const ulong Cost = 2 * GasCostOf.VeryLow;
            nint head = stack.Head;
            if (gas < Cost || (nuint)head >= EvmStack.MaxStackSize - 2) goto Plain;

            ushort pair = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, pc));
            int first = (pair & 15) + 1;
            int second = (pair >> 8) & 15;
            if (second == 0) second = first;
            if (head < Math.Max(first, second)) goto Plain;

            ref byte end = ref Unsafe.Add(ref stack.StackBase, head * EvmStack.WordSize);
            EvmWord firstWord = Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Subtract(ref end, first * EvmStack.WordSize));
            EvmWord secondWord = Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Subtract(ref end, second * EvmStack.WordSize));
            Unsafe.WriteUnaligned(ref end, firstWord);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref end, EvmStack.WordSize), secondWord);
            stack.Head = head + 2;
            return TailDispatch(ref stack, gas - Cost, ref state, pc + 2, count + 2, NextHandler(ref stack, ref state, pc + 2));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        /// <summary>Applies up to two SWAPs and the following POPs, writing only surviving words.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ShuffleSwaps<TSwaps, TPops>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TSwaps : struct, EvmInstructions.IOpCount
            where TPops : struct, EvmInstructions.IOpCount
        {
            int first = TSwaps.Count >= 1 ? SwapDepth(ref stack, pc) : 0;
            int second = TSwaps.Count == 2 ? SwapDepth(ref stack, pc + 1) : 0;
            int ops = TSwaps.Count + TPops.Count;
            ulong cost = (ulong)TSwaps.Count * GasCostOf.VeryLow + (ulong)TPops.Count * GasCostOf.Base;
            nint head = stack.Head;
            if (gas < cost || head < Math.Max(TPops.Count, 1 + Math.Max(first, second)))
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            // Equal depths cancel. Distinct swaps cycle the top through both destinations.
            if (first != second)
            {
                ref byte top = ref stack.PeekBytesByRefUnchecked();
                ref byte firstSlot = ref Unsafe.Subtract(ref top, first * EvmStack.WordSize);
                int last = TSwaps.Count == 1 ? first : second;
                ref byte lastSlot = ref Unsafe.Subtract(ref top, last * EvmStack.WordSize);
                EvmWord finalTop = TPops.Count == 0 ? Unsafe.ReadUnaligned<EvmWord>(ref lastSlot) : default;
                if (TSwaps.Count == 2 && second >= TPops.Count)
                    Unsafe.WriteUnaligned(ref lastSlot, Unsafe.ReadUnaligned<EvmWord>(ref firstSlot));
                if (first >= TPops.Count)
                    Unsafe.WriteUnaligned(ref firstSlot, Unsafe.ReadUnaligned<EvmWord>(ref top));
                if (TPops.Count == 0)
                    Unsafe.WriteUnaligned(ref top, finalTop);
            }
            if (TPops.Count != 0) stack.Head = head - TPops.Count;
            return TailDispatch(ref stack, gas - cost, ref state, pc + ops, count + ops, NextHandler(ref stack, ref state, pc + ops));
        }

        /// <summary>SWAP1 SWAP2 SWAP1 and SWAP2 SWAP1 SWAP2 both leave the top word in place.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ShuffleReverseBelowTop(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const ulong Cost = 3 * GasCostOf.VeryLow;
            nint head = stack.Head;
            if (gas < Cost || head < 3)
                return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));

            ref byte low = ref Unsafe.Add(ref stack.StackBase, (head - 3) * EvmStack.WordSize);
            ref byte high = ref Unsafe.Add(ref low, EvmStack.WordSize);
            EvmWord saved = Unsafe.ReadUnaligned<EvmWord>(ref low);
            Unsafe.WriteUnaligned(ref low, Unsafe.ReadUnaligned<EvmWord>(ref high));
            Unsafe.WriteUnaligned(ref high, saved);
            return TailDispatch(ref stack, gas - Cost, ref state, pc + 3, count + 3, NextHandler(ref stack, ref state, pc + 3));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ShuffleSwapDup(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const ulong Cost = 2 * GasCostOf.VeryLow;
            nint head = stack.Head;
            if (!AdvSimd.Arm64.IsSupported && (gas < Cost || (nuint)head >= EvmStack.MaxStackSize - 1)) goto Plain;

            ushort pair = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, pc));
            int swapDepth = (pair & 15) + 1;
            int dupOffset = (pair >> 8) & 15;
            int depth = Math.Max(swapDepth, dupOffset);
            if (AdvSimd.Arm64.IsSupported)
            {
                // Check the lowest source and the new top together on ARM64.
                if (gas < Cost || (nuint)(head | (head - 1 - depth)) >= EvmStack.MaxStackSize - 1) goto Plain;
            }
            else if (head <= depth) goto Plain;

            ref byte top = ref Unsafe.Add(ref stack.StackBase, (head - 1) * EvmStack.WordSize);
            ref byte lower = ref Unsafe.Subtract(ref top, swapDepth * EvmStack.WordSize);
            EvmWord topWord = Unsafe.ReadUnaligned<EvmWord>(ref top);
            EvmWord lowerWord = Unsafe.ReadUnaligned<EvmWord>(ref lower);
            Unsafe.WriteUnaligned(ref top, lowerWord);
            Unsafe.WriteUnaligned(ref lower, topWord);
            Unsafe.WriteUnaligned(ref Unsafe.Add(ref top, EvmStack.WordSize),
                Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Subtract(ref top, dupOffset * EvmStack.WordSize)));
            stack.Head = head + 1;
            return TailDispatch(ref stack, gas - Cost, ref state, pc + 2, count + 2, NextHandler(ref stack, ref state, pc + 2));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ShuffleDupSwap<TPop>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
            where TPop : struct, EvmInstructions.IOpCount
        {
            int ops = 2 + TPop.Count;
            ulong cost = 2 * GasCostOf.VeryLow + (ulong)TPop.Count * GasCostOf.Base;
            nint head = stack.Head;
            if (gas < cost || (nuint)head >= EvmStack.MaxStackSize - 1) goto Plain;

            ushort pair = Unsafe.ReadUnaligned<ushort>(ref Unsafe.Add(ref stack.Code, pc));
            int dupOffset = pair & 15;
            int lowerOffset = (pair >> 8) & 15;
            if (head <= Math.Max(dupOffset, lowerOffset)) goto Plain;

            ref byte top = ref Unsafe.Add(ref stack.StackBase, (head - 1) * EvmStack.WordSize);
            ref byte lower = ref Unsafe.Subtract(ref top, lowerOffset * EvmStack.WordSize);
            if (TPop.Count == 0)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref top, EvmStack.WordSize), Unsafe.ReadUnaligned<EvmWord>(ref lower));
                stack.Head = head + 1;
            }
            Unsafe.WriteUnaligned(ref lower, Unsafe.ReadUnaligned<EvmWord>(ref Unsafe.Subtract(ref top, dupOffset * EvmStack.WordSize)));
            return TailDispatch(ref stack, gas - cost, ref state, pc + ops, count + ops, NextHandler(ref stack, ref state, pc + ops));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }

        /// <summary>Runs up to 64 iterations of a forward word copy and its loop test.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType CopyLoop(ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint count)
        {
            const int SimpleOps = 19, SwapOps = 22;
            const ulong TestGas = 5 * GasCostOf.VeryLow + GasCostOf.JumpI;
            const ulong ExitGas = TestGas + GasCostOf.JumpDest;
            const ulong StepGas = TestGas + 11 * GasCostOf.VeryLow + GasCostOf.Jump + GasCostOf.JumpDest;
            if (!FitsStack(stack.Head, 4, 3) || gas < ExitGas) goto Plain;

            ref ulong index = ref Unsafe.As<byte, ulong>(ref stack.PeekBytesByRefUnchecked());
            ref ulong source = ref Unsafe.Subtract(ref index, 4);
            ref ulong destination = ref Unsafe.Subtract(ref index, 8);
            ref ulong length = ref Unsafe.Subtract(ref index, 12);
            // Both base + index sums fit in uint when each operand fits in 31 bits.
            if (Vector256.IsHardwareAccelerated)
            {
                Vector256<ulong> words = (Vector256.LoadUnsafe(ref index) | Vector256.LoadUnsafe(ref length))
                    | (Vector256.LoadUnsafe(ref source) | Vector256.LoadUnsafe(ref destination));
                if ((words & ~Vector256.CreateScalar((ulong)int.MaxValue)) != Vector256<ulong>.Zero) goto Plain;
            }
            else
            {
                ref UInt256 top = ref Unsafe.As<ulong, UInt256>(ref index);
                if ((Upper(in top) | Upper(in Unsafe.Subtract(ref top, 1)) | Upper(in Unsafe.Subtract(ref top, 2)) |
                    Upper(in Unsafe.Subtract(ref top, 3))) != 0) goto Plain;

                [MethodImpl(MethodImplOptions.AggressiveInlining)]
                static ulong Upper(in UInt256 value) => (value.u0 >> 31) | value.u1 | value.u2 | value.u3;
            }

            if (index < length)
            {
                ulong from = source + index;
                ulong to = destination + index;
                // One compiler form increments with DUP2 ADD SWAP1 POP in place of ADD.
                bool swap = Unsafe.Add(ref stack.Code, pc + 18) == (byte)Instruction.DUP2;
                ulong stepGas = swap ? StepGas + 2 * GasCostOf.VeryLow + GasCostOf.Base : StepGas;
                nint stepOps = swap ? SwapOps : SimpleOps;
                ulong steps = Math.Min(64UL, (length - index + EvmStack.WordSize - 1) / EvmStack.WordSize);
                // Only the taken back edge polls. Include the first due edge, but no later one.
                nint remaining = state.CancellationPollAt - count;
                if ((nint)(steps - 1) * stepOps >= remaining)
                {
                    uint beforePoll = (uint)Math.Max(remaining - 1, 0);
                    steps = 1 + (swap ? beforePoll / SwapOps : beforePoll / SimpleOps);
                }
                ulong bytes = steps * EvmStack.WordSize;
                ulong cost = steps * stepGas;
                if (gas < cost) goto Plain;
                ulong remainingGas = gas - cost;
                if (!state.Memory.TryCopyWords(from, to, bytes, ref remainingGas)) goto Plain;
                index += bytes;
                gas = remainingGas;
                count += (nint)steps * stepOps;
                if (count >= state.CancellationPollAt)
                    return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
                if (index < length || gas < ExitGas)
                    return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));
            }

            pc = (nint)EvmStack.ReadPush2(ref Unsafe.Add(ref stack.Code, pc + 5)) + 1;
            gas -= ExitGas;
            count += 7;
            if (count >= state.CancellationPollAt)
                return ExitOpcode(ref state, true, gas, pc, count, EvmExceptionType.None);
            return TailDispatch(ref stack, gas, ref state, pc, count, NextHandler(ref stack, ref state, pc));

        Plain:
            return TailDispatch(ref stack, gas, ref state, pc, count, OriginalHandler(ref stack, ref state, pc));
        }
    }
}
