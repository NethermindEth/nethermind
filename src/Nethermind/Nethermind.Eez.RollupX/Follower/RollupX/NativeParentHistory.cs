// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Int256;
using Nethermind.State;

namespace Nethermind.Eez.Follower.RollupX;

internal sealed class NativeParentHistory(IStateReader state, EezChainRules rules)
{
    private readonly RollupXSchedule _schedule = rules.Schedule!;

    internal NativeHistoryState ReadParent(BlockHeader parent)
    {
        if (!state.TryGetAccount(parent, EezConstants.L1HistoryAddress, out AccountStruct account) ||
            account.Nonce < 2 || account.CodeHash != NativeProxyHistory.RuntimeHash)
            throw NativeL1Header.Invalid("parent history account differs from the native profile");
        state.GetStorage(parent, EezConstants.L1HistoryAddress, (UInt256)1, out UInt256 storedNumber);
        if (storedNumber > ulong.MaxValue) throw NativeL1Header.Invalid("parent history scalar exceeds uint64");
        state.GetStorage(parent, EezConstants.L1HistoryAddress, NativeHistoryBlockExecutor.HashSlot((ulong)storedNumber), out UInt256 storedHash);
        return NativeProxyHistory.ResolveState((ulong)storedNumber, storedHash.ToValueHash(), _schedule);
    }
}
