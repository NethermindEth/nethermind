// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.JsonRpc.Modules.Trace;

/// <summary>Applies the state overrides of a call when its transaction starts, in a block that holds only that call.</summary>
/// <remarks>
/// The block's pre-execution system calls (EIP-4788, EIP-2935) have run by then, so they neither replace an overridden
/// slot nor execute overridden code, as in <c>eth_call</c>.
/// </remarks>
internal sealed class StateOverrideBlockTracer(
    IBlockTracer inner,
    IWorldState worldState,
    IOverridableCodeInfoRepository codeInfoRepository,
    Dictionary<Address, AccountOverride> stateOverride,
    IReleaseSpec spec) : IBlockTracer
{
    private Block _block = null!;
    private Dictionary<Address, AccountOverride>? _stateOverride = stateOverride;

    /// <summary>Whether the overrides were applied for the call.</summary>
    public bool IsApplied { get; private set; }

    /// <summary>Drops the overrides, which are no longer applied after this.</summary>
    /// <remarks>
    /// The block processor keeps a block tracer attached after a block that fails, so a released tracer left there
    /// does not keep the request's overrides, contract code included, alive.
    /// </remarks>
    public void Release() => _stateOverride = null;

    public bool IsTracingRewards => inner.IsTracingRewards;

    public void StartNewBlockTrace(Block block)
    {
        _block = block;
        inner.StartNewBlockTrace(block);
    }

    public ITxTracer StartNewTxTrace(Transaction? tx)
    {
        if (!IsApplied && _stateOverride is { } overrides && tx is not null && _block.Transactions is [Transaction call, ..] && ReferenceEquals(tx, call))
        {
            worldState.ApplyStateOverrides(codeInfoRepository, overrides, spec, _block.Number, merkleize: false);

            // The processor loaded the nonce before the overrides applied. A keyed nonce (EIP-8250) is not the account nonce.
            if (tx.SenderAddress is { } sender && sender != Address.SystemUser && !KeyedNonceManager.UsesKeyedNonce(tx)) tx.Nonce = worldState.GetNonce(sender);
            IsApplied = true;
        }

        return inner.StartNewTxTrace(tx);
    }

    public void EndTxTrace() => inner.EndTxTrace();

    public void EndBlockTrace() => inner.EndBlockTrace();

    public void ReportReward(Address author, string rewardType, UInt256 rewardValue) => inner.ReportReward(author, rewardType, rewardValue);
}
