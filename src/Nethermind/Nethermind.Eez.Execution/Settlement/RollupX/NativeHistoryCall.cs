// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Execution.Settlement.RollupX;

/// <summary>The bounded canonical ABI of an L1 history import.</summary>
internal static class NativeHistoryCall
{
    internal const int MaxHashes = 64;
    private static readonly byte[] BlocksSelector = Keccak.Compute("importL1Blocks((uint64,bytes32)[])").Bytes[..4].ToArray();

    internal static byte[] EncodeBlocks(NativeHistoryEnvelope envelope)
    {
        ReadOnlySpan<NativeHistoryBlock> blocks = envelope.Blocks;
        byte[] encoded = new byte[4 + 2 * AbiWord.Size + 2 * AbiWord.Size * blocks.Length];
        BlocksSelector.CopyTo(encoded, 0);
        AbiWriter writer = new(encoded.AsSpan(4));
        writer.WriteOffset(AbiWord.Size);
        writer.Write((ulong)blocks.Length);
        foreach (NativeHistoryBlock block in blocks)
        {
            writer.Write(block.Number);
            writer.Write(block.Hash);
        }
        return encoded;
    }
}
