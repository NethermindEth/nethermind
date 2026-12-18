// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Test;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.State.Flat.Test;

public class StreamingTrieBuilderTests
{
    [Test]
    public void Only_leaf_hex_prefix_flags_are_accepted([Range(0, 15)] int flag)
    {
        byte path = (byte)(flag << 4);
        byte[] node = path < 0x80 ? [0xc2, path, 1] : [0xc3, 0x81, path, 1];
        Assert.That(LeafRlp.IsLeaf(node), Is.EqualTo(flag is 2 or 3));
    }

    [Test]
    public void Root_and_nodes_match_the_trie([Values(0, 1, 2, 17, 300, 5000)] int slots, [Values] bool inParts)
    {
        RawTrieStore store = new(new TestMemDb());
        StorageTree tree = new(store.GetTrieStore(Keccak.Compute("account")), LimboLogs.Instance);
        SortedList<ValueHash256, byte[]> entries = [];
        for (int slot = 0; slot < slots; slot++)
        {
            byte[] value = ((UInt256)(slot * 7 + 1)).ToBigEndian().WithoutLeadingZeros().ToArray();
            tree.Set((UInt256)slot, value);
            ValueHash256 key = ValueKeccak.Zero;
            StorageTree.ComputeKeyWithLookup((UInt256)slot, ref key);
            entries.Add(key, value);
        }

        tree.Commit();

        CollectingSink sink = new();
        ValueHash256 root = inParts ? BuildInParts(entries, sink) : Build(entries, sink);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root, Is.EqualTo(tree.RootHash.ValueHash256));
            Assert.That(sink.Leaves, Is.EqualTo(slots), "leaves under the root");
            foreach ((TreePath path, byte[] rlp) in sink.Nodes)
            {
                Assert.That(store.GetTrieStore(Keccak.Compute("account")).TryLoadRlp(path, Keccak.Compute(rlp)), Is.EqualTo(rlp), $"node at {path}");
            }
        }
    }

    private static ValueHash256 Build(SortedList<ValueHash256, byte[]> entries, CollectingSink sink)
    {
        StreamingTrieBuilder builder = new();
        builder.Reset(sink);
        foreach ((ValueHash256 key, byte[] value) in entries) Assert.That(builder.AddSlot(key, value), Is.True);
        Assert.That(builder.TryFinishRoot(out ValueHash256 root), Is.True);
        return root;
    }

    /// <summary>Builds each first-nibble range alone and joins the parts in one more builder.</summary>
    private static ValueHash256 BuildInParts(SortedList<ValueHash256, byte[]> entries, CollectingSink sink)
    {
        StreamingTrieBuilder joiner = new();
        joiner.Reset(sink);
        for (int part = 0; part < 16; part++)
        {
            StreamingTrieBuilder builder = new();
            builder.Reset(sink);
            foreach ((ValueHash256 key, byte[] value) in entries.Where(e => e.Key.Bytes[0] >> 4 == part)) builder.AddSlot(key, value);
            Assert.That(builder.TryFinish(out bool isEmpty, out StreamingTrieBuilder.Entry top), Is.True);
            if (!isEmpty) joiner.Add(top);
        }

        Assert.That(joiner.TryFinishRoot(out ValueHash256 root), Is.True);
        return root;
    }

    private sealed class CollectingSink : StreamingTrieBuilder.ISink
    {
        public List<(TreePath Path, byte[] Rlp)> Nodes { get; } = [];
        public long Leaves { get; private set; }

        public int WriteLeaf(in StreamingTrieBuilder.Entry leaf, in TreePath path, Span<byte> destination)
        {
            byte[] nibbles = new byte[64 - path.Length];
            StreamingTrieBuilder.CopyNibbles(leaf.Key, path.Length, 64, nibbles);
            byte[] content = [.. EncodeString(HexPrefix.ToBytes(nibbles, isLeaf: true)), .. EncodeString(leaf.LeafValue)];
            byte[] header = content.Length <= 55 ? [(byte)(0xc0 + content.Length)] : [0xf8, (byte)content.Length];
            header.CopyTo(destination);
            content.CopyTo(destination[header.Length..]);
            return header.Length + content.Length;
        }

        private static byte[] EncodeString(ReadOnlySpan<byte> bytes) =>
            bytes is [< 0x80] ? bytes.ToArray() : [(byte)(0x80 + bytes.Length), .. bytes];

        public bool OnNode(in TreePath path, ReadOnlySpan<byte> rlp, in ValueHash256 hash, bool isLeaf, long leaves)
        {
            Nodes.Add((path, rlp.ToArray()));
            if (path.Length == 0) Leaves = leaves;
            return true;
        }
    }
}
