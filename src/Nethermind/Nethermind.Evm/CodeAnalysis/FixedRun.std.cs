// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;

namespace Nethermind.Evm.CodeAnalysis;

/// <summary>A straight-line sequence whose stack bounds and execution gas can be checked once at entry.</summary>
internal readonly struct FixedRun(int start, int end, ulong cost, ushort count, ushort need, ushort peak, short delta)
{
    public int Start { get; } = start;
    public int End { get; } = end;
    public ulong Cost { get; } = cost;
    public ushort Count { get; } = count;
    public ushort Need { get; } = need;
    public ushort Peak { get; } = peak;
    public short Delta { get; } = delta;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanEnter(nint head, ulong gas) =>
        (nuint)(head - Need) <= (nuint)(EvmStack.MaxStackSize - 1 - Peak - Need) && gas >= Cost;

    /// <summary>Decodes from a known instruction boundary, stopping before any operation that could still fault.</summary>
    /// <remarks>End is exclusive. A truncated PUSH advances by its full width into the execution padding.</remarks>
    public static bool TryBuild(ReadOnlySpan<byte> code, int start, OpcodeBodySet bodies, out FixedRun run)
    {
        run = default;
        if (bodies.UsesCallDestinations) return false;

        int pc = start;
        int count = 0, need = 0, peak = 0, delta = 0;
        ulong cost = 0;
        while ((uint)pc < (uint)code.Length && count < 128)
        {
            Instruction op = (Instruction)code[pc];
            OpcodeBody body = bodies.Bodies[(byte)op];
            if (!body.IsDefined || body.Flow != OpcodeFlow.Continues || body.Execute == 0) break;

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
        run = new FixedRun(start, pc, cost, (ushort)count, (ushort)need, (ushort)peak, (short)delta);
        return true;
    }
}
