// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm.GasPolicy;
using Nethermind.Evm.Tracing;
using static Nethermind.Evm.VirtualMachineStatics;

namespace Nethermind.Evm;

using Int256;

/// <summary>
/// Implements various EVM instruction handlers for transient storage, memory, and persistent storage operations.
/// </summary>
public static partial class EvmInstructions
{

    /// <summary>
    /// Executes the transient load (TLOAD) instruction.
    /// <para>
    /// Pops an offset from the stack, uses it to construct a storage cell for the executing account,
    /// retrieves the corresponding transient storage value, and pushes it onto the stack.
    /// </para>
    /// </summary>
    /// <param name="vm">The virtual machine instance executing the instruction.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gas">The gas state, updated by the operation's cost.</param>
    /// <returns>An <see cref="EvmExceptionType"/> indicating the result of the operation.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionTLoad<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Deduct the fixed gas cost for TLOAD.
        if (!TGasPolicy.UpdateGas<TLoadGasCost>(ref gas)) goto OutOfGas;

        if (TTracingInst.IsActive && stack.EnsureDepth(1))
            vm.TraceOperationReady(TLoadGasCost.GasCost);

        // Attempt to pop the key (offset) from the stack; if unavailable, signal a stack underflow.
        ref byte slot = ref stack.PopBytesByRef();
        if (Unsafe.IsNullRef(ref slot)) goto StackUnderflow;
        ref UInt256 value = ref Unsafe.As<byte, UInt256>(ref slot);

        // Construct a transient storage cell using the executing account and the provided offset.
        StorageCell storageCell = new(vm.VmState.Env.ExecutingAccount, in value);

        // Retrieve the value from transient storage.
        vm.WorldState.GetTransientState(in storageCell, out value);
        stack.Head++;

        // Push the retrieved value onto the stack.
        if (TTracingInst.IsActive) stack.ReportPushWord(ref Unsafe.As<UInt256, byte>(ref value));

        // If storage tracing is enabled, record the operation.
        if (vm.IsTracingOpLevelStorage)
        {
            TraceStorageLoad(vm, in storageCell, in value, transient: true);
        }

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Executes the transient store (TSTORE) instruction.
    /// <para>
    /// Pops a key and value from the stack, then updates the transient storage for the executing account.
    /// In a static call, state modification is disallowed.
    /// </para>
    /// </summary>
    /// <param name="vm">The virtual machine instance executing the instruction.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gas">The gas state, updated by the operation's cost.</param>
    /// <returns>An <see cref="EvmExceptionType"/> indicating success or failure.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionTStore<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        VmState<TGasPolicy> vmState = vm.VmState;

        // Disallow storage modification during static calls.
        if (vmState.IsStatic) goto StaticCallViolation;

        // Deduct the gas cost for TSTORE.
        if (!TGasPolicy.UpdateGas<TStoreGasCost>(ref gas)) goto OutOfGas;

        if (TTracingInst.IsActive && stack.EnsureDepth(2))
            vm.TraceOperationReady(TStoreGasCost.GasCost);

        if (!stack.PopUInt256(out UInt256 result, out UInt256 newValue)) goto StackUnderflow;

        // Construct a transient storage cell for the executing account at the specified key.
        StorageCell storageCell = new(vmState.Env.ExecutingAccount, in result);

        if (vm.IsTracingOpLevelStorage)
        {
            SetTransientStorageAndTrace(vm, in storageCell, in newValue);
        }
        else
        {
            vm.WorldState.SetTransientState(in storageCell, in newValue);
        }

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        return EvmExceptionType.StaticCallViolation;
    }

    /// <summary>
    /// Executes the EIP-8565 VOUCH instruction: pops a key and a value, as TSTORE does, and writes them to the vouch
    /// storage of the executing account, which only ecRecover reads.
    /// </summary>
    /// <remarks>
    /// The executing account is the one TSTORE writes to, so code run through DELEGATECALL or CALLCODE vouches for the
    /// calling context's account. Halts in a static call after charging, as the EIP orders it; every halt burns the
    /// frame's gas, so the order cannot be observed. Accesses no state: no access list entry and no BAL record.
    /// </remarks>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionVouch<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        VmState<TGasPolicy> vmState = vm.VmState;

        if (!TGasPolicy.UpdateGas(ref gas, Eip8565Constants.VouchGasCost)) goto OutOfGas;

        if (TTracingInst.IsActive && stack.EnsureDepth(2))
            vm.TraceOperationReady(Eip8565Constants.VouchGasCost);

        if (!stack.PopUInt256(out UInt256 key, out UInt256 value)) goto StackUnderflow;
        if (vmState.IsStatic) goto StaticCallViolation;

        vmState.AccessTracker.Vouch(vmState.Env.ExecutingAccount, in key, !value.IsZero);

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        return EvmExceptionType.StaticCallViolation;
    }

    /// <summary>
    /// Executes the memory store (MSTORE) instruction.
    /// <para>
    /// Pops an offset and a 32-byte word from the stack, updates the memory cost if needed,
    /// and then writes the word into memory.
    /// </para>
    /// </summary>
    /// <typeparam name="TTracingInst">A flag type indicating whether tracing is active.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gasAvailable">The remaining gas, which is decremented by both the base and memory extension costs.</param>
    /// <returns>An <see cref="EvmExceptionType"/> result.</returns>
    /// <remarks>
    /// The untraced tables run the common case under <see cref="EthereumGasPolicy"/> in <c>MStoreOpcode.TryExecuteFast</c>,
    /// which charges the base and expansion gas itself; a change to either charge must be made there too.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionMStore<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas))
        {
            if (TTracingInst.IsActive) vm.TraceOperationGasCost(GasCostOf.VeryLow);
            return EvmExceptionType.OutOfGas;
        }

        if (TTracingInst.IsActive && stack.EnsureDepth(2))
        {
            // The word pop below reverses its slot in place; trace before that changes the stack view.
            EvmStack.ReadMemoryPositionFromSlot(ref stack.PeekBytesByRefUnchecked(), out UInt256 tracePosition);
            vm.TraceMemoryOperationGasCost(in tracePosition, EvmStack.WordSize, GasCostOf.VeryLow);
        }

        // Single bounds check covering both the offset and the word.
        UInt256 result;
        Span<byte> bytes;
        // Keep the established intrinsic path: fusion regresses AVX2 memory growth.
        if (Vector128.IsHardwareAccelerated)
        {
            if (!stack.PopMemoryPositionAndWord256(out result, out bytes)) goto StackUnderflow;
        }
        else
        {
            if (!stack.EnsureDepth(2)) goto StackUnderflow;
            ref byte slot = ref stack.Pop2BytesByRefUnchecked();
            EvmStack.ReadMemoryPositionFromSlot(ref Unsafe.Add(ref slot, EvmStack.WordSize), out result);
            bytes = MemoryMarshal.CreateSpan(ref slot, EvmStack.WordSize);
        }

        VmState<TGasPolicy> vmState = vm.VmState;

        ulong memoryCost = 0;
        if (TTracingInst.IsActive)
        {
            // Calculate against a copy because calculating expansion advances the memory size.
            EvmPooledMemory traceMemory = vmState.Memory;
            memoryCost = traceMemory.CalculateMemoryCost(in result, 32UL, out _);
        }

        // Update the memory cost for a 32-byte store; if insufficient gas, signal out-of-gas.
        if (!TGasPolicy.UpdateMemoryCost(ref gas, in result, 32UL, ref vmState.Memory))
        {
            if (TTracingInst.IsActive && memoryCost != 0)
                vm.TraceOperationGasCost(GasCostOf.VeryLow + memoryCost);
            goto OutOfGas;
        }

        if (Vector128.IsHardwareAccelerated)
        {
            vmState.Memory.StoreWordAfterGas(in result, bytes);
        }
        else
        {
            vmState.Memory.StoreNativeWordAfterGas(in result, bytes);
        }

        // Report memory changes if tracing is active.
        if (TTracingInst.IsActive)
        {
            vm.TxTracer.ReportMemoryChange((long)result.u0, Vector128.IsHardwareAccelerated
                ? bytes
                : vmState.Memory.LoadSpanAfterGas(in result, EvmStack.WordSize));
        }

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Executes the memory store byte (MSTORE8) instruction.
    /// <para>
    /// Pops an offset and a byte from the stack, updates the memory cost accordingly,
    /// and then stores the single byte at the specified memory location.
    /// </para>
    /// </summary>
    /// <typeparam name="TTracingInst">A flag type indicating whether tracing is active.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gasAvailable">The remaining gas, reduced by the operation cost and any memory extension costs.</param>
    /// <returns>An <see cref="EvmExceptionType"/> result.</returns>
    /// <remarks>
    /// The untraced tables run the common case under <see cref="EthereumGasPolicy"/> in <c>MStore8Opcode.TryExecuteFast</c>,
    /// which charges the base gas itself; a change to that charge must be made there too.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionMStore8<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        if (!stack.EnsureDepth(2)) goto StackUnderflow;
        ref byte word = ref stack.Pop2BytesByRefUnchecked();
        EvmStack.ReadMemoryPositionFromSlot(ref Unsafe.Add(ref word, EvmStack.WordSize), out UInt256 result);
        byte data = word; // limb layout: the least significant byte comes first

        VmState<TGasPolicy> vmState = vm.VmState;

        if (TTracingInst.IsActive)
            vm.TraceMemoryOperationGasCost(in result, UInt256.One, GasCostOf.VeryLow);

        // Update the memory cost for a single-byte extension; if insufficient, signal out-of-gas.
        if (!TGasPolicy.UpdateMemoryCost(ref gas, in result, 1UL, ref vmState.Memory))
        {
            goto OutOfGas;
        }

        vmState.Memory.StoreByteAfterGas(in result, data);

        // Report the memory change if tracing is active.
        if (TTracingInst.IsActive)
            vm.TxTracer.ReportMemoryChange(result, data);

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Executes the memory load (MLOAD) instruction.
    /// <para>
    /// Pops an offset from the stack, updates the memory cost for a 32-byte load,
    /// retrieves the corresponding memory word, and pushes it onto the stack.
    /// </para>
    /// </summary>
    /// <typeparam name="TTracingInst">A flag type indicating whether tracing is active.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gasAvailable">The remaining gas, adjusted for memory access.</param>
    /// <returns>An <see cref="EvmExceptionType"/> result.</returns>
    /// <remarks>
    /// The untraced tables run the common case under <see cref="EthereumGasPolicy"/> in <c>MLoadOpcode.TryExecuteFast</c>,
    /// which charges the base gas itself; a change to the charge must be made there too.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionMLoad<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!TGasPolicy.UpdateGas<VeryLowGasCost>(ref gas)) return EvmExceptionType.OutOfGas;

        if (!stack.EnsureDepth(1)) goto StackUnderflow;
        EvmStack.ReadMemoryPositionFromSlot(ref stack.PeekBytesByRefUnchecked(), out UInt256 result);

        VmState<TGasPolicy> vmState = vm.VmState;

        if (TTracingInst.IsActive)
            vm.TraceMemoryOperationGasCost(in result, EvmStack.WordSize, GasCostOf.VeryLow);

        // Update memory cost for a 32-byte load.
        if (!TGasPolicy.UpdateMemoryCost(ref gas, in result, 32UL, ref vmState.Memory))
            goto OutOfGas;

        ref byte wordBytes = ref vmState.Memory.Load32BytesAfterGas(in result);

        // Report the memory load if tracing is active.
        if (TTracingInst.IsActive)
        {
            vm.TxTracer.ReportMemoryChange(result, MemoryMarshal.CreateReadOnlySpan(ref wordBytes, EvmPooledMemory.WordSize));
        }

        return stack.WriteRightPaddedBytes<TTracingInst>(ref stack.PeekBytesByRefUnchecked(), ref wordBytes, EvmStack.WordSize);
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Executes the memory copy (MCOPY) instruction.
    /// <para>
    /// Pops destination offset, source offset, and length from the stack, then copies the specified
    /// memory region from the source to the destination after verifying that enough gas is available.
    /// </para>
    /// </summary>
    /// <typeparam name="TTracingInst">A flag type indicating whether tracing is active.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gasAvailable">The available gas, reduced by both the base cost and the dynamic cost calculated from the length.</param>
    /// <returns>An <see cref="EvmExceptionType"/> result.</returns>
    /// <remarks>
    /// The untraced tables run a copy inside active, initialized memory under <see cref="EthereumGasPolicy"/> in
    /// <c>MCopyOpcode.TryCopyInPlace</c>, which charges the copy gas itself; a change to this handler must be made there too.
    /// </remarks>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionMCopy<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Pop destination, source, and length values; if any are missing, signal a stack underflow.
        if (!stack.PopUInt256(out UInt256 a, out UInt256 b, out UInt256 c)) goto StackUnderflow;

        // Calculate additional gas cost based on the length (using a division rounding-up method) and deduct the total cost.
        ulong words = EvmCalculations.Div32Ceiling(c, out bool outOfGas);
        if (TTracingInst.IsActive && !outOfGas && words <= (ulong.MaxValue - GasCostOf.VeryLow) / GasCostOf.VeryLow)
            vm.TraceMemoryOperationGasCost(UInt256.Max(b, a), in c, GasCostOf.VeryLow + GasCostOf.VeryLow * words);
        if (!TGasPolicy.TryConsumeMemoryCopy(ref gas, words)) return EvmExceptionType.OutOfGas;
        if (outOfGas) goto OutOfGas;

        if (c.IsZero)
        {
            return EvmExceptionType.None;
        }

        VmState<TGasPolicy> vmState = vm.VmState;

        // Update memory cost for the destination area (largest offset among source and destination) over the specified length.
        if (!TGasPolicy.UpdateMemoryCost(ref gas, UInt256.Max(b, a), c, ref vmState.Memory))
        {
            goto OutOfGas;
        }

        ulong length = c.u0;

        if (TTracingInst.IsActive)
        {
            Span<byte> source = vmState.Memory.LoadSpanAfterGas(in b, length);
            vm.TxTracer.ReportMemoryChange(b, source);
            vmState.Memory.CopyAfterGas(in a, in b, length);
            Span<byte> destination = vmState.Memory.LoadSpanAfterGas(in a, length);
            vm.TxTracer.ReportMemoryChange(a, destination);
        }
        else
        {
            vmState.Memory.CopyAfterGas(in a, in b, length);
        }

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Executes the storage store (SSTORE) instruction - legacy gas.
    /// <para>
    /// Pops a key and a value from the stack, performs necessary gas metering (including refunds),
    /// and updates persistent storage for the executing account. This method handles legacy gas calculations.
    /// </para>
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TTracingInst">A flag type indicating whether detailed tracing is enabled.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gas">The gas state, updated by the operation's cost.</param>
    /// <returns>An <see cref="EvmExceptionType"/> indicating the outcome.</returns>
    [SkipLocalsInit]
    internal static EvmExceptionType InstructionSStoreUnmetered<TGasPolicy, TTracingInst, Eip8038, Eip2929>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where Eip8038 : struct, IFlag
        where Eip2929 : struct, IFlag
    {
        vm.MetricsCounters.IncrementSStore();

        VmState<TGasPolicy> vmState = vm.VmState;
        // Disallow storage modifications in static calls.
        if (vmState.IsStatic) goto StaticCallViolation;

        IReleaseSpec spec = vm.Spec;

        // For legacy metering: ensure there is enough gas for the SSTORE reset cost before reading storage.
        if (!TGasPolicy.TryConsumeSStoreResetGas(ref gas, spec))
        {
            if (TTracingInst.IsActive && stack.EnsureDepth(2) && vm.TxTracer.Any<ITraceOperationStart>(static _ => true))
            {
                // The legacy charge precedes the read; Geth calculates the attempted cost and refund first.
                ref byte top = ref stack.PeekBytesByRefUnchecked();
                EvmStack.ReadUInt256FromSlot(ref top, out UInt256 traceKey);
                EvmStack.ReadUInt256FromSlot(ref Unsafe.Subtract(ref top, EvmStack.WordSize), out UInt256 traceValue);
                StorageCell traceCell = new(vmState.Env.ExecutingAccount, in traceKey);
                vm.WorldState.Get(in traceCell, out UInt256 traceCurrent);
                ulong attemptedCost = spec.GasCosts.SStoreResetCost;
                if (traceCurrent.IsZero && !traceValue.IsZero)
                    attemptedCost += GasCostOf.SSet - GasCostOf.SReset;
                if (!traceCurrent.IsZero && traceValue.IsZero)
                    vm.TraceStorageRefund(TGasPolicy.GetStorageClearRefund(spec));
                vm.TraceOperationReady(attemptedCost, "out of gas");
            }
            goto OutOfGas;
        }

        if (!stack.PopUInt256(out UInt256 result, out UInt256 newValue)) goto StackUnderflow;
        bool newIsZero = newValue.IsZero;

        // Construct the storage cell for the executing account.
        StorageCell storageCell = new(vmState.Env.ExecutingAccount, in result);

        ulong traceStorageAccessCost = TTracingInst.IsActive ? TGasPolicy.GetRemainingGas(in gas) : 0;
        if (!TGasPolicy.TryConsumeStorageAccessGas<Eip2929, Eip8038>(ref gas, in vmState.AccessTracker, in storageCell, StorageAccessType.SSTORE, spec))
        {
            if (TTracingInst.IsActive)
                vm.TraceOperationReady(0, "out of gas: not enough gas for slot access");
            goto OutOfGas;
        }
        if (TTracingInst.IsActive) traceStorageAccessCost -= TGasPolicy.GetRemainingGas(in gas);

        // Retrieve the current value from persistent storage.
        vm.WorldState.Get(in storageCell, out UInt256 currentValue);
        bool currentIsZero = currentValue.IsZero;

        // Determine whether the new value is identical to the current stored value.
        bool newSameAsCurrent = currentValue == newValue;

        if (!newSameAsCurrent)
        {
            EvmExceptionType accountingResult = TGasPolicy.ApplyStorageTransitionAccounting(
                ref gas, vm, in storageCell, in currentValue, in newValue);
            if (accountingResult != EvmExceptionType.None)
            {
                if (TTracingInst.IsActive)
                    vm.TraceOperationReady(traceStorageAccessCost + spec.GasCosts.SStoreResetCost, accountingResult.GetEvmExceptionDescription());
                return accountingResult;
            }
        }

        // Retrieve the refund value associated with clearing storage.
        long sClearRefunds = TGasPolicy.GetStorageClearRefund(spec);

        // Legacy metering: if storing zero and the value changes, grant a clearing refund.
        if (newIsZero)
        {
            if (!newSameAsCurrent)
            {
                vmState.Refund += sClearRefunds;
                if (vm.IsTracingRefunds)
                    vm.TxTracer.ReportRefund(sClearRefunds);
            }
        }
        // When setting a non-zero value over an existing zero, apply the difference in gas costs.
        else if (currentIsZero)
        {
            if (!TGasPolicy.TryConsumeSSetFromCleanGas(ref gas))
            {
                if (TTracingInst.IsActive)
                    vm.TraceOperationReady(traceStorageAccessCost + spec.GasCosts.SStoreResetCost + GasCostOf.SSet - GasCostOf.SReset, "out of gas");
                goto OutOfGas;
            }
        }

        if (TTracingInst.IsActive)
            vm.TraceOperationReady(traceStorageAccessCost + spec.GasCosts.SStoreResetCost +
                (currentIsZero && !newIsZero ? GasCostOf.SSet - GasCostOf.SReset : 0));

        // Only update storage if the new value differs from the current value.
        if (!newSameAsCurrent)
        {
            vm.WorldState.Set(in storageCell, in newValue, in currentValue);
            if (newIsZero)
            {
                vm.MetricsCounters.IncrementStorageDeleted();
            }
        }

        // Report storage changes for tracing if enabled.
        if (TTracingInst.IsActive)
        {
            TraceSstore(vm, in storageCell, in newValue);
        }

        if (vm.IsTracingOpLevelStorage)
        {
            TraceStorageSet(vm, in storageCell, in newValue, in currentValue);
        }

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        if (TTracingInst.IsActive) vm.TraceOperationReady(0, "out of gas: write protection");
        return EvmExceptionType.StaticCallViolation;
    }

    /// <summary>
    /// Executes the storage store (SSTORE) instruction - net metered gas.
    /// <para>
    /// Pops a key and a value from the stack, performs necessary gas metering (including refunds),
    /// and updates persistent storage for the executing account. This method handles net metered gas calculations.
    /// </para>
    /// </summary>
    /// <typeparam name="TGasPolicy">The gas policy used for gas accounting.</typeparam>
    /// <typeparam name="TTracingInst">A flag type indicating whether detailed tracing is enabled.</typeparam>
    /// <typeparam name="TUseNetGasStipendFix">A flag type indicating whether stipend fix is enabled.</typeparam>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gas">The gas state, updated by the operation's cost.</param>
    /// <returns>An <see cref="EvmExceptionType"/> indicating the outcome.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType InstructionSStoreMetered<TGasPolicy, TTracingInst, TUseNetGasStipendFix, TEip8037, Eip8038, Eip2929, Eip8279>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where TUseNetGasStipendFix : struct, IFlag
        where TEip8037 : struct, IFlag
        where Eip8038 : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip8279 : struct, IFlag
    {
        vm.MetricsCounters.IncrementSStore();

        VmState<TGasPolicy> vmState = vm.VmState;
        // Disallow storage modifications in static calls.
        if (vmState.IsStatic) goto StaticCallViolation;

        IReleaseSpec spec = vm.Spec;

        // In net metering with stipend fix, ensure extra gas pressure is reported and that sufficient gas remains.
        if (TUseNetGasStipendFix.IsActive)
        {
            if (vm.IsTracingRefunds)
                vm.TxTracer.ReportExtraGasPressure(GasCostOf.CallStipend - vm.GasCosts.NetMeteredSStoreCost + 1);
            if (TGasPolicy.GetRemainingGas(in gas) <= GasCostOf.CallStipend)
            {
                if (TTracingInst.IsActive)
                {
                    vm.TraceOperationGasCost(0);
                    vm.TraceOperationReady(0, "out of gas: not enough gas for reentrancy sentry");
                }
                if (DispatchFlags.ConstTracing && vm.IsTracingActions)
                    vm.TraceActionErrorDetails("out of gas: not enough gas for reentrancy sentry");
                goto OutOfGas;
            }
        }

        if (!stack.EnsureDepth(2)) goto StackUnderflow;
        ref UInt256 value = ref Unsafe.As<byte, UInt256>(ref stack.Pop2BytesByRefUnchecked());
        // Capture both operands before callbacks can inspect or change the managed stack.
        UInt256 newValue = value;
        StorageCell storageCell = new(vmState.Env.ExecutingAccount, in Unsafe.Add(ref value, 1));

        // Charge gas based on whether this is a cold or warm storage access before reading
        // the slot; BAL records the read only once the access cost is covered.
        ulong traceStorageAccessCost = TTracingInst.IsActive ? TGasPolicy.GetRemainingGas(in gas) : 0;
        if (!TGasPolicy.TryConsumeStorageAccessGas<Eip2929, Eip8038>(ref gas, in vmState.AccessTracker, in storageCell, StorageAccessType.SSTORE, spec))
        {
            if (TTracingInst.IsActive)
                vm.TraceOperationReady(0, "out of gas: not enough gas for slot access");
            goto OutOfGas;
        }
        if (TTracingInst.IsActive) traceStorageAccessCost -= TGasPolicy.GetRemainingGas(in gas);

        // EIP-8279: the slot enters the block access list on the transaction's first access.
        if (Eip8279.IsActive && !vm.TryMeterBalStorageKey(in storageCell))
            goto OutOfGas;

        vm.WorldState.Get(in storageCell, out UInt256 currentValue);

        // Determine whether the new value is identical to the current stored value.
        bool newSameAsCurrent = currentValue == newValue;
        bool newIsZero = false;

        ulong traceExecutionCost = TTracingInst.IsActive ? traceStorageAccessCost + (Eip8038.IsActive ? 0 : vm.GasCosts.NetMeteredSStoreCost) : 0;

        if (newSameAsCurrent)
        {
            if (!TryConsumeNetMeteredGas(ref gas, vm, spec))
            {
                if (TTracingInst.IsActive) vm.TraceOperationReady(traceExecutionCost, "out of gas");
                goto OutOfGas;
            }
        }
        else
        {
            newIsZero = newValue.IsZero;
            bool currentIsZero = currentValue.IsZero;
            long sClearRefunds = typeof(TGasPolicy) == typeof(EthereumGasPolicy)
                ? (long)vm.GasCosts.SClearRefund
                : TGasPolicy.GetStorageClearRefund(spec);

            // Retrieve the original storage value to determine if this is a reversal.
            vm.WorldState.GetOriginal(in storageCell, out UInt256 originalValue);
            EvmExceptionType accountingResult = TGasPolicy.ApplyStorageTransitionAccounting(
                ref gas, vm, in storageCell, in currentValue, in newValue);
            if (accountingResult != EvmExceptionType.None)
            {
                // A changed value has paid only the slot access so far; the net-metered base is charged with the write.
                if (TTracingInst.IsActive)
                    vm.TraceOperationReady(traceStorageAccessCost, accountingResult.GetEvmExceptionDescription());
                return accountingResult;
            }

            bool originalIsZero = originalValue.IsZero;
            bool currentSameAsOriginal = originalValue == currentValue;

            if (currentSameAsOriginal)
            {
                if (TTracingInst.IsActive)
                {
                    traceExecutionCost = traceStorageAccessCost + (currentIsZero
                        ? TEip8037.IsActive ? Eip8038.IsActive ? Eip8038Constants.StorageWrite : GasCostOf.SSetExecution : GasCostOf.SSet
                        : Eip8038.IsActive ? Eip8038Constants.StorageWrite : vm.GasCosts.SStoreResetCost);
                }
                if (currentIsZero)
                {
                    bool ssetOutOfGas = !TGasPolicy.TryConsumeStorageWrite<TEip8037, OnFlag, Eip8038>(ref gas, spec);
                    if (ssetOutOfGas)
                    {
                        if (TTracingInst.IsActive && !TEip8037.IsActive && !Eip8038.IsActive)
                            vm.TraceOperationGasCost(traceStorageAccessCost + GasCostOf.SSet);
                        if (TTracingInst.IsActive) vm.TraceOperationReady(traceExecutionCost, "out of gas");
                        goto OutOfGas;
                    }
                    if (TEip8037.IsActive && vm.TxExecutionContext.FrameTxContext is { } chargeFrameCtx)
                    {
                        chargeFrameCtx.RecordStateChargeOwner(in storageCell, chargeFrameCtx.CurrentFrameIndex);
                    }
                }
                else
                {
                    if (!TryConsumeResetGas(ref gas, vm, spec))
                    {
                        if (TTracingInst.IsActive && !TEip8037.IsActive && !Eip8038.IsActive)
                        {
                            vm.TraceOperationGasCost(traceStorageAccessCost + vm.GasCosts.SStoreResetCost);
                        }
                        if (TTracingInst.IsActive)
                        {
                            if (newIsZero) vm.TraceStorageRefund(sClearRefunds);
                            vm.TraceOperationReady(traceExecutionCost, "out of gas");
                        }
                        goto OutOfGas;
                    }

                    if (newIsZero)
                    {
                        vmState.Refund += sClearRefunds;
                        if (vm.IsTracingRefunds)
                            vm.TxTracer.ReportRefund(sClearRefunds);
                    }
                }

                // EIP-8279: the block access list holds one post value per changed slot, so its bytes are metered,
                // after the write is charged, each time the slot leaves its pre-transaction value. A write restoring
                // it gives nothing back, since it may sit in a frame that later reverts.
                if (Eip8279.IsActive && !vm.TryMeterBalData(Eip8279Constants.StorageValueBytes))
                    goto OutOfGas;
            }
            else
            {
                if (!TryConsumeNetMeteredGas(ref gas, vm, spec))
                {
                    if (TTracingInst.IsActive)
                    {
                        long attemptedRefund = 0;
                        if (!originalIsZero)
                        {
                            if (currentIsZero) attemptedRefund -= sClearRefunds;
                            if (newIsZero) attemptedRefund += sClearRefunds;
                        }
                        if (originalValue == newValue)
                            attemptedRefund += Eip8038.IsActive ? (long)Eip8038Constants.StorageWrite
                                : TEip8037.IsActive && originalIsZero ? (long)(GasCostOf.SSetExecution - GasCostOf.WarmStateRead)
                                : GetReversalRefund(vm, spec, originalIsZero);
                        vm.TraceStorageRefund(attemptedRefund);
                        vm.TraceOperationReady(traceExecutionCost, "out of gas");
                    }
                    goto OutOfGas;
                }

                if (!originalIsZero)
                {
                    // Adjust refunds based on a change from or to a zero value.
                    if (currentIsZero)
                    {
                        vmState.Refund -= sClearRefunds;
                        if (vm.IsTracingRefunds)
                            vm.TxTracer.ReportRefund(-sClearRefunds);
                    }

                    if (newIsZero)
                    {
                        vmState.Refund += sClearRefunds;
                        if (vm.IsTracingRefunds)
                            vm.TxTracer.ReportRefund(sClearRefunds);
                    }
                }

                // If the new value reverts to the original, grant a reversal refund.
                bool newSameAsOriginal = originalValue == newValue;
                if (newSameAsOriginal)
                {
                    // EIP-8038: restoring a slot's original value refunds the first-change STORAGE_WRITE;
                    // a freshly-created slot (original 0) additionally refunds its state gas in-frame.
                    long refundFromReversal = Eip8038.IsActive
                        ? (long)Eip8038Constants.StorageWrite
                        : GetReversalRefund(vm, spec, originalIsZero);

                    if (TEip8037.IsActive && originalIsZero)
                    {
                        long stateGasCost = TGasPolicy.GetStorageSetStateCost();
                        FrameTxContext? reversalFrameCtx = vm.TxExecutionContext.FrameTxContext;
                        if (reversalFrameCtx is not null
                            && reversalFrameCtx.TryResolveStateChargeOwner(in storageCell, out int chargeOwner)
                            && chargeOwner != reversalFrameCtx.CurrentFrameIndex)
                        {
                            reversalFrameCtx.ReduceFrameStateGas(chargeOwner, stateGasCost);
                        }
                        else
                        {
                            vm.CreditStateGasRefund<TEip8037>(ref gas, stateGasCost);
                        }
                        if (!Eip8038.IsActive)
                            refundFromReversal = (long)(GasCostOf.SSetExecution - GasCostOf.WarmStateRead);
                    }

                    vmState.Refund += refundFromReversal;
                    if (vm.IsTracingRefunds)
                        vm.TxTracer.ReportRefund(refundFromReversal);
                }
            }
        }

        if (TTracingInst.IsActive)
        {
            // EIP-8037: as in Geth, the step's cost is its execution charge alone; state gas spilled into gas_left
            // or refilled from it shows only in the remaining gas.
            if (TEip8037.IsActive) vm.TraceOperationGasCost(traceExecutionCost);
            vm.TraceOperationReady(traceExecutionCost);
        }

        // Only update storage if the new value differs from the current value.
        if (!newSameAsCurrent)
        {
            vm.WorldState.Set(in storageCell, in newValue, in currentValue);
            if (newIsZero)
            {
                vm.MetricsCounters.IncrementStorageDeleted();
            }
        }

        // Report storage changes for tracing if enabled.
        if (TTracingInst.IsActive)
        {
            TraceSstore(vm, in storageCell, in newValue);
        }

        if (vm.IsTracingOpLevelStorage)
        {
            TraceStorageSet(vm, in storageCell, in newValue, in currentValue);
        }

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    StaticCallViolation:
        if (TTracingInst.IsActive) vm.TraceOperationReady(0, "out of gas: write protection");
        return EvmExceptionType.StaticCallViolation;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static long GetReversalRefund(VirtualMachine<TGasPolicy> machine, IReleaseSpec fork, bool originalIsZero) =>
            typeof(TGasPolicy) == typeof(EthereumGasPolicy)
                ? (long)machine.GasCosts.RefundFromReversal(originalIsZero)
                : TGasPolicy.GetStorageReversalRefund(fork, originalIsZero);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryConsumeResetGas(ref TGasPolicy remainingGas, VirtualMachine<TGasPolicy> machine, IReleaseSpec fork) =>
            typeof(TGasPolicy) == typeof(EthereumGasPolicy) && !Eip8038.IsActive
                ? TGasPolicy.UpdateGas(ref remainingGas, machine.GasCosts.SStoreResetCost)
                : TGasPolicy.TryConsumeStorageWrite<TEip8037, OffFlag, Eip8038>(ref remainingGas, fork);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static bool TryConsumeNetMeteredGas(ref TGasPolicy remainingGas, VirtualMachine<TGasPolicy> machine, IReleaseSpec fork) =>
            typeof(TGasPolicy) == typeof(EthereumGasPolicy) && !Eip8038.IsActive
                ? TGasPolicy.UpdateGas(ref remainingGas, machine.GasCosts.NetMeteredSStoreCost)
                : TGasPolicy.TryConsumeNetMeteredSStoreGas<Eip8038>(ref remainingGas, fork);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private static void TraceStorageLoad<TGasPolicy>(VirtualMachine<TGasPolicy> vm, in StorageCell cell, in UInt256 value, bool transient)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        EvmWord word = value.ToBigEndianWord();
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref word, 1));
        if (transient) vm.TxTracer.LoadOperationTransientStorage(cell.Address, cell.Index, value.IsZero ? BytesZero : bytes);
        else vm.TxTracer.LoadOperationStorage(cell.Address, cell.Index, bytes.WithoutLeadingZeros());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private static void SetTransientStorageAndTrace<TGasPolicy>(VirtualMachine<TGasPolicy> vm, in StorageCell cell, in UInt256 value)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        vm.WorldState.GetTransientState(in cell, out UInt256 current);
        vm.WorldState.SetTransientState(in cell, in value);

        EvmWord word = value.ToBigEndianWord();
        EvmWord currentWord = current.ToBigEndianWord();
        ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref word, 1));
        ReadOnlySpan<byte> currentBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref currentWord, 1));
        vm.TxTracer.SetOperationTransientStorage(cell.Address, cell.Index, bytes, current.IsZero ? BytesZero : currentBytes);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private static void TraceStorageSet<TGasPolicy>(VirtualMachine<TGasPolicy> vm, in StorageCell cell, in UInt256 value, in UInt256 current)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        Unsafe.SkipInit(out EvmWord word);
        Unsafe.SkipInit(out EvmWord currentWord);
        vm.TxTracer.SetOperationStorage(cell.Address, cell.Index, value.ToMinimalBigEndian(ref word), current.ToMinimalBigEndian(ref currentWord));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    [SkipLocalsInit]
    private static void TraceSstore<TGasPolicy>(VirtualMachine<TGasPolicy> vm, in StorageCell storageCell, in UInt256 value)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
    {
        Unsafe.SkipInit(out EvmWord word);
        EvmWord storageWord = storageCell.Index.ToBigEndianWord();
        ReadOnlySpan<byte> storageBytes = MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref storageWord, 1));
        vm.TxTracer.ReportOperationStorageChange(storageBytes, value.ToMinimalBigEndian(ref word));
    }

    /// <summary>
    /// Executes the storage load (SLOAD) instruction.
    /// <para>
    /// Pops a key from the stack, retrieves the corresponding persistent storage value for the executing account,
    /// and pushes that value onto the stack.
    /// </para>
    /// </summary>
    /// <param name="vm">The virtual machine instance.</param>
    /// <param name="stack">The EVM stack.</param>
    /// <param name="gas">The gas state, updated by the operation's cost.</param>
    /// <returns>An <see cref="EvmExceptionType"/> indicating the result of the operation.</returns>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType InstructionSLoad<TGasPolicy, TTracingInst, Eip8038, Eip2929, Eip8279>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
        where Eip8038 : struct, IFlag
        where Eip2929 : struct, IFlag
        where Eip8279 : struct, IFlag
    {
        IReleaseSpec spec = vm.Spec;

        vm.MetricsCounters.IncrementSLoad();

        // Deduct the gas cost for performing an SLOAD.
        if (!TGasPolicy.TryConsumeSLoadBaseGas<Eip2929>(ref gas, spec)) return EvmExceptionType.OutOfGas;

        // Pop the key from the stack; if unavailable, signal a stack underflow.
        ref byte slot = ref stack.PopBytesByRef();
        if (Unsafe.IsNullRef(ref slot)) goto StackUnderflow;
        ref UInt256 value = ref Unsafe.As<byte, UInt256>(ref slot);

        // Construct the storage cell for the executing account.
        Address executingAccount = vm.VmState.Env.ExecutingAccount;
        StorageCell storageCell = new(executingAccount, in value);

        ulong traceGasCost = TTracingInst.IsActive && vm.IsTracingOperationStart ? vm.GetStorageLoadTraceGasCost(in storageCell) : 0;
        // Charge additional gas based on whether the storage cell is hot or cold.
        bool gasAvailable = TGasPolicy.TryConsumeStorageAccessGas<Eip2929, Eip8038>(ref gas, in vm.VmState.AccessTracker, in storageCell, StorageAccessType.SLOAD, spec);
        if (TTracingInst.IsActive)
            vm.TraceOperationReady(traceGasCost, gasAvailable ? null : "out of gas");
        if (!gasAvailable)
            goto OutOfGas;

        // EIP-8279: the slot enters the block access list on the transaction's first access, metered after its charge.
        if (Eip8279.IsActive && !vm.TryMeterBalStorageKey(in storageCell))
            goto OutOfGas;

        vm.WorldState.Get(in storageCell, out value);
        stack.Head++;
        if (TTracingInst.IsActive) stack.ReportPushWord(ref Unsafe.As<UInt256, byte>(ref value));

        // Log the storage load operation if tracing is enabled.
        if (vm.IsTracingOpLevelStorage)
        {
            TraceStorageLoad(vm, in storageCell, in value, transient: false);
        }

        return EvmExceptionType.None;
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    /// <summary>
    /// Implements the CALLDATALOAD opcode.
    /// Loads 32 bytes of call data starting from a position specified on the stack,
    /// zero-padding if necessary.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static EvmExceptionType CallDataLoadCore<TGasPolicy, TTracingInst>(ref EvmStack stack, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        ref byte slot = ref stack.PeekBytesByRefUnchecked();
        EvmStack.ReadMemoryPositionFromSlot(ref slot, out UInt256 result);

        ReadOnlySpan<byte> inputData = MemoryMarshal.CreateReadOnlySpan(in stack.InputData, (int)stack.InputDataLength);

        ulong offset = result.u0;
        if (!result.IsUint64 || offset >= (uint)inputData.Length)
        {
            Unsafe.InitBlockUnaligned(ref slot, 0, EvmStack.WordSize);
            if (TTracingInst.IsActive && stack.TracesPushes) vm.TxTracer.ReportStackPush(Bytes.ZeroByteSpan);
            return EvmExceptionType.None;
        }

        uint available = (uint)inputData.Length - (uint)offset;
        uint copiedLength = available >= 32 ? 32u : available;
        ref byte input = ref Unsafe.Add(ref MemoryMarshal.GetReference(inputData), (nint)offset);
        if (EvmPooledMemory.IsSwizzled)
        {
            // The input is laid out as memory is (see EvmPooledMemory.LoadInputAfterGas).
            // Use a fixed-size local rather than stackalloc so RyuJIT does not attach a GS security cookie when IsSwizzled is false.
            Unsafe.SkipInit(out UInt256 natural);
            ref byte naturalRef = ref Unsafe.As<UInt256, byte>(ref natural);
            SwizzledMemory.Read(ref input, MemoryMarshal.CreateSpan(ref naturalRef, (int)copiedLength));
            return stack.WriteRightPaddedBytes<TTracingInst>(ref slot, ref naturalRef, copiedLength);
        }

        return stack.WriteRightPaddedBytes<TTracingInst>(ref slot, ref input, copiedLength);
    }
}
