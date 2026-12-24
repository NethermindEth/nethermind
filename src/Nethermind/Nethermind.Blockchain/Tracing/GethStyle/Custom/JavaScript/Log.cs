// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using System.Numerics;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Nethermind.Evm;
using Nethermind.Evm.Tracing;

// ReSharper disable InconsistentNaming

namespace Nethermind.Blockchain.Tracing.GethStyle.Custom.JavaScript
{
    public class Log
    {
        public Opcode? op { get; set; }
        public Stack stack { get; set; } = new();
        public Memory memory { get; set; } = new();
        public Contract contract { get; set; } = null!;
        // Geth exposes these through the get* methods only, so JSON.stringify(log) leaves them out.
        [NoScriptAccess]
        public long pc { get; set; }

        [NoScriptAccess]
        public ulong gas { get; set; }
        [NoScriptAccess]
        public ulong? gasCost { get; set; }
        [NoScriptAccess]
        public int depth { get; set; }
        [NoScriptAccess]
        public long refund { get; set; }
        [NoScriptAccess]
        public string? error { get; set; }

        public ulong getPC() => (ulong)pc;
        public ulong getGas() => gas;
        public ulong getCost() => gasCost ?? 0;
        public int getDepth() => depth;
        public ulong getRefund() => (ulong)refund;
        public dynamic getError() => !string.IsNullOrEmpty(error) ? error : Undefined.Value;

        public sealed class Opcode
        {
            // Shared per instruction so each step hands the script an existing host object rather than a new box.
            private static readonly Opcode[] All = CreateAll();
            private static readonly Opcode InactiveVouch = new(Instruction.VOUCH, InstructionNames.GetNameWhenUndefined(Instruction.VOUCH));

            private readonly string _name;

            private Opcode(Instruction value, string name)
            {
                Value = value;
                _name = name;
            }

            [NoScriptAccess]
            public Instruction Value { get; }

            /// <summary>Gets the opcode as Geth names it on the fork of <paramref name="spec"/>.</summary>
            /// <remarks>
            /// Geth names the opcodes it knows on every fork, such as PUSH0 before Shanghai, but has no name for the draft
            /// EIP-8565 VOUCH, so its byte reads as undefined until a fork enables it.
            /// </remarks>
            internal static Opcode Of(Instruction value, IReleaseSpec spec) =>
                value == Instruction.VOUCH && !spec.IsEip8565Enabled ? InactiveVouch : All[(byte)value];

            private static Opcode[] CreateAll()
            {
                Opcode[] all = new Opcode[byte.MaxValue + 1];
                for (int i = 0; i < all.Length; i++)
                {
                    Instruction value = (Instruction)i;
                    all[i] = new Opcode(value, OpcodeJsonNames.GetName(value));
                }
                return all;
            }

            public int toNumber() => (int)Value;
            public string toString() => _name;
            public bool isPush() => Value is >= Instruction.PUSH0 and <= Instruction.PUSH32;
        }

        public class Stack
        {
            /// <summary>Position of a salted create's salt, counted from the top of the stack.</summary>
            internal const int SaltIndex = 3;

            internal TraceStack Items;
            internal Engine? InputErrorEngine { get; set; }

            /// <summary>The salt of the CREATE2 or TCREATE being traced, read before the opcode runs.</summary>
            /// <remarks>
            /// The handler can reverse the salt slot when popping it and can reuse it for a zero result. Save the entry
            /// value for later callbacks.
            /// </remarks>
            internal UInt256? Salt;

            public int length() => Items.Count;
            public IJavaScriptObject peek(int index)
            {
                if (InputErrorEngine is not null && (index < 0 || index >= Items.Count))
                {
                    InputErrorEngine.AbortInput($"tracer accessed out of bound stack: size {Items.Count}, index {index}");
                    return null!;
                }
                return index == SaltIndex && Salt is UInt256 salt
                    ? salt.ToBigInteger()
                    : new BigInteger(Items[^(index + 1)].Span, true, true).ToBigInteger();
            }
        }

        public class Memory
        {
            [NoScriptAccess]
            public TraceMemory MemoryTrace;
            internal Engine? InputErrorEngine { get; set; }

            public int length() => (int)MemoryTrace.Size;

            public ITypedArray<byte> slice(long start, long end)
            {
                if (InputErrorEngine is not null)
                {
                    if (start == end) return Array.Empty<byte>().ToTypedScriptArray();
                    if (start < 0 || end < start)
                    {
                        InputErrorEngine.AbortInput($"tracer accessed out of bound memory: offset {start}, end {end}");
                        return null!;
                    }
                    if ((ulong)end > MemoryTrace.Size && (ulong)end - MemoryTrace.Size > MemorySizes.MiB)
                    {
                        InputErrorEngine.AbortInput($"reached limit for padding memory slice: {(ulong)end - MemoryTrace.Size}");
                        return null!;
                    }
                    if (end > Array.MaxLength)
                    {
                        InputErrorEngine.AbortInput($"tracer accessed out of bound memory: offset {start}, end {end}");
                        return null!;
                    }
                }
                if (start < 0 || end < start || end > Array.MaxLength)
                {
                    throw new ArgumentOutOfRangeException(nameof(start), $"tracer accessed out of bound memory: offset {start}, end {end}");
                }

                int length = (int)(end - start);
                return MemoryTrace.Slice((int)start, length, limit: InputErrorEngine is null).ToTypedScriptArray();
            }

            public IJavaScriptObject getUint(int offset)
            {
                if (InputErrorEngine is not null && (offset < 0 || (ulong)offset + EvmPooledMemory.WordSize > MemoryTrace.Size))
                {
                    InputErrorEngine.AbortInput($"tracer accessed out of bound memory: available {MemoryTrace.Size}, offset {offset}, size {EvmPooledMemory.WordSize}");
                    return null!;
                }
                return (InputErrorEngine is null
                    ? MemoryTrace.GetUint(offset)
                    : new BigInteger(MemoryTrace.Slice(offset, EvmPooledMemory.WordSize, limit: false), true, true)).ToBigInteger();
            }
        }

        public sealed class Contract(Address caller, Address address, UInt256 value, ReadOnlyMemory<byte>? input)
        {
            private readonly UInt256 _value = value;
            private readonly Address _address = address;
            private readonly ReadOnlyMemory<byte>? _input = input;
            private IJavaScriptObject? _valueConverted;
            [NoScriptAccess]
            public Address Caller { get; } = caller;

            public ITypedArray<byte> getAddress() => _address.Bytes.ToTypedScriptArray();
            public ITypedArray<byte> getCaller() => Caller.Bytes.ToTypedScriptArray();
            public object getInput() => _input?.ToTypedScriptArray() ?? (object)Undefined.Value;

            public IJavaScriptObject getValue() => _valueConverted ??= _value.ToBigInteger();
        }
    }
}
