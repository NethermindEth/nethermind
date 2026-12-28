// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;

namespace Nethermind.Evm;

public unsafe partial class VirtualMachine<TGasPolicy>
{
    internal static nint MaskHandler(int width, bool and)
    {
        delegate*<ref EvmStack, ulong, ref DispatchState, nint, nint, EvmExceptionType> handler = (width, and) switch
        {
            (64, false) => &RawCalliHelper.ExecuteMask<EvmInstructions.Op8, OffFlag>,
            (64, true) => &RawCalliHelper.ExecuteMask<EvmInstructions.Op8, OnFlag>,
            (160, false) => &RawCalliHelper.ExecuteMask<EvmInstructions.Op20, OffFlag>,
            (160, true) => &RawCalliHelper.ExecuteMask<EvmInstructions.Op20, OnFlag>,
            _ => throw new ArgumentOutOfRangeException(nameof(width))
        };
        return (nint)handler;
    }

    private static partial class RawCalliHelper
    {
        /// <summary>Constructs (1 &lt;&lt; width) - 1 or applies it directly to the current top word.</summary>
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static EvmExceptionType ExecuteMask<TOpCount, TAnd>(
            ref EvmStack stack, ulong gas, ref DispatchState state, nint pc, nint cursor)
            where TOpCount : struct, EvmInstructions.IOpCount
            where TAnd : struct, IFlag
        {
            int bytes = TOpCount.Count;
            nint head = stack.Head;
            ref byte slot = ref Unsafe.Add(ref stack.StackBase, (head - (TAnd.IsActive ? 1 : 0)) * EvmStack.WordSize);
            if (!TAnd.IsActive)
            {
                Unsafe.InitBlockUnaligned(ref slot, byte.MaxValue, (uint)bytes);
                stack.Head = head + 1;
            }
            // Use the type constant directly so the JIT folds the clear size before lowering InitBlock.
            Unsafe.InitBlockUnaligned(ref Unsafe.Add(ref slot, bytes), 0, (uint)(EvmStack.WordSize - TOpCount.Count));
            return TailDispatch(ref stack, gas, ref state, pc + (TAnd.IsActive ? 9 : 8), cursor + sizeof(nint), *(nint*)cursor);
        }
    }
}
