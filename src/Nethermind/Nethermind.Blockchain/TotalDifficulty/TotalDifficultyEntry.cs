// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain.TotalDifficulty;

/// <summary>
/// The <see cref="TotalDifficultyIndex"/> record of a block: its parent and difficulty, and the sum of difficulty from its
/// skip ancestor (excluded) to itself (included).
/// </summary>
/// <param name="ParentHash">The hash of the block's parent.</param>
/// <param name="Difficulty">The block's difficulty.</param>
/// <param name="SkipHash">The hash of the ancestor at <see cref="TotalDifficultyIndex.GetSkipNumber"/> of the block's number.</param>
/// <param name="SkipDifficulty">The sum of difficulty over the blocks after the skip ancestor up to and including the block.</param>
public readonly record struct TotalDifficultyEntry(ValueHash256 ParentHash, UInt256 Difficulty, ValueHash256 SkipHash, UInt256 SkipDifficulty)
{
    public int GetLength() => 2 * Rlp.LengthOfKeccakRlp + Rlp.LengthOf(Difficulty) + Rlp.LengthOf(SkipDifficulty);

    public void Encode(Span<byte> destination)
    {
        RlpWriter writer = RlpWriter.ContentWriter(destination);
        writer.Encode(ParentHash);
        writer.Encode(Difficulty);
        writer.Encode(SkipHash);
        writer.Encode(SkipDifficulty);
    }

    public static TotalDifficultyEntry Decode(ReadOnlySpan<byte> source)
    {
        RlpReader reader = new(source);
        ValueHash256 parentHash = reader.DecodeValueKeccakNonNull();
        UInt256 difficulty = reader.DecodeUInt256<OffFlag>();
        ValueHash256 skipHash = reader.DecodeValueKeccakNonNull();
        UInt256 skipDifficulty = reader.DecodeUInt256<OffFlag>();
        return new(parentHash, difficulty, skipHash, skipDifficulty);
    }
}
