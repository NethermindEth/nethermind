// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Evm.CodeAnalysis;
using Nethermind.Evm.GasPolicy;

namespace Nethermind.Evm;

public static partial class EvmInstructions
{
    /// <summary>Resolves the call's code and any delegate still to access. EIP-8141 keyed accounts never follow their indicator.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static CodeInfo ResolveCallCode<TGasPolicy, TOpCall>(VirtualMachine<TGasPolicy> vm, Address codeSource, out Address? delegated)
        where TGasPolicy : struct, IGasPolicy<TGasPolicy>
        where TOpCall : struct, IOpCall
    {
        if (ProtocolVerifiers.IsActive(codeSource, vm.Spec))
            return ProtocolVerifiers.GetHaltingCode(codeSource, vm.WorldState, out delegated);

        CodeInfo codeInfo = vm.CodeInfoRepository.GetCachedCodeInfo(codeSource, followDelegation: false, vm.Spec, out delegated);
        if (delegated is null || !Eip8141DefaultCode.RunsDefaultCode(vm.CodeInfoRepository, codeSource, delegated, vm.Spec))
            return codeInfo;

        delegated = null;
        return TOpCall.ExecutionType is ExecutionType.CALL or ExecutionType.STATICCALL ? CodeInfo.DefaultCode : CodeInfo.Empty;
    }
}
