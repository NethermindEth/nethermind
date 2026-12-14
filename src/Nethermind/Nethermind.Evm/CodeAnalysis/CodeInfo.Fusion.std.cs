// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;

namespace Nethermind.Evm.CodeAnalysis;

public sealed partial class CodeInfo
{
    private byte[]? _dispatch;

    internal byte[]? GetFusedCode()
    {
        byte[] code = Volatile.Read(ref _dispatch) ?? AnalyzeForDispatch();
        return code.Length == 0 ? null : code;
    }

    private byte[] AnalyzeForDispatch()
    {
        ReadOnlySpan<byte> original = CodeSpan;
        byte[]? dispatch = null;
        for (int pc = 0; pc + 1 < original.Length; pc++)
        {
            byte op = original[pc];
            if (op is >= (byte)Instruction.PUSH1 and <= (byte)Instruction.PUSH32)
            {
                pc += op - (byte)Instruction.PUSH1 + 1;
                continue;
            }

            byte slot;
            if (op is >= (byte)Instruction.LT and <= (byte)Instruction.ISZERO)
            {
                bool inverted = original[pc + 1] == (byte)Instruction.ISZERO;
                int push = pc + (inverted ? 2 : 1);
                if (push + 3 >= original.Length || original[push] != (byte)Instruction.PUSH2 || original[push + 3] != (byte)Instruction.JUMPI)
                    continue;
                slot = (byte)((inverted ? 0xC6 : 0xC0) + op - (byte)Instruction.LT);
            }
            else if (op == (byte)Instruction.DUP1 && pc + 10 < original.Length &&
                original[pc + 1] == (byte)Instruction.PUSH4 && original[pc + 6] == (byte)Instruction.EQ &&
                original[pc + 7] == (byte)Instruction.PUSH2 && original[pc + 10] == (byte)Instruction.JUMPI)
                slot = 0xCC;
            else if (op == (byte)Instruction.POP && original[pc + 1] == (byte)Instruction.POP)
                slot = 0xCD;
            else
                continue;

            if (dispatch is null)
            {
                // Only dispatch reads this buffer. Keep invalid opcodes invalid even if they alias a fused slot.
                dispatch = CreatePaddedCode(original);
                foreach (ref byte value in dispatch.AsSpan())
                    if (value is >= 0xC0 and <= 0xCD) value = 0xCE;
            }
            dispatch[pc] = slot;
        }

        byte[] result = dispatch ?? Array.Empty<byte>();
        return Interlocked.CompareExchange(ref _dispatch, result, null) ?? result;
    }
}
