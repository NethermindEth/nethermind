using System.Buffers.Binary;

namespace Nethermind.PQ.Ethereum.LeanSig;

/// <summary>One stored layer of a sparse subtree (HashTreeLayer): the index of its first node and the nodes.</summary>
internal sealed class LeanSigLayer
{
    public ulong StartIndex;

    /// <summary>Canonical field elements, eight per node, one node after another.</summary>
    public uint[] Nodes;

    public LeanSigLayer(ulong startIndex, uint[] nodes)
    {
        StartIndex = startIndex;
        Nodes = nodes;
    }

    public int Count => Nodes.Length / 8;

    public ReadOnlySpan<uint> Node(int i) => Nodes.AsSpan(8 * i, 8);
}

/// <summary>
/// A contiguous slice of the lifetime tree stored layer by layer (HashSubTree of merkle.py): a bottom tree
/// (layers 0 to LOG_LIFETIME / 2, the last holding only its root) or the top tree (layers LOG_LIFETIME / 2 to
/// LOG_LIFETIME, padded with random nodes as the specification pads them).
/// </summary>
internal sealed class LeanSigSubTree
{
    public ulong Depth;
    public ulong LowestLayer;
    public LeanSigLayer[] Layers;

    public LeanSigSubTree(ulong depth, ulong lowestLayer, LeanSigLayer[] layers)
    {
        Depth = depth;
        LowestLayer = lowestLayer;
        Layers = layers;
    }

    public ReadOnlySpan<uint> Root => Layers[^1].Node(0);

    /// <summary>
    /// The siblings from the leaf at <paramref name="position"/> up to (not including) the root layer, eight
    /// elements each; returns false when the position or a sibling is outside the stored layers.
    /// </summary>
    public bool Path(ulong position, Span<uint> siblings)
    {
        LeanSigLayer leafLayer = Layers[0];
        if (position < leafLayer.StartIndex || position - leafLayer.StartIndex >= (ulong)leafLayer.Count) return false;
        for (int level = 0; level < Layers.Length - 1; level++)
        {
            LeanSigLayer layer = Layers[level];
            ulong sibling = position ^ 1;
            if (sibling < layer.StartIndex || sibling - layer.StartIndex >= (ulong)layer.Count) return false;
            layer.Node((int)(sibling - layer.StartIndex)).CopyTo(siblings.Slice(8 * level, 8));
            position >>= 1;
        }
        return true;
    }

    // ---- SSZ: HashSubTree { depth: uint64, lowest_layer: uint64, layers: List[HashTreeLayer] } ----

    public int SerializedLength
    {
        get
        {
            int length = 8 + 8 + 4 + 4 * Layers.Length;
            foreach (LeanSigLayer layer in Layers) length += 8 + 4 + 4 * layer.Nodes.Length;
            return length;
        }
    }

    public void Write(Span<byte> output)
    {
        BinaryPrimitives.WriteUInt64LittleEndian(output, Depth);
        BinaryPrimitives.WriteUInt64LittleEndian(output[8..], LowestLayer);
        BinaryPrimitives.WriteUInt32LittleEndian(output[16..], 20);
        Span<byte> list = output[20..];
        int offset = 4 * Layers.Length;
        for (int i = 0; i < Layers.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(list[(4 * i)..], (uint)offset);
            LeanSigLayer layer = Layers[i];
            Span<byte> item = list[offset..];
            BinaryPrimitives.WriteUInt64LittleEndian(item, layer.StartIndex);
            BinaryPrimitives.WriteUInt32LittleEndian(item[8..], 12);
            for (int j = 0; j < layer.Nodes.Length; j++) BinaryPrimitives.WriteUInt32LittleEndian(item[(12 + 4 * j)..], layer.Nodes[j]);
            offset += 12 + 4 * layer.Nodes.Length;
        }
    }

    /// <summary>Decodes a subtree; null when the bytes are not a valid SSZ encoding within the limits.</summary>
    public static LeanSigSubTree? Read(ReadOnlySpan<byte> input, LeanSigParameters config)
    {
        if (input.Length < 20) return null;
        ulong depth = BinaryPrimitives.ReadUInt64LittleEndian(input);
        ulong lowest = BinaryPrimitives.ReadUInt64LittleEndian(input[8..]);
        if (BinaryPrimitives.ReadUInt32LittleEndian(input[16..]) != 20) return null;
        ReadOnlySpan<byte> list = input[20..];
        if (list.Length == 0) return new LeanSigSubTree(depth, lowest, []);
        if (list.Length < 4) return null;
        uint first = BinaryPrimitives.ReadUInt32LittleEndian(list);
        if (first % 4 != 0 || first == 0 || first > list.Length) return null;
        int count = (int)(first / 4);
        if (count > config.LogLifetime + 1) return null;
        LeanSigLayer[] layers = new LeanSigLayer[count];
        for (int i = 0; i < count; i++)
        {
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(list[(4 * i)..]);
            uint end = i + 1 < count ? BinaryPrimitives.ReadUInt32LittleEndian(list[(4 * i + 4)..]) : (uint)list.Length;
            if (end < start || end > list.Length) return null;
            ReadOnlySpan<byte> item = list[(int)start..(int)end];
            if (item.Length < 12 || BinaryPrimitives.ReadUInt32LittleEndian(item[8..]) != 12) return null;
            ReadOnlySpan<byte> nodes = item[12..];
            if (nodes.Length % 32 != 0 || nodes.Length / 32 > config.NodeListLimit) return null;
            uint[] values = new uint[nodes.Length / 4];
            if (!LeanSigCodec.ReadElements(nodes, values)) return null;
            layers[i] = new LeanSigLayer(BinaryPrimitives.ReadUInt64LittleEndian(item), values);
        }
        return new LeanSigSubTree(depth, lowest, layers);
    }
}

/// <summary>Little-endian field elements as the SSZ encoding of Fp (uint32) writes them.</summary>
internal static class LeanSigCodec
{
    public static void WriteElements(ReadOnlySpan<uint> values, Span<byte> output)
    {
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32LittleEndian(output[(4 * i)..], values[i]);
    }

    /// <summary>Reads elements; false when one is not below p (the specification refuses non-canonical residues).</summary>
    public static bool ReadElements(ReadOnlySpan<byte> input, Span<uint> values)
    {
        uint any = 0;
        for (int i = 0; i < values.Length; i++)
        {
            uint v = BinaryPrimitives.ReadUInt32LittleEndian(input[(4 * i)..]);
            values[i] = v;
            if (v >= LeanSigField.P) any = 1;
        }
        return any == 0;
    }
}
