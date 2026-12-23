// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core;

namespace Nethermind.Evm;

[InlineArray(4)]
internal struct LowSlotAccounts
{
    internal struct Entry
    {
        public Address? Account;
        public ulong Slots;
    }

    private Entry _first;

    [UnscopedRef]
    internal ref Entry For(Address account) => ref this[account.Bytes[Address.Size - 1] & 3];
}
