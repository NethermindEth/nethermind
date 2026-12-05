// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nevm.Native;

/// <summary>The state of an engine created without callbacks: an <see cref="InMemoryDb"/>.</summary>
internal sealed class InMemoryState : INativeState
{
    private readonly InMemoryDb _db = new();

    public IWorldStateScopeProvider Provider => _db;

    public Account? GetAccount(Address address) => _db.GetAccount(address);

    public UInt256 GetStorage(Address address, in UInt256 index) => _db.GetStorage(address, index);

    public void SetAccount(Address address, in UInt256 balance, ulong nonce) => _db.WithAccount(address, balance, nonce);

    public void SetCode(Address address, byte[] code) => _db.WithCode(address, code);

    public void SetStorage(Address address, in UInt256 index, in UInt256 value) => _db.WithStorage(address, index, value);
}
