// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable
using Nethermind.Consensus.Producers;

namespace Nethermind.JsonRpc.Modules.Evm
{
    public class EvmRpcModule(IManualBlockProductionTrigger trigger) : IEvmRpcModule
    {
        public ResultWrapper<bool> evm_mine()
        {
            trigger.BuildBlock();
            return ResultWrapper<bool>.Success(true);
        }
    }
}
