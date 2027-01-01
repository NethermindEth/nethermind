// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.ClearScript;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm;
using Nethermind.Int256;

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript;

internal static class JavaScriptTracerWorkerContext
{
    internal const int MaxFrameBytes = 32 * 1024 * 1024;

    /// <remarks>Callbacks write into the worker's reused buffer, so none copies its payload out of a stream of its own.</remarks>
    internal static void Write(BinaryWriter writer, Context context, int resultLimit = MaxFrameBytes, bool requestLimit = false)
    {
        writer.Write(resultLimit);
        writer.Write(requestLimit);
        writer.Write(context.type);
        WriteAddress(writer, context.From);
        WriteAddress(writer, context.To);
        WriteAddress(writer, context.Coinbase);
        writer.Write(context.Input.Length);
        writer.Write(context.Input.Span);
        writer.Write(context.Output?.Length ?? -1);
        if (context.Output is { } output) writer.Write(output);
        writer.Write(context.gas);
        writer.Write(context.gasUsed);
        writer.Write(context.block);
        writer.Write(context.txIndex ?? -1);
        WriteHash(writer, context.BlockHash);
        WriteHash(writer, context.TxHash);
        WriteWord(writer, context.GasPrice);
        WriteWord(writer, context.Value);
        object? error = context.error;
        if (ReferenceEquals(error, Undefined.Value))
        {
            writer.Write((byte)0);
        }
        else if (error is string message)
        {
            writer.Write((byte)1);
            writer.Write(message);
        }
        else
        {
            writer.Write((byte)2);
        }
    }

    internal static Context Decode(byte[] payload, out int resultLimit, out bool requestLimit)
    {
        using MemoryStream stream = new(payload, writable: false);
        using BinaryReader reader = new(stream);
        resultLimit = reader.ReadInt32();
        requestLimit = reader.ReadBoolean();
        if ((uint)resultLimit > MaxFrameBytes)
            throw new InvalidDataException("Invalid JavaScript tracer result limit.");
        Context context = new()
        {
            type = reader.ReadString(),
            From = ReadAddress(reader),
            To = ReadAddress(reader),
            Coinbase = ReadAddress(reader),
            Input = ReadBytes(reader, reader.ReadInt32()),
        };
        int outputLength = reader.ReadInt32();
        if (outputLength != -1) context.Output = ReadBytes(reader, outputLength);
        context.gas = reader.ReadUInt64();
        context.gasUsed = reader.ReadUInt64();
        context.block = reader.ReadUInt64();
        int txIndex = reader.ReadInt32();
        context.txIndex = txIndex < 0 ? null : txIndex;
        context.BlockHash = ReadHash(reader);
        context.TxHash = ReadHash(reader);
        context.GasPrice = ReadWord(reader);
        context.Value = ReadWord(reader);
        context.error = reader.ReadByte() switch
        {
            0 => Undefined.Value,
            1 => reader.ReadString(),
            2 => null,
            _ => throw new InvalidDataException("Invalid JavaScript tracer execution error."),
        };

        if (stream.Position != stream.Length) throw new InvalidDataException("Unexpected data in JavaScript tracer context.");
        return context;
    }

    internal static void Write(BinaryWriter writer, CallFrame frame)
    {
        writer.Write(frame.Type ?? string.Empty);
        WriteAddress(writer, frame.From);
        WriteAddress(writer, frame.To);
        WriteBytes(writer, frame.Input);
        writer.Write(frame.Gas);
        writer.Write(frame.Value.HasValue);
        if (frame.Value is { } value) WriteWord(writer, value);
    }

    internal static void Decode(byte[] payload, CallFrame frame)
    {
        using BinaryReader reader = new(new MemoryStream(payload, writable: false));
        frame.Type = reader.ReadString();
        frame.From = ReadAddress(reader)!;
        frame.To = ReadAddress(reader)!;
        frame.Input = ReadBytes(reader, reader.ReadInt32());
        frame.Gas = reader.ReadUInt64();
        frame.Value = reader.ReadBoolean() ? ReadWord(reader) : null;
    }

    internal static void Write(BinaryWriter writer, FrameResult frame, int depth = 0, Log.Contract? contract = null, bool writeContract = false)
    {
        writer.Write(frame.GasUsed);
        WriteBytes(writer, frame.Output);
        WriteString(writer, frame.Error);
        writer.Write(depth);
        WriteContract(writer, contract, writeContract);
    }

    internal static void Decode(byte[] payload, FrameResult frame, Log log, List<(int Id, Log.Contract? Contract)> contracts, int maxDepth)
    {
        using BinaryReader reader = new(new MemoryStream(payload, writable: false));
        frame.GasUsed = reader.ReadUInt64();
        frame.Output = ReadBytes(reader, reader.ReadInt32());
        frame.Error = ReadString(reader);
        int depth = reader.ReadInt32();
        ReadContract(reader, log, contracts, depth, maxDepth);
    }

    internal static void WriteLog(BinaryWriter writer, Log log, bool writeContract)
    {
        writer.Write(log.op is { } opcode ? (int)opcode.Value : -1);
        writer.Write(log.op?.IsUndefinedOnFork == true);
        writer.Write(log.pc);
        writer.Write(log.gas);
        writer.Write(log.gasCost.HasValue);
        if (log.gasCost is { } gasCost) writer.Write(gasCost);
        writer.Write(log.depth);
        writer.Write(log.refund);
        WriteString(writer, log.error);
        writer.Write(log.stack.length());
        writer.Write(log.memory.Size);
        WriteContract(writer, log.CurrentContract, writeContract);
    }

    private static void WriteContract(BinaryWriter writer, Log.Contract? contract, bool writeContract)
    {
        writer.Write(contract?.WorkerId ?? 0);
        writer.Write(writeContract && contract is not null);
        if (writeContract && contract is not null)
        {
            WriteAddress(writer, contract.Caller);
            WriteAddress(writer, contract.Address);
            WriteWord(writer, contract.Value);
            if (contract.Input is { } input) WriteBytes(writer, input);
            else writer.Write(-1);
        }
    }

    internal static void ReadLog(byte[] payload, Log log, List<(int Id, Log.Contract? Contract)> contracts, int maxDepth)
    {
        using BinaryReader reader = new(new MemoryStream(payload, writable: false));
        int opcode = reader.ReadInt32();
        bool undefinedOnFork = reader.ReadBoolean();
        log.op = opcode < 0 ? null : Log.Opcode.Of((Instruction)opcode, eip8565Enabled: !undefinedOnFork, eip8563Enabled: !undefinedOnFork);
        log.pc = reader.ReadInt64();
        log.gas = reader.ReadUInt64();
        log.gasCost = reader.ReadBoolean() ? reader.ReadUInt64() : null;
        log.depth = reader.ReadInt32();
        log.refund = reader.ReadInt64();
        log.error = ReadString(reader);
        log.stack.RemoteCount = reader.ReadInt32();
        log.memory.RemoteSize = reader.ReadUInt64();
        ReadContract(reader, log, contracts, log.depth, maxDepth);
    }

    private static void ReadContract(BinaryReader reader, Log log, List<(int Id, Log.Contract? Contract)> contracts, int depth, int maxDepth)
    {
        int contractId = reader.ReadInt32();
        if ((uint)depth > (uint)maxDepth) throw new InvalidDataException("Invalid JavaScript tracer call depth.");
        int retained = depth + 1;
        if (contracts.Count > retained) contracts.RemoveRange(retained, contracts.Count - retained);
        while (contracts.Count < retained) contracts.Add(default);
        if (reader.ReadBoolean())
        {
            Address caller = ReadAddress(reader)!;
            Address address = ReadAddress(reader)!;
            UInt256 value = ReadWord(reader);
            int length = reader.ReadInt32();
            ReadOnlyMemory<byte>? input = length == -1 ? null : ReadBytes(reader, length);
            contracts[depth] = (contractId, new(caller, address, value, input));
        }
        else if (contractId != 0 && contracts[depth].Id != contractId)
        {
            throw new InvalidDataException("Unknown JavaScript tracer contract.");
        }
        log.contract = contractId == 0 ? null! : contracts[depth].Contract!;
    }

    private static void WriteBytes(BinaryWriter writer, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length >= MaxFrameBytes)
            throw new InvalidDataException("The JavaScript tracer frame exceeds the worker limit.");
        writer.Write(bytes.Length);
        writer.Write(bytes.Span);
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null) writer.Write(value);
    }

    private static string? ReadString(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;

    private static void WriteAddress(BinaryWriter writer, Address? address)
    {
        writer.Write(address is not null);
        if (address is not null) writer.Write(address.Bytes);
    }

    private static Address? ReadAddress(BinaryReader reader) =>
        reader.ReadBoolean() ? new Address(ReadBytes(reader, Address.Size)) : null;

    private static void WriteHash(BinaryWriter writer, Hash256? hash)
    {
        writer.Write(hash is not null);
        if (hash is not null) writer.Write(hash.Bytes);
    }

    private static Hash256? ReadHash(BinaryReader reader) =>
        reader.ReadBoolean() ? new Hash256(ReadBytes(reader, Keccak.Size)) : null;

    private static void WriteWord(BinaryWriter writer, UInt256 word)
    {
        Span<byte> bytes = stackalloc byte[32];
        word.ToBigEndian(bytes);
        writer.Write(bytes);
    }

    private static UInt256 ReadWord(BinaryReader reader)
    {
        Span<byte> word = stackalloc byte[32];
        reader.BaseStream.ReadExactly(word);
        return new UInt256(word, isBigEndian: true);
    }

    private static byte[] ReadBytes(BinaryReader reader, int length)
    {
        Stream stream = reader.BaseStream;
        if (length < 0 || length > stream.Length - stream.Position)
            throw new InvalidDataException("Invalid byte array in JavaScript tracer context.");

        if (length == 0) return [];
        byte[] bytes = GC.AllocateUninitializedArray<byte>(length);
        stream.ReadExactly(bytes);
        return bytes;
    }
}
