// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

public partial class VmState<TGasPolicy>
    where TGasPolicy : struct, IGasPolicy<TGasPolicy>
{
    private static EvmObjectPool<VmState<TGasPolicy>> _statePool => field ??= new(
        maxShared: VirtualMachineStatics.MaxCallDepth * 2);

    // The EVM memory buffer lives on the per-tx scratch arena (reclaimed at reset), so a handle left from a
    // prior transaction dangles - reset it so the next growth allocates fresh. Mainline doesn't need this:
    // Dispose() clears _memory before the VmState returns to the pool.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void ResetMemoryFromPriorTransaction() => _memory = new(_inlineMemory);

    internal static partial void ReturnCachedStacks(VmState<TGasPolicy>?[] frameCache)
    {
        foreach (VmState<TGasPolicy>? frame in frameCache)
        {
            if (frame is { IsReleased: true, DataStack: { } dataStack })
            {
                frame.DataStack = null;
                StackPool.ReturnStacksShared(dataStack);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    partial void DisposeDataStack()
    {
        if (DataStack is not null && !_isCached)
        {
            StackPool.ReturnStacks(DataStack);
            DataStack = null;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal partial void MarkTopLevelStackEphemeral(IVirtualMachine<TGasPolicy> virtualMachine) { }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial ref byte GetPublicStackRef() => ref As32AlignedRef(GetManagedDataStack());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial bool TryGetPublicSlabMemory(int count, out Memory<byte> memory)
    {
        memory = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial ref byte GetExecutionStackRef() => ref As32AlignedRef(GetManagedDataStack());

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial ref byte GetRestoredStackRef()
    {
        Debug.Assert(DataStack is not null, "A resumed frame retains its initialized stack until disposal.");
        return ref As32AlignedRef(DataStack);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private partial byte[] GetManagedDataStack(int requiredBytes) => DataStack ??= AllocateStacks();
}
