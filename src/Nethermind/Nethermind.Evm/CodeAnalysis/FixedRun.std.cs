// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Host = Nethermind.Evm.VirtualMachine<Nethermind.Evm.GasPolicy.EthereumGasPolicy>;

namespace Nethermind.Evm.CodeAnalysis;

/// <summary>A straight-line sequence whose stack bounds and execution gas can be checked once at entry.</summary>
internal readonly struct FixedRun(int start, int end, ulong cost, ushort count, ushort need, ushort peak, short delta, ulong suffix, int emitted)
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
    public int Emitted { get; } = emitted;

    // Match decoded opcodes, since the same bytes can occur inside a PUSH immediate.
    public bool EndsInSelector => (suffix & 0xffff00) == ((uint)Instruction.DUP1 << 16 | (uint)Instruction.PUSH4 << 8)
        && (Instruction)(suffix & 0xff) is Instruction.EQ or Instruction.GT;

    public bool EndsInInvertedLt => (suffix & 0xffff) == ((uint)Instruction.LT << 8 | (uint)Instruction.ISZERO);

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
                (short)(Delta - inputs), 0, Emitted);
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
        ulong suffix = 0;
        int emitted = 0, maskWidth = 0, popCount = 0;
        while ((uint)pc < (uint)code.Length && count < MaxCount)
        {
            Instruction op = (Instruction)code[pc];
            OpcodeBody body = bodies[op];
            nint handler = body.Prepaid;
            if (handler == 0) break;

            // Fallthrough pays for the marker. A taken jump already paid it and enters the same suffix at pc + 1.
            if (op == Instruction.JUMPDEST && pc != start) break;
            int width = (int)op - (int)Instruction.PUSH0;
            int next = pc + 1 + ((uint)width <= 32 ? width : 0);

            ulong price = body.FixedGas;
            if (op == Instruction.PUSH2)
            {
                // The dispatch body owns a following jump. Only the standalone push can run precharged.
                if ((uint)next < (uint)code.Length && (Instruction)code[next] is Instruction.JUMP or Instruction.JUMPI) break;
                price = GasCostOf.VeryLow;
            }
            else if (price == ulong.MaxValue) break;

            ulong nextCost = unchecked(cost + price);
            if (nextCost < cost) break;
            cost = nextCost;
            last = pc;
            suffix = (suffix << 8) | (byte)op;
            int previousMask = maskWidth;
            maskWidth = 0;
            popCount = op == Instruction.POP ? popCount + 1 : 0;
            // PUSH1 1 PUSH1 1 PUSH1 n SHL SUB constructs a mask. Fuse AND only once admitted to this run.
            if (op == Instruction.SUB && (suffix & 0xff_ffff_ffff) == 0x60_6060_1b03
                && code[pc - 6] == 1 && code[pc - 4] == 1 && code[pc - 2] is 64 or 160)
            {
                maskWidth = code[pc - 2];
                emitted -= 4;
                handler = Host.MaskHandler(maskWidth, and: false);
            }
            else if (op == Instruction.AND && previousMask != 0)
            {
                emitted--;
                handler = Host.MaskHandler(previousMask, and: true);
            }
            // PUSH0 or PUSH1 0, CALLDATALOAD, PUSH1 224, SHR.
            else if (op == Instruction.SHR && ((suffix & uint.MaxValue) == 0x5f35_601c
                || (suffix & uint.MaxValue) == 0x6035_601c && code[pc - 4] == 0) && code[pc - 1] == 224)
            {
                emitted -= 3;
                handler = Host.SelectorLoadHandler(code[pc - 4] == (byte)Instruction.PUSH0);
            }
            else if ((suffix & 0xffff) == ((uint)Instruction.MUL << 8 | (uint)Instruction.ADD))
            {
                emitted--;
                handler = Host.MultiplyAddHandler;
            }
            else if ((suffix & 0xf0ff) == 0x9050) // SWAP1..16 POP
            {
                emitted--;
                handler = Host.SwapPopHandler;
                popCount = 0;
            }
            else if (popCount >= 2)
            {
                emitted--;
                handler = Host.PopsHandler(popCount);
                if (popCount == 4) popCount = 0;
            }
            handlers[emitted++] = handler;
            checked
            {
                need = Math.Max(need, body.StackInputs - delta);
                delta += body.StackGrowth;
                peak = Math.Max(peak, delta);
                count++;
            }
            pc = next;
            // GAS must see its own remaining gas, with no later instructions prepaid.
            if (op is Instruction.GAS or Instruction.JUMPDEST) break;
        }

        if (count == 0 || need + peak >= EvmStack.MaxStackSize) return false;
        run = new FixedRun(start, pc, cost, (ushort)count, (ushort)need, (ushort)peak, (short)delta, suffix, emitted);
        return true;
    }
}
