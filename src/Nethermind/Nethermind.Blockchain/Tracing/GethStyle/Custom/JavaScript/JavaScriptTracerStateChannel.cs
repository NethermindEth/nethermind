// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.IO;
using Nethermind.Core;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

// One state read may be in flight while the host waits for a JavaScript callback.
internal sealed class JavaScriptTracerStateChannel(Stream input, Stream output, Action? beginRequest = null) : IJavaScriptTracerState
{
    private const int WordSize = 32;
    private const int RequestSize = 1 + Address.Size + WordSize;
    internal const int MaxCodeBytes = 16 * 1024 * 1024;

    private enum Read : byte
    {
        Balance,
        Nonce,
        Code,
        Storage,
        Exists,
        Precompile,
    }

    public UInt256 GetBalance(Address address) => ReadWord(Read.Balance, address);
    public UInt256 GetStorage(Address address, UInt256 slot) => ReadWord(Read.Storage, address, slot);

    public ulong GetNonce(Address address)
    {
        WriteRequest(Read.Nonce, address);
        Span<byte> response = stackalloc byte[sizeof(ulong)];
        input.ReadExactly(response);
        return BinaryPrimitives.ReadUInt64LittleEndian(response);
    }

    public ReadOnlyMemory<byte> GetCode(Address address)
    {
        WriteRequest(Read.Code, address);
        Span<byte> length = stackalloc byte[sizeof(int)];
        input.ReadExactly(length);
        int bytes = BinaryPrimitives.ReadInt32LittleEndian(length);
        if ((uint)bytes > MaxCodeBytes) throw new InvalidDataException("Invalid JavaScript tracer code length.");
        if (bytes == 0) return ReadOnlyMemory<byte>.Empty;
        byte[] code = GC.AllocateUninitializedArray<byte>(bytes);
        input.ReadExactly(code);
        return code;
    }

    public bool Exists(Address address) => ReadStatus(Read.Exists, address);

    public bool IsPrecompile(Address address) => ReadStatus(Read.Precompile, address);

    private bool ReadStatus(Read operation, Address address)
    {
        WriteRequest(operation, address);
        return input.ReadByte() switch
        {
            0 => false,
            1 => true,
            -1 => throw new EndOfStreamException(),
            _ => throw new InvalidDataException("Invalid JavaScript tracer account status."),
        };
    }

    public void ServeRead(IJavaScriptTracerState state, Func<Address, bool>? isPrecompile = null)
    {
        Span<byte> request = stackalloc byte[RequestSize];
        input.ReadExactly(request);
        Read operation = (Read)request[0];
        Address address = new(request.Slice(1, Address.Size));
        Span<byte> response = stackalloc byte[WordSize];
        switch (operation)
        {
            case Read.Balance:
                state.GetBalance(address).ToBigEndian(response);
                output.Write(response);
                break;
            case Read.Nonce:
                BinaryPrimitives.WriteUInt64LittleEndian(response, state.GetNonce(address));
                output.Write(response[..sizeof(ulong)]);
                break;
            case Read.Code:
                ReadOnlySpan<byte> code = state.GetCode(address).Span;
                if (code.Length > MaxCodeBytes) throw new InvalidDataException("JavaScript tracer code exceeds the channel limit.");
                BinaryPrimitives.WriteInt32LittleEndian(response, code.Length);
                output.Write(response[..sizeof(int)]);
                output.Write(code);
                break;
            case Read.Storage:
                UInt256 slot = new(request[(1 + Address.Size)..], isBigEndian: true);
                state.GetStorage(address, slot).ToBigEndian(response);
                output.Write(response);
                break;
            case Read.Exists:
                output.WriteByte(state.Exists(address) ? (byte)1 : (byte)0);
                break;
            case Read.Precompile when isPrecompile is not null:
                output.WriteByte(isPrecompile(address) ? (byte)1 : (byte)0);
                break;
            default:
                throw new InvalidDataException("Invalid JavaScript tracer state request.");
        }

        output.Flush();
    }

    private UInt256 ReadWord(Read operation, Address address, UInt256 slot = default)
    {
        WriteRequest(operation, address, slot);
        Span<byte> response = stackalloc byte[WordSize];
        input.ReadExactly(response);
        return new UInt256(response, isBigEndian: true);
    }

    private void WriteRequest(Read operation, Address address, UInt256 slot = default)
    {
        beginRequest?.Invoke();
        Span<byte> request = stackalloc byte[RequestSize];
        request[0] = (byte)operation;
        address.Bytes.CopyTo(request.Slice(1, Address.Size));
        slot.ToBigEndian(request[(1 + Address.Size)..]);
        output.Write(request);
        output.Flush();
    }
}
