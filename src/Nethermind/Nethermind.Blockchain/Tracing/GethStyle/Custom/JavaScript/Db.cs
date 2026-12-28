// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Microsoft.ClearScript.JavaScript;
using Nethermind.Core.Buffers;
using Nethermind.Evm.State;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

public class Db
{
    private readonly IJavaScriptTracerState _state;

    public Db(IWorldState worldState) : this(new LocalJavaScriptTracerState(worldState)) { }

    internal Db(IJavaScriptTracerState state) => _state = state;
    internal IJavaScriptTracerState State => _state;

    public IJavaScriptObject getBalance(object address) => _state.GetBalance(address.ToAddress()).ToBigInteger();

    public ulong getNonce(object address) => _state.GetNonce(address.ToAddress());

    public ITypedArray<byte> getCode(object address) => _state.GetCode(address.ToAddress()).ToTypedScriptArray();

    public ITypedArray<byte> getState(object address, object index)
    {
        using ArrayPoolDisposableReturn handle = ArrayPoolDisposableReturn.Rent(32, out byte[] array);

        UInt256 value = _state.GetStorage(address.ToAddress(), new UInt256(index.ToBytes(), isBigEndian: true));
        value.ToBigEndian(array);
        return array.ToTypedScriptArray();
    }

    public bool exists(object address) => _state.Exists(address.ToAddress());
}
