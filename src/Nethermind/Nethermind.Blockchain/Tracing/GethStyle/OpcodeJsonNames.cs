// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;
using Nethermind.Evm;

namespace Nethermind.Blockchain.Tracing.GethStyle;

/// <summary>Provides go-ethereum opcode names for trace output.</summary>
public static class OpcodeJsonNames
{
    private const string Prevrandao = "PREVRANDAO";
    private static readonly JsonEncodedText _prevrandaoJson = JsonEncodedText.Encode(Prevrandao);

    private static readonly (string Name, JsonEncodedText JsonName)[] _lookup = BuildLookup();

    /// <summary>Gets the go-ethereum JSON name for an opcode.</summary>
    /// <param name="opcode">Opcode byte.</param>
    /// <param name="isPostMerge">Whether the step executes in a post-merge block.</param>
    /// <returns>The pre-encoded opcode name.</returns>
    public static JsonEncodedText Get(Instruction opcode, bool isPostMerge = false) =>
        isPostMerge && opcode == Instruction.PREVRANDAO ? _prevrandaoJson : _lookup[(byte)opcode].JsonName;

    /// <summary>Gets the go-ethereum name for an opcode.</summary>
    /// <param name="opcode">Opcode byte.</param>
    /// <param name="isPostMerge">Whether the step executes in a post-merge block.</param>
    /// <returns>The unescaped opcode name.</returns>
    public static string GetName(Instruction opcode, bool isPostMerge = false) =>
        isPostMerge && opcode == Instruction.PREVRANDAO ? Prevrandao : _lookup[(byte)opcode].Name;

    private static (string Name, JsonEncodedText JsonName)[] BuildLookup()
    {
        (string Name, JsonEncodedText JsonName)[] table = new (string, JsonEncodedText)[256];
        for (int i = 0; i < 256; i++)
        {
            Instruction opcode = (Instruction)i;
            string name = InstructionNames.GetName(opcode);
            table[i] = (name, JsonEncodedText.Encode(name));
        }
        return table;
    }

    /// <summary>Gets the name for an opcode that the active fork does not define.</summary>
    /// <param name="opcode">Opcode byte.</param>
    /// <returns>The unescaped opcode name.</returns>
    /// <remarks>
    /// The name comes from the fork's opcode set, as ethereum/execution-apis#986 proposes, so a byte a later fork
    /// defines, such as PUSH0 before Shanghai, reads as undefined. INVALID is the designated invalid opcode on every fork.
    /// </remarks>
    internal static string GetUndefinedName(Instruction opcode) => opcode == Instruction.INVALID
        ? GetName(opcode)
        : $"opcode 0x{(byte)opcode:x} not defined";
}
