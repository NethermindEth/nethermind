// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

public static partial class EvmInstructions
{
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static partial bool TryServeStorageReadCall<TGasPolicy, TTracingInst>(
        VirtualMachine<TGasPolicy> vm,
        ref EvmStack stack,
        ref TGasPolicy gas,
        in UInt256 dataOffset,
        in UInt256 dataLength,
        in UInt256 outputOffset,
        in UInt256 outputLength,
        CodeInfo codeInfo,
        Address target,
        ulong gasLimitUl,
        out EvmExceptionType result)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TTracingInst : struct, IFlag
    {
        result = default;
        // Traced calls run their frame, as do calls that could run out of gas part way: the frame needs at most the base
        // and a cold SLOAD.
        if (typeof(TGasPolicy) != typeof(EthereumGasPolicy) || vm.HasExternalFrameCodeRunner || TTracingInst.IsActive ||
            vm.IsTracingActions || vm.IsTracingAccess || vm.IsTracingOpLevelStorage ||
            !(dataLength.IsUint64 && dataLength.u0 == 36) || vm.StorageReadCalls is not { } registry)
            return false;

        ReadOnlySpan<StorageReadCall> codeCalls = registry.GetCalls(codeInfo.CodeHash, vm.Spec);
        if (codeCalls.IsEmpty)
            return false;

        ReadOnlySpan<byte> input = vm.VmState.Memory.LoadSpanAfterGas(in dataOffset, in dataLength);
        if (!StorageReadCallRegistry.TryGet(codeCalls, BinaryPrimitives.ReadUInt32BigEndian(input), out StorageReadCall call) ||
            gasLimitUl < call.BaseGas || gasLimitUl - call.BaseGas < GasCostOf.ColdSLoad)
            return false;

        StorageCell cell = new(target, new UInt256(input.Slice(4, 32), isBigEndian: true));
        TGasPolicy childGas = TGasPolicy.CreateChildFrameGas(ref gas, gasLimitUl);
        TGasPolicy.UpdateGas(ref childGas, call.BaseGas);
        TGasPolicy.TryConsumeStorageAccessGas(ref childGas, in vm.VmState.AccessTracker, in cell, StorageAccessType.SLOAD, vm.Spec);
        vm.MetricsCounters.IncrementSLoad();
        vm.WorldState.Get(in cell, out UInt256 value);
        TGasPolicy.Refund(ref gas, in childGas);

        Span<byte> word = stackalloc byte[32];
        value.ToBigEndian(word);
        // RETURNDATACOPY may read the output after this frame writes memory again, so it cannot live there.
        Memory<byte> output = vm.CopyToPrecompileScratch(word);
        vm.ReturnDataBuffer = output;
        int copyLength = outputLength.IsUint64 && outputLength.u0 < 32 ? (int)outputLength.u0 : 32;
        vm.VmState.Memory.SaveAfterGas(in outputOffset, output.Span[..copyLength]);

        result = stack.PushBytes<TTracingInst>(StatusCode.SuccessBytes.Span);
        return true;
    }
}
