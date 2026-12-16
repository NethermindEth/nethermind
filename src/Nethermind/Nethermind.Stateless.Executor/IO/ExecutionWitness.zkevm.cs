// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Collections;

namespace Nethermind.Stateless.Execution.IO;

public partial struct ExecutionWitness
{
    /// <remarks>On ZisK, once <see cref="InputDecoder"/> has kept the SSZ list of them, whose nodes libziskos's tries
    /// copy and key, decoding has held none of the nodes: <see cref="ZiskWitnessNodes"/> reads them from the list
    /// again only where managed tries need them. Decoding has then checked the list, whose first offset counts its nodes;
    /// where the tries took them, <paramref name="state"/> is empty.</remarks>
    private static partial IOwnedReadOnlyList<byte[]> StateNodes(SszWitnessState[] state)
    {
        if (!ZiskFlag.IsActive || !InputDecoder.KeepsZiskStateList)
            return new StateNodeList(state);

        unsafe
        {
            byte* list = InputDecoder.ZiskStateList;
            int length = InputDecoder.ZiskStateListLength;
            int count = length == 0 ? 0 : BinaryPrimitives.ReadInt32LittleEndian(new ReadOnlySpan<byte>(list, length)) / sizeof(uint);
            return new ZiskWitnessNodes(count, InputDecoder.ZiskStateAttached,
                () => ReadNodes(new ReadOnlySpan<byte>(list, length), count));
        }
    }

    /// <summary>The <paramref name="count"/> nodes of the SSZ list <paramref name="list"/>, copied out of it.</summary>
    /// <remarks>Decoding has checked the offsets of the list.</remarks>
    private static byte[][] ReadNodes(ReadOnlySpan<byte> list, int count)
    {
        byte[][] nodes = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int start = (int)BinaryPrimitives.ReadUInt32LittleEndian(list[(sizeof(uint) * i)..]);
            int end = i + 1 < count ? (int)BinaryPrimitives.ReadUInt32LittleEndian(list[(sizeof(uint) * (i + 1))..]) : list.Length;
            nodes[i] = list[start..end].ToArray();
        }

        return nodes;
    }
}
