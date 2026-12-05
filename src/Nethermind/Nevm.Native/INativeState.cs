// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nevm.Native;

/// <summary>The state an engine runs over, with the direct reads and writes of <c>nevm_get_*</c> and <c>nevm_set_*</c>.</summary>
internal interface INativeState
{
    IWorldStateScopeProvider Provider { get; }

    Account? GetAccount(Address address);

    UInt256 GetStorage(Address address, in UInt256 index);

    void SetAccount(Address address, in UInt256 balance, ulong nonce);

    void SetCode(Address address, byte[] code);

    void SetStorage(Address address, in UInt256 index, in UInt256 value);
}
