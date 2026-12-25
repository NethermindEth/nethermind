// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Globalization;

namespace Nethermind.Evm;

internal static class InstructionNames
{
    internal static string GetName(Instruction opcode) => (byte)opcode switch
    {
        0x44 => "DIFFICULTY",
        0xd0 => "DATALOAD",
        0xd1 => "DATALOADN",
        0xd2 => "DATASIZE",
        0xd3 => "DATACOPY",
        0xe0 => "RJUMP",
        0xe1 => "RJUMPI",
        0xe2 => "RJUMPV",
        0xe3 => "CALLF",
        0xe4 => "RETF",
        0xe5 => "JUMPF",
        0xec => "EOFCREATE",
        0xee => "RETURNCONTRACT",
        0xf7 => "RETURNDATALOAD",
        0xf8 => "EXTCALL",
        0xf9 => "EXTDELEGATECALL",
        0xfb => "EXTSTATICCALL",
        byte value => Enum.GetName(opcode) ?? GetUndefinedByteName(value),
    };

    /// <summary>Gets the name Geth gives <paramref name="opcode"/> on a fork that does not define it.</summary>
    /// <remarks>
    /// Geth names the opcodes it knows on every fork, such as PUSH0 before Shanghai, but has no name for the draft
    /// EIP-8565 VOUCH, so its byte reads as undefined until a fork enables it.
    /// </remarks>
    internal static string GetNameWhenUndefined(Instruction opcode) =>
        opcode == Instruction.VOUCH ? GetUndefinedByteName((byte)opcode) : GetName(opcode);

    private static string GetUndefinedByteName(byte value) =>
        string.Create(CultureInfo.InvariantCulture, $"opcode 0x{value:x} not defined");
}
