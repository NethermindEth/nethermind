// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

public record CallFrame
{
    [NoScriptAccess]
    public string? Type { get; set; }

    [NoScriptAccess]
    public Address From
    {
        get => _from;
        set
        {
            _from = value;
            _fromConverted = null;
        }
    }

    [NoScriptAccess]
    public Address To
    {
        get => _to;
        set
        {
            _to = value;
            _toConverted = null;
        }
    }

    [NoScriptAccess]
    public ReadOnlyMemory<byte> Input
    {
        get => _input;
        set
        {
            _input = value;
            _inputConverted = null;
        }
    }

    [NoScriptAccess]
    public ulong Gas { get; set; }

    [NoScriptAccess]
    public UInt256? Value
    {
        get => _value;
        set
        {
            _value = value;
            _valueConverted = null;
        }
    }

    private ITypedArray<byte>? _fromConverted;
    private ITypedArray<byte>? _toConverted;
    private ITypedArray<byte>? _inputConverted;
    private dynamic? _valueConverted;
    private Address _from = Address.Zero;
    private Address _to = Address.Zero;
    private ReadOnlyMemory<byte> _input;
    private UInt256? _value;

    // ReSharper disable InconsistentNaming
    public string? getType() => Type;
    public ITypedArray<byte> getFrom() => _fromConverted ??= From.Bytes.ToTypedScriptArray();
    public ITypedArray<byte> getTo() => _toConverted ??= To.Bytes.ToTypedScriptArray();
    public ITypedArray<byte> getInput() => _inputConverted ??= Input.ToTypedScriptArray();
    public ulong getGas() => Gas;
    public dynamic getValue() => (_valueConverted ??= Value?.ToBigInteger()) ?? Undefined.Value;
    // ReSharper restore InconsistentNaming
}
