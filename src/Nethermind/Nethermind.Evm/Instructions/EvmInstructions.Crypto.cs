// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

using Int256;

public static partial class EvmInstructions
{
    /// <summary>
    /// Computes the Keccak-256 hash of a specified memory region.
    /// Pops a memory offset and length from the stack, charges gas based on the data size,
    /// and pushes the resulting 256-bit hash onto the stack.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static EvmExceptionType InstructionKeccak256<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        // Ensure two 256-bit words are available (memory offset and length).
        if (!stack.PopMemoryPositionAndUInt256(out UInt256 a, out UInt256 b))
            goto StackUnderflow;

        // Deduct gas: base cost plus additional cost per 32-byte word.
        ulong words = EvmCalculations.Div32Ceiling(in b, out bool outOfGas);
        if (TTracingInst.IsActive)
        {
            if (TGasPolicy.GetRemainingGas(in gas) < GasCostOf.Sha3)
                vm.TraceOperationGasCost(GasCostOf.Sha3);
            else if (!outOfGas && words <= (ulong.MaxValue - GasCostOf.Sha3) / GasCostOf.Sha3Word)
                vm.TraceMemoryOperationGasCost(in a, in b, GasCostOf.Sha3 + GasCostOf.Sha3Word * words);
        }
        if (!TGasPolicy.TryConsumeKeccak(ref gas, words)) return EvmExceptionType.OutOfGas;
        if (outOfGas) goto OutOfGas;

        VmState<TGasPolicy> vmState = vm.VmState;
        // Charge gas for any required memory expansion.
        if (!TGasPolicy.UpdateMemoryCost(ref gas, in a, b, ref vmState.Memory))
        {
            goto OutOfGas;
        }

        Span<byte> bytes = vmState.Memory.LoadSpanAfterGas(in a, in b);

        // Compute the Keccak-256 hash.
        KeccakCache.ComputeTo(bytes, out ValueHash256 keccak);
        // Push the 256-bit hash result onto the stack.
        return stack.Push32Bytes<TTracingInst, OnFlag>(in keccak);
        // Jump forward to be unpredicted by the branch predictor.
    OutOfGas:
        return EvmExceptionType.OutOfGas;
    StackUnderflow:
        return EvmExceptionType.StackUnderflow;
    }

    private const int KeccakF1600StateSize = 200;

    /// <summary>
    /// EIP-8563: pops a memory offset and applies the Keccak-f[1600] permutation in place to the 200 bytes there.
    /// </summary>
    [SkipLocalsInit]
    public static EvmExceptionType InstructionKeccakF1600<TGasPolicy, TTracingInst>(ref EvmStack stack, ref TGasPolicy gas, VirtualMachine<TGasPolicy> vm)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        if (!stack.PopUInt256(out UInt256 offset)) return EvmExceptionType.StackUnderflow;
        if (TTracingInst.IsActive)
        {
            if (TGasPolicy.GetRemainingGas(in gas) < GasCostOf.KeccakF1600)
                vm.TraceOperationGasCost(GasCostOf.KeccakF1600);
            else
                vm.TraceMemoryOperationGasCost(in offset, (UInt256)KeccakF1600StateSize, GasCostOf.KeccakF1600);
        }

        if (!TGasPolicy.UpdateGas(ref gas, GasCostOf.KeccakF1600)) return EvmExceptionType.OutOfGas;

        VmState<TGasPolicy> vmState = vm.VmState;
        if (!TGasPolicy.UpdateMemoryCost(ref gas, in offset, (ulong)KeccakF1600StateSize, ref vmState.Memory))
            return EvmExceptionType.OutOfGas;

        Span<ulong> lanes = stackalloc ulong[KeccakF1600StateSize / sizeof(ulong)];
        Span<byte> state = MemoryMarshal.AsBytes(lanes);
        vmState.Memory.LoadSpanAfterGas(in offset, (ulong)KeccakF1600StateSize).CopyTo(state);
        KeccakHash.KeccakF1600(lanes);
        vmState.Memory.SaveAfterGas(in offset, state);

        if (TTracingInst.IsActive)
            vm.TxTracer.ReportMemoryChange(offset, state);

        return EvmExceptionType.None;
    }
}
