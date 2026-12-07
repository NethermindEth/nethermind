// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Facade;

/// <summary>Reads large slot diffs below a disposable call's journal, where its own writes and clears take precedence.</summary>
internal sealed class CallStorageDiffOverlay(StateReadOverlaySlot slot) : IStateReadOverlay, IDisposable
{
    private Dictionary<Address, Dictionary<UInt256, Hash256>>? _diffs;

    public void Add(Address address, Dictionary<UInt256, Hash256> diff)
    {
        if (_diffs is null)
        {
            _diffs = [];
            slot.Arm(this, this);
        }
        _diffs.Add(address, diff);
    }

    public bool TryGetStorage(Address address, in UInt256 index, out UInt256 value)
    {
        if (_diffs!.TryGetValue(address, out Dictionary<UInt256, Hash256>? diff) && diff.TryGetValue(index, out Hash256? hash))
        {
            value = hash.ToUInt256();
            return true;
        }
        value = default;
        return false;
    }

    public bool HasStorage(Address address) => _diffs!.ContainsKey(address);

    public bool TryGetAccount(Address address, Account? underlying, out Account? overlaid)
    {
        overlaid = null;
        return false;
    }

    public void Dispose() => _diffs = null;
}
