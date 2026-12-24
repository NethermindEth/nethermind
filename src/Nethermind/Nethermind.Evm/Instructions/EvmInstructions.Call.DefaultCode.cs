// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

public static partial class EvmInstructions
{
    /// <summary>Whether a <c>CALL</c> or <c>STATICCALL</c> to <paramref name="codeSource"/>, delegated to <paramref name="delegated"/>,
    /// is an EIP-8141 call to the default code: the account holds <c>0xef0101 || DEFAULT_ACCOUNT</c>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CallsDefaultCode<TGasPolicy, TOpCall>(VirtualMachine<TGasPolicy> vm, Address codeSource, Address? delegated)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall =>
        TOpCall.ExecutionType is ExecutionType.CALL or ExecutionType.STATICCALL
        && Eip8141DefaultCode.RunsDefaultCode(vm.CodeInfoRepository, codeSource, delegated, vm.Spec);
}
