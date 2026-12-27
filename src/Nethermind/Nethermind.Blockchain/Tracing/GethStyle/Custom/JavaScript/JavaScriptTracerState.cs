// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

internal interface IJavaScriptTracerState
{
    UInt256 GetBalance(Address address);
    ulong GetNonce(Address address);
    ReadOnlyMemory<byte> GetCode(Address address);
    UInt256 GetStorage(Address address, UInt256 slot);
    bool Exists(Address address);
}

internal sealed class LocalJavaScriptTracerState(IReadOnlyStateProvider state) : IJavaScriptTracerState
{
    public UInt256 GetBalance(Address address) => state.GetBalance(address);
    public ulong GetNonce(Address address) => state.GetNonce(address);
    public ReadOnlyMemory<byte> GetCode(Address address) => state.GetCode(address);

    public UInt256 GetStorage(Address address, UInt256 slot)
    {
        state.Get(new StorageCell(address, slot), out UInt256 value);
        return value;
    }

    public bool Exists(Address address) => state.AccountExists(address);
}
