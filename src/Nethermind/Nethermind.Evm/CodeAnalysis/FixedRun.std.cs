// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;

namespace Nethermind.Evm.CodeAnalysis;

/// <summary>A straight-line sequence whose stack bounds and execution gas can be checked once at entry.</summary>
internal readonly struct FixedRun(int start, int end, ulong cost, ushort count, ushort need, ushort peak, short delta, uint suffix)
{
    public const int MaxCount = 128;
    public const int SelectorBytes = 11;
    public const int SelectorOps = 5;
    public const ulong SelectorGas = 4 * GasCostOf.VeryLow + GasCostOf.JumpI;

    public int Start { get; } = start;
    public int End { get; } = end;
    public ulong Cost { get; } = cost;
    public ushort Count { get; } = count;
    public ushort Need { get; } = need;
    public ushort Peak { get; } = peak;
    public short Delta { get; } = delta;

    // Match decoded opcodes, since the same bytes can occur inside a PUSH immediate.
    public bool EndsInSelector => (suffix & 0xffffff) == ((uint)Instruction.DUP1 << 16 | (uint)Instruction.PUSH4 << 8 | (uint)Instruction.EQ);

    /// <summary>Includes a PUSH2, its jump and the validated marker on the taken edge.</summary>
    public FixedRun WithJump(bool conditional, int extraSelectors)
    {
        checked
        {
            int inputs = conditional ? 1 : 0;
            // Every extra selector arm reuses the first arm's stack bounds and leaves the selector in place.
            return new FixedRun(Start, End + 4 + extraSelectors * SelectorBytes,
                Cost + GasCostOf.VeryLow + (conditional ? GasCostOf.JumpI : GasCostOf.Jump) + GasCostOf.JumpDest + (ulong)extraSelectors * SelectorGas,
                (ushort)(Count + 3 + extraSelectors * SelectorOps), (ushort)Math.Max(Need, inputs - Delta), (ushort)Math.Max(Peak, Delta + 1),
                (short)(Delta - inputs), 0);
        }
    }

    /// <summary>Decodes from a known instruction boundary, stopping before any operation that could still fault.</summary>
    /// <remarks>End is exclusive. A truncated PUSH advances by its full width into the execution padding.</remarks>
    public static bool TryBuild(ReadOnlySpan<byte> code, int start, OpcodeBodySet bodies, Span<nint> handlers, out int last, out FixedRun run)
    {
        run = default;
        last = start;
        if (bodies.UsesCallDestinations) return false;

        int pc = start;
        int count = 0, need = 0, peak = 0, delta = 0;
        ulong cost = 0;
        uint suffix = 0;
        while ((uint)pc < (uint)code.Length && count < MaxCount)
        {
            Instruction op = (Instruction)code[pc];
            OpcodeBody body = bodies[op];
            if (body.Prepaid == 0) break;

            // Fallthrough pays for the marker. A taken jump already paid it and enters the same suffix at pc + 1.
            if (op == Instruction.JUMPDEST && pc != start) break;
            int next = pc + 1;
            if (op is >= Instruction.PUSH1 and <= Instruction.PUSH32)
                next += op - Instruction.PUSH0;

            ulong price = body.FixedGas;
            if (op == Instruction.PUSH2)
            {
                // The dispatch body owns a following jump. Only the standalone push can run precharged.
                if (next < code.Length && (Instruction)code[next] is Instruction.JUMP or Instruction.JUMPI) break;
                price = GasCostOf.VeryLow;
            }
            else if (!body.HasCheckedBody || body.MayJump || price == ulong.MaxValue
                || op == Instruction.MUL && next < code.Length && code[next] == (byte)Instruction.ADD)
                break;

            if (price > ulong.MaxValue - cost) break;
            last = pc;
            suffix = (suffix << 8) | (byte)op;
            handlers[count] = body.Prepaid;
            checked
            {
                need = Math.Max(need, body.StackInputs - delta);
                delta += body.StackGrowth;
                peak = Math.Max(peak, delta);
                cost += price;
                count++;
            }
            pc = next;
            // GAS must see its own remaining gas, with no later instructions prepaid.
            if (op is Instruction.GAS or Instruction.JUMPDEST) break;
        }

        if (count == 0 || need + peak >= EvmStack.MaxStackSize) return false;
        run = new FixedRun(start, pc, cost, (ushort)count, (ushort)need, (ushort)peak, (short)delta, suffix);
        return true;
    }
}
