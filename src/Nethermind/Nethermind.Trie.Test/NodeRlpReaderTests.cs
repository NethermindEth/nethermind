// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Trie.Pruning;
using NUnit.Framework;

namespace Nethermind.Trie.Test;

[Parallelizable(ParallelScope.All)]
public class NodeRlpReaderTests
{
    // A one-item list of a 0x38-byte string, so both prefixes are long.
    private static readonly byte[] LongItem = Bytes.FromHexString("f83ab838" + new string('1', 0x38 * 2));

    [TestCase("c3820102", 0, 4)]
    [TestCase("c3820102", 1, 3)]
    [TestCase("01", 0, 1)]
    [TestCase("80", 0, 1)]
    public void PeekNextRlpLength_reads_short_items(string hex, int position, int expected) =>
        Assert.That(new NodeRlpReader(Bytes.FromHexString(hex)).PeekNextRlpLength(position), Is.EqualTo(expected));

    [Test]
    public void Reads_long_prefixes()
    {
        NodeRlpReader reader = new(LongItem);
        int position = 0;
        reader.ReadSequenceLength(ref position, out int contentLength);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((position, contentLength), Is.EqualTo((2, 0x3a)));
            Assert.That(reader.PeekNextRlpLength(0), Is.EqualTo(LongItem.Length));
            Assert.That(reader.PeekPrefixAndContentLength(2), Is.EqualTo((2, 0x38)));
        }

        reader.DecodeByteArraySpan(ref position, out ReadOnlySpan<byte> value);
        Assert.That((position, value.Length), Is.EqualTo((LongItem.Length, 0x38)));
    }

    [TestCase("f83a")]
    [TestCase("b838")]
    [TestCase("f9")]
    [TestCase("b8")]
    public void Truncated_long_item_throws(string hex)
    {
        byte[] data = Bytes.FromHexString(hex);
        Assert.Throws<RlpReaderException>(() => new NodeRlpReader(data).PeekNextRlpLength(0));
        Assert.Throws<RlpReaderException>(() =>
        {
            int position = 0;
            new NodeRlpReader(data).SkipItems(ref position, 1);
        });
    }

    [TestCase("b801" + "01")]
    [TestCase("f801" + "01")]
    [TestCase("f800" + "01")]
    public void Long_prefix_with_a_short_length_throws(string hex)
    {
        byte[] data = Bytes.FromHexString(hex);
        Assert.Throws<RlpReaderException>(() => new NodeRlpReader(data).PeekNextRlpLength(0));
        Assert.Throws<RlpReaderException>(() =>
        {
            int position = 0;
            new NodeRlpReader(data).ReadSequenceLength(ref position, out _);
        });
    }

    [TestCase("c3820102", 1)]
    [TestCase("f83a", 2)]
    [TestCase("b838", 2)]
    [TestCase("f9", 3)]
    [TestCase("01", 0)]
    public void SkipLength_moves_past_the_prefix_without_reading_it(string hex, int expected)
    {
        int position = 0;
        new NodeRlpReader(Bytes.FromHexString(hex)).SkipLength(ref position);
        Assert.That(position, Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> Nodes()
    {
        // Long list prefix (f9) and 32-byte hash items.
        TrieNode branchOfHashes = TrieNodeFactory.CreateBranch();
        for (int i = 0; i < 16; i++) branchOfHashes.SetChild(i, new TrieNode(NodeType.Unknown, Keccak.Compute(new[] { (byte)i })));
        yield return new TestCaseData(Encode(branchOfHashes)).SetArgDisplayNames("branch of hashes");

        // Short list with embedded child lists.
        TrieNode branchOfInlineLeaves = TrieNodeFactory.CreateBranch();
        branchOfInlineLeaves.SetChild(3, Leaf([1, 2], [0x2a]));
        branchOfInlineLeaves.SetChild(9, Leaf([4], [0x01, 0x02]));
        yield return new TestCaseData(Encode(branchOfInlineLeaves)).SetArgDisplayNames("branch of inline leaves");

        yield return new TestCaseData(Encode(TrieNodeFactory.CreateExtension(new byte[] { 1, 2, 3 },
            new TrieNode(NodeType.Unknown, Keccak.Compute("child"u8))))).SetArgDisplayNames("extension");

        yield return new TestCaseData(Encode(Leaf([4, 5, 6], [7]))).SetArgDisplayNames("short leaf");

        // Long list prefix (f8) over a long string prefix (b8).
        byte[] longValue = new byte[60];
        longValue.AsSpan().Fill(0x11);
        yield return new TestCaseData(Encode(Leaf([1, 2, 3, 4], longValue))).SetArgDisplayNames("leaf of a long value");
    }

    private static TrieNode Leaf(byte[] key, byte[] value) => TrieNodeFactory.CreateLeaf(key, new CappedArray<byte>(value));

    private static byte[] Encode(TrieNode node)
    {
        TreePath path = TreePath.Empty;
        node.ResolveKey(NullTrieNodeResolver.Instance, ref path);
        return node.FullRlp.ToArray()!;
    }

    /// <summary>What <see cref="NodeRlpReader.ValidateNode"/> throws for <paramref name="rlp"/>; null when it accepts it.</summary>
    private static Exception? Validate(byte[] rlp)
    {
        try
        {
            new NodeRlpReader(rlp).ValidateNode();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    // A proof node comes from a peer; the snap range checks catch only these two exceptions.
    private static bool IsMalformedNodeException(Exception? exception) => exception is TrieException or RlpReaderException;

    [TestCaseSource(nameof(Nodes))]
    public void ValidateNode_accepts_a_node_and_rejects_it_cut_off_at_every_offset(byte[] rlp)
    {
        Assert.That(Validate(rlp), Is.Null);
        for (int length = 0; length < rlp.Length; length++)
        {
            Exception? thrown = Validate(rlp[..length]);
            Assert.That(IsMalformedNodeException(thrown), Is.True, $"cut to {length} bytes: {thrown}");
        }
    }

    [TestCaseSource(nameof(Nodes))]
    public void ValidateNode_throws_only_a_malformed_node_exception_with_any_byte_dropped(byte[] rlp)
    {
        for (int dropped = 0; dropped < rlp.Length; dropped++)
        {
            Exception? thrown = Validate([.. rlp[..dropped], .. rlp[(dropped + 1)..]]);
            Assert.That(thrown is null || IsMalformedNodeException(thrown), Is.True, $"dropping byte {dropped}: {thrown}");
        }
    }

    /// <remarks>What <c>TrieNode.TryDecodeRlp</c> catches for a short item that is cut off.</remarks>
    [Test]
    public void Truncated_short_item_fails_the_slice()
    {
        byte[] data = Bytes.FromHexString("a0" + new string('1', 62));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            int position = 0;
            new NodeRlpReader(data).DecodeValueKeccakNonNull(ref position, out ValueHash256 _);
        });
        Assert.Throws<ArgumentOutOfRangeException>(() =>
        {
            int position = 0;
            new NodeRlpReader(data).DecodeByteArraySpan(ref position, out ReadOnlySpan<byte> _);
        });
    }
}
