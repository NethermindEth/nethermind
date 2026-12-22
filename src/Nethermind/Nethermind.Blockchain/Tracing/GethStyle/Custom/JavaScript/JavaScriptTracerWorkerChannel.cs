// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.IO;
using Nethermind.Blockchain.Tracing.ParityStyle;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

internal sealed class JavaScriptTracerWorkerChannel(Stream input, Stream output)
{
    internal enum Message : byte
    {
        Ready = 1,
        Compile = 2,
        CompileResult = 3,
        Shutdown = 4,
        BeginTransaction = 5,
        BeginTransactionResult = 6,
        EndTransaction = 7,
        ReadState = 8,
        InvokeResult = 9,
        Result = 10,
        InvokeError = 11,
        InvokeSetup = 12,
        InvokeEnter = 13,
        InvokeExit = 14,
        InvokeStep = 15,
        InvokePostStep = 16,
        InvokeFault = 17,
        ReadStackWord = 18,
        ReadMemory = 19,
        StackWord = 20,
        Memory = 21,
        FatalError = 22,
        BeginTransactionError = 23,
        ResultBudgetExceeded = 24,
        /// <summary>Optional, before <see cref="Compile"/>: the collection and <c>JSON.parse</c> limits, each a little-endian int.</summary>
        Limits = 25,
    }

    public void Write(Message message, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[1 + sizeof(int)];
        header[0] = (byte)message;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], payload.Length);
        output.Write(header);
        output.Write(payload);
        output.Flush();
    }

    public byte[] Read(Message expected, int maxLength)
    {
        Message message = ReadHeader(out int length);
        if (message != expected) throw new InvalidDataException("Unexpected JavaScript tracer worker message.");
        return ReadPayload(length, maxLength);
    }

    public Message ReadHeader(out int length)
    {
        Span<byte> header = stackalloc byte[1 + sizeof(int)];
        input.ReadExactly(header);
        length = BinaryPrimitives.ReadInt32LittleEndian(header[1..]);
        return (Message)header[0];
    }

    public byte[] ReadPayload(int length, int maxLength, TraceDataBudget budget)
    {
        if (length < 0)
        {
            throw new InvalidDataException("Invalid JavaScript tracer worker message.");
        }

        if (!budget.TryAdd(length)) throw budget.CreateLimitException();
        try
        {
            return ReadPayload(length, maxLength);
        }
        catch
        {
            budget.Release(length);
            throw;
        }
    }

    public byte[] ReadPayload(int length, int maxLength)
    {
        if (length < 0 || length > maxLength)
        {
            throw new InvalidDataException("Invalid JavaScript tracer worker message.");
        }

        if (length == 0) return [];
        byte[] payload = GC.AllocateUninitializedArray<byte>(length);
        input.ReadExactly(payload);
        return payload;
    }
}
