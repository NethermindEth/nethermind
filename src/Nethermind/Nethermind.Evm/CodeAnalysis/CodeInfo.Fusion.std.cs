// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Nethermind.Evm.CodeAnalysis;

public sealed partial class CodeInfo
{
    internal const int FusionThreshold = 8;
    private int _frameEntries;
    private byte[]? _dispatch;

    /// <summary>Returns the shared dispatch buffer for frequently executed code with fusible branches.</summary>
    /// <remarks>Only the thread crossing the threshold scans the code. Concurrent frames keep using ordinary dispatch.</remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte[]? GetFusedCode(nint programCounter)
    {
        byte[]? code = Volatile.Read(ref _dispatch);
        if (code is null)
        {
            if (programCounter != 0 || _codeLength < 4 || Interlocked.Increment(ref _frameEntries) != FusionThreshold)
                return null;

            code = AnalyzeForDispatch(CodeSpan);
            Volatile.Write(ref _dispatch, code);
        }

        return code.Length == 0 ? null : code;
    }

    private static byte[] AnalyzeForDispatch(ReadOnlySpan<byte> original)
    {
        if (!original.Contains((byte)Instruction.JUMPI))
            return [];

        byte[]? dispatch = null;
        for (int pc = 0; pc <= original.Length - 4; pc++)
        {
            byte op = original[pc];
            if (op is >= (byte)Instruction.PUSH1 and <= (byte)Instruction.PUSH32)
            {
                pc += op - (byte)Instruction.PUSH1 + 1;
                continue;
            }

            byte slot;
            if (op == (byte)Instruction.DUP1 && pc <= original.Length - 11 &&
                original[pc + 1] == (byte)Instruction.PUSH4 && original[pc + 6] == (byte)Instruction.EQ &&
                original[pc + 7] == (byte)Instruction.PUSH2 && original[pc + 10] == (byte)Instruction.JUMPI)
                slot = 0xCC;
            else
            {
                int push = pc + 1;
                if (op is >= (byte)Instruction.LT and <= (byte)Instruction.ISZERO)
                {
                    bool inverted = original[push] == (byte)Instruction.ISZERO;
                    if (inverted) push++;
                    slot = (byte)((inverted ? 6 : 0) + op - (byte)Instruction.LT);
                }
                else if (op is >= (byte)Instruction.DUP1 and <= (byte)Instruction.DUP3 && original[push] == (byte)Instruction.ISZERO)
                {
                    push++;
                    slot = (byte)(13 + op - (byte)Instruction.DUP1);
                }
                else
                    continue;

                bool shortTarget = original[push] == (byte)Instruction.PUSH1;
                if (!shortTarget && original[push] != (byte)Instruction.PUSH2)
                    continue;
                int jump = push + (shortTarget ? 2 : 3);
                if (jump >= original.Length || original[jump] != (byte)Instruction.JUMPI)
                    continue;
                slot += (byte)(shortTarget ? 0xD0 : 0xC0);
            }

            if (dispatch is null)
            {
                // Only dispatch reads this buffer. Keep invalid opcodes invalid even if they alias a fused slot.
                dispatch = CreatePaddedCode(original);
                Span<byte> remaining = dispatch.AsSpan(0, original.Length);
                int collision;
                while ((collision = remaining.IndexOfAnyInRange((byte)0xC0, (byte)0xDF)) >= 0)
                {
                    remaining[collision] = 0xDC;
                    remaining = remaining[(collision + 1)..];
                }
            }
            dispatch[pc] = slot;
        }

        return dispatch ?? [];
    }
}
