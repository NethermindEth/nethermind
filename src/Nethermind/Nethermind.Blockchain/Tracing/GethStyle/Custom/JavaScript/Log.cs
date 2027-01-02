// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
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
        public Stack stack { get; } = new();
        public Memory memory { get; } = new();
        internal Contract CurrentContract { get; set; } = null!;
        public Contract contract
        {
            get
            {
                CurrentContract?.RetainInput();
                return CurrentContract!;
            }
            set => CurrentContract = value;
        }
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
        public ITypedArray<byte> getContractAddress() => CurrentContract.getAddress();

        public sealed class Opcode
        {
            // Shared per instruction so each step hands the script an existing host object rather than a new box.
            private static readonly Opcode[] All = CreateAll();
            private static readonly Opcode InactiveVouch = new(Instruction.VOUCH, InstructionNames.GetNameWhenUndefined(Instruction.VOUCH));
            private static readonly Opcode InactiveKeccakF1600 = new(Instruction.KECCAKF1600, InstructionNames.GetNameWhenUndefined(Instruction.KECCAKF1600));

            private readonly string _name;

            private Opcode(Instruction value, string name)
            {
                Value = value;
                _name = name;
            }

            [NoScriptAccess]
            public Instruction Value { get; }

            /// <summary>Whether the opcode is named as undefined because the traced fork has not enabled it.</summary>
            /// <remarks>The JavaScript tracer worker gets this with the byte, so it names the opcode as the host does.</remarks>
            internal bool IsUndefinedOnFork => ReferenceEquals(this, InactiveVouch) || ReferenceEquals(this, InactiveKeccakF1600);

            /// <summary>Gets the opcode as Geth names it on a fork that enables EIP-8565 and EIP-8563 or not.</summary>
            /// <remarks>
            /// Geth names the opcodes it knows on every fork, such as PUSH0 before Shanghai, but has no name for the draft
            /// EIP-8565 VOUCH and EIP-8563 KECCAKF1600, so their bytes read as undefined until a fork enables them.
            /// </remarks>
            internal static Opcode Of(Instruction value, bool eip8565Enabled = false, bool eip8563Enabled = false) =>
                value == Instruction.VOUCH && !eip8565Enabled ? InactiveVouch
                : value == Instruction.KECCAKF1600 && !eip8563Enabled ? InactiveKeccakF1600
                : All[(byte)value];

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
            internal Func<int, byte[]>? ReadWord { get; set; }
            internal int RemoteCount { get; set; }

            /// <summary>The salt of the CREATE2 or TCREATE being traced, read before the opcode runs.</summary>
            /// <remarks>
            /// The handler can reverse the salt slot when popping it and can reuse it for a zero result. Save the entry
            /// value for later callbacks.
            /// </remarks>
            internal UInt256? Salt;

            public int length() => ReadWord is null ? Items.Count : RemoteCount;
            public IJavaScriptObject peek(int index)
            {
                if (InputErrorEngine is not null && (index < 0 || index >= length()))
                {
                    InputErrorEngine.AbortInput($"tracer accessed out of bound stack: size {length()}, index {index}");
                    return null!;
                }
                if (index == SaltIndex && Salt is UInt256 salt)
                {
                    return salt.ToBigInteger();
                }
                if (ReadWord is { } readWord)
                {
                    ArgumentOutOfRangeException.ThrowIfNegative(index);
                    ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, RemoteCount);
                    return new BigInteger(readWord(index), true, true).ToBigInteger();
                }
                return new BigInteger(Items[^(index + 1)].Span, true, true).ToBigInteger();
            }
        }

        public class Memory
        {
            internal TraceMemory MemoryTrace;
            internal Engine? InputErrorEngine { get; set; }
            internal Func<int, int, byte[]>? ReadBytes { get; set; }
            internal ulong RemoteSize { get; set; }

            internal ulong Size => ReadBytes is null ? MemoryTrace.Size : RemoteSize;
            public int length() => (int)Size;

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
                    if ((ulong)end > Size && (ulong)end - Size > MemorySizes.MiB)
                    {
                        InputErrorEngine.AbortInput($"reached limit for padding memory slice: {(ulong)end - Size}");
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
                if (ReadBytes is { } readBytes) return readBytes((int)start, length).ToTypedScriptArray();
                return MemoryTrace.Slice((int)start, length, limit: InputErrorEngine is null).ToTypedScriptArray();
            }

            public IJavaScriptObject getUint(int offset)
            {
                if (offset < 0 || (ulong)offset + EvmPooledMemory.WordSize > Size)
                {
                    string message = $"tracer accessed out of bound memory: available {Size}, offset {offset}, size {EvmPooledMemory.WordSize}";
                    if (InputErrorEngine is null) throw new ArgumentOutOfRangeException(nameof(offset), message);
                    InputErrorEngine.AbortInput(message);
                    return null!;
                }
                if (ReadBytes is { } readBytes)
                    return new BigInteger(readBytes(offset, EvmPooledMemory.WordSize), true, true).ToBigInteger();
                return (InputErrorEngine is null
                    ? MemoryTrace.GetUint(offset)
                    : new BigInteger(MemoryTrace.Slice(offset, EvmPooledMemory.WordSize, limit: false), true, true)).ToBigInteger();
            }
        }

        public sealed class Contract(Address caller, Address address, UInt256 value, ReadOnlyMemory<byte>? input, bool borrowedInput = false)
        {
            /// <summary>Creates a contract view that owns its input.</summary>
            public Contract(Address caller, Address address, UInt256 value, ReadOnlyMemory<byte>? input)
                : this(caller, address, value, input, borrowedInput: false)
            {
            }

            private readonly UInt256 _value = value;
            private readonly Address _address = address;
            private ReadOnlyMemory<byte>? _input = input;
            private bool _borrowedInput = borrowedInput;
            private IJavaScriptObject? _valueConverted;
            [NoScriptAccess]
            public Address Caller { get; } = caller;
            internal int WorkerId { get; set; }
            internal UInt256 Value => _value;
            internal Address Address => _address;
            internal ReadOnlyMemory<byte>? Input => _input;

            internal void RetainInput()
            {
                if (!_borrowedInput) return;
                _input = _input?.ToArray();
                _borrowedInput = false;
            }

            public ITypedArray<byte> getAddress() => _address.Bytes.ToTypedScriptArray();
            public ITypedArray<byte> getCaller() => Caller.Bytes.ToTypedScriptArray();
            public object getInput() => _input?.ToTypedScriptArray() ?? (object)Undefined.Value;

            public IJavaScriptObject getValue() => _valueConverted ??= _value.ToBigInteger();
        }
    }
}
