// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;

namespace Nethermind.Evm;

/// <summary>
/// A code whose function <paramref name="Selector"/>, given one 32-byte word, returns its own storage at that word and does
/// nothing else, as Uniswap v4's PoolManager <c>extsload(bytes32)</c> does.
/// </summary>
/// <param name="CodeHash">The code, by hash: no other code is served.</param>
/// <param name="Selector">The function selector, as the call's first four bytes read big-endian.</param>
/// <param name="BaseGas">The gas the function's frame uses besides the SLOAD's warm or cold charge.</param>
/// <param name="Spec">The exact release-spec instance for which the registration was verified.</param>
public readonly record struct StorageReadCall(ValueHash256 CodeHash, uint Selector, ulong BaseGas, IReleaseSpec Spec);

/// <summary>
/// Codes whose storage-read function a STATICCALL runs as the SLOAD it is, without a child frame: the call charges and
/// returns what the frame would, and changes nothing else. Plugins register the codes they vouch for in the execution
/// scope's registry; a VM without an explicitly supplied registry never serves the shortcut.
/// </summary>
/// <remarks>
/// Whoever registers a code vouches that its function reads only that slot of its own storage, returns it as one word and
/// uses <see cref="StorageReadCall.BaseGas"/> besides the SLOAD under the exact <see cref="StorageReadCall.Spec"/>
/// instance in the registration. The machine fails closed for every other spec instance and serves the call only where
/// storage access is priced warm or cold (EIP-2929) and none of EIPs 8038, 8279 or 8360 changes the charges.
/// </remarks>
public sealed class StorageReadCallRegistry
{
    private readonly Lock _lock = new();
    private StorageReadCall[] _calls = [];

    /// <summary>Whether any code is registered, which every STATICCALL checks first.</summary>
    internal bool Any
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Volatile.Read(ref _calls).Length != 0;
    }

    /// <summary>
    /// Registers <paramref name="call"/> for this execution scope; a code, selector and exact spec instance registered
    /// already keep their first registration.
    /// </summary>
    public void Register(in StorageReadCall call)
    {
        ArgumentNullException.ThrowIfNull(call.Spec);
        lock (_lock)
        {
            StorageReadCall[] calls = _calls;
            ReadOnlySpan<StorageReadCall> codeCalls = Find(calls, call.CodeHash, call.Spec, out int start);
            foreach (StorageReadCall known in codeCalls)
            {
                if (known.Selector == call.Selector) return;
            }

            // Calls of one code and spec stay adjacent, so a lookup returns them as one slice.
            int insertAt = codeCalls.IsEmpty ? calls.Length : start + codeCalls.Length;
            Volatile.Write(ref _calls, [.. calls.AsSpan(0, insertAt), call, .. calls.AsSpan(insertAt)]);
        }
    }

    /// <summary>The calls registered for <paramref name="codeHash"/> under exactly <paramref name="spec"/>; empty for none.</summary>
    internal ReadOnlySpan<StorageReadCall> GetCalls(in ValueHash256 codeHash, IReleaseSpec spec) =>
        Find(Volatile.Read(ref _calls), codeHash, spec, out _);

    internal static bool TryGet(ReadOnlySpan<StorageReadCall> codeCalls, uint selector, out StorageReadCall call)
    {
        foreach (StorageReadCall known in codeCalls)
        {
            if (known.Selector == selector)
            {
                call = known;
                return true;
            }
        }

        call = default;
        return false;
    }

    private static ReadOnlySpan<StorageReadCall> Find(StorageReadCall[] calls, in ValueHash256 codeHash, IReleaseSpec spec, out int start)
    {
        for (start = 0; start < calls.Length; start++)
        {
            if (Matches(calls[start], codeHash, spec))
            {
                int end = start + 1;
                while (end < calls.Length && Matches(calls[end], codeHash, spec)) end++;
                return calls.AsSpan(start, end - start);
            }
        }

        return [];
    }

    private static bool Matches(in StorageReadCall call, in ValueHash256 codeHash, IReleaseSpec spec) =>
        call.CodeHash == codeHash && ReferenceEquals(call.Spec, spec);
}

#if !ZK_EVM
public static partial class EvmInstructions
{
    /// <summary>
    /// Runs a STATICCALL of a registered storage-read function (<see cref="StorageReadCallRegistry"/>) as its SLOAD: charges the
    /// frame's base gas and the SLOAD's warm or cold charge from the call's gas, reads the slot, and returns the word as the
    /// frame would, in the return data and the output area; false, with nothing done, for any call it does not serve.
    /// </summary>
    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryServeStorageReadCall<TGasPolicy, TTracingInst>(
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
        if (TTracingInst.IsActive || vm.IsTracingActions || vm.IsTracingAccess || vm.IsTracingOpLevelStorage ||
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
#endif
