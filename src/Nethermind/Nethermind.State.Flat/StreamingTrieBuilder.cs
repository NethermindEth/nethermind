// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;

namespace Nethermind.State.Flat;

/// <summary>
/// Builds a Merkle Patricia trie bottom-up from entries in ascending key order and passes every node that its parent
/// references by hash to an <see cref="ISink"/>.
/// </summary>
/// <remarks>
/// An entry is a leaf or a subtree that another builder finished, see <see cref="TryFinish"/>, so a key range can be
/// split into parts built in parallel and joined by giving their results, in key order, to one more builder. One branch
/// frame is kept for each depth at which the keys given so far diverge; a frame is closed when a key no longer shares
/// its prefix. Keys must be distinct.
/// </remarks>
internal sealed class StreamingTrieBuilder
{
    /// <summary>The longest leaf value an entry holds: a full account RLP is at most 110 bytes.</summary>
    public const int MaxValueLength = 128;

    private const int KeyNibbles = 64;
    private const int MaxNodeLength = 1024;

    private readonly Frame[] _frames = new Frame[KeyNibbles];
    private int _frameCount;
    private Entry _pending;
    private bool _hasPending;
    private ISink _sink = null!;

    /// <summary>Receives the nodes of the trie as they are completed, children before their parent.</summary>
    public interface ISink
    {
        /// <summary>Writes the RLP of <paramref name="leaf"/> placed at <paramref name="path"/>.</summary>
        /// <returns>The RLP length, or a negative number to stop the build.</returns>
        int WriteLeaf(in Entry leaf, in TreePath path, Span<byte> destination);

        /// <summary>Called for a node referenced by hash, and for the root.</summary>
        /// <param name="leaves">The leaves under the node.</param>
        /// <returns>Whether to continue the build.</returns>
        bool OnNode(in TreePath path, ReadOnlySpan<byte> rlp, in ValueHash256 hash, bool isLeaf, long leaves);
    }

    /// <summary>A leaf, or a finished subtree whose top node is a branch.</summary>
    public struct Entry
    {
        public ValueHash256 Key;

        /// <summary>The depth of the subtree's top branch, or -1 for a leaf.</summary>
        public int BranchDepth;

        public ChildRef BranchRef;
        public long Leaves;
        public ValueBuffer Value;
        public int ValueLength;

        public readonly bool IsLeaf => BranchDepth < 0;

        [UnscopedRef]
        public readonly ReadOnlySpan<byte> LeafValue => ((ReadOnlySpan<byte>)Value)[..ValueLength];
    }

    [InlineArray(MaxValueLength)]
    public struct ValueBuffer
    {
        private byte _element0;
    }

    [InlineArray(16)]
    private struct Children
    {
        private ChildRef _element0;
    }

    private struct Frame
    {
        public int Depth;
        public ValueHash256 Key;
        public long Leaves;
        public Children Children;
    }

    public void Reset(ISink sink)
    {
        _sink = sink;
        _frameCount = 0;
        _hasPending = false;
    }

    /// <summary>Adds a leaf whose value item is <paramref name="value"/>.</summary>
    /// <returns>Whether to continue; false when the sink stopped the build.</returns>
    public bool AddLeaf(in ValueHash256 key, ReadOnlySpan<byte> value)
    {
        if (!Advance(key)) return false;
        _pending.Key = key;
        _pending.BranchDepth = -1;
        _pending.Leaves = 1;
        value.CopyTo(_pending.Value);
        _pending.ValueLength = value.Length;
        return true;
    }

    /// <summary>Adds a leaf whose value is the storage slot <paramref name="value"/>, given without leading zeros.</summary>
    public bool AddSlot(in ValueHash256 key, ReadOnlySpan<byte> value)
    {
        if (!Advance(key)) return false;
        _pending.Key = key;
        _pending.BranchDepth = -1;
        _pending.Leaves = 1;
        _pending.ValueLength = Rlp.Encode(value, _pending.Value);
        return true;
    }

    /// <summary>Adds the result of another builder's <see cref="TryFinish"/>.</summary>
    public bool Add(in Entry entry)
    {
        if (!Advance(entry.Key)) return false;
        _pending = entry;
        return true;
    }

    /// <summary>Closes every frame, leaving the entry that a parent builder adds.</summary>
    /// <param name="isEmpty">Whether nothing was added.</param>
    /// <returns>Whether the build completed; false when the sink stopped it.</returns>
    public bool TryFinish(out bool isEmpty, out Entry top)
    {
        top = default;
        isEmpty = !_hasPending;
        if (isEmpty) return true;

        while (_frameCount > 0)
        {
            if (!AttachPending(ref _frames[_frameCount - 1]) || !CloseTopFrame()) return false;
        }

        top = _pending;
        return true;
    }

    /// <summary>Closes every frame and encodes the root.</summary>
    /// <returns>Whether the build completed; false when the sink stopped it.</returns>
    public bool TryFinishRoot(out ValueHash256 root)
    {
        root = Keccak.EmptyTreeHash.ValueHash256;
        if (!TryFinish(out bool isEmpty, out Entry top)) return false;
        if (isEmpty) return true;

        if (!TryEncode(top, depth: 0, isRoot: true, out ChildRef rootRef)) return false;
        root = rootRef.Data;
        return true;
    }

    /// <summary>Writes nibbles <c>[from, to)</c> of <paramref name="key"/>, one per byte.</summary>
    public static void CopyNibbles(in ValueHash256 key, int from, int to, Span<byte> destination)
    {
        ReadOnlySpan<byte> bytes = key.Bytes;
        for (int i = from; i < to; i++)
        {
            byte b = bytes[i >> 1];
            destination[i - from] = (byte)((i & 1) == 0 ? b >> 4 : b & 0x0F);
        }
    }

    public static TreePath PathOf(in ValueHash256 key, int length) => new TreePath(key, KeyNibbles).Truncate(length);

    /// <summary>Attaches the pending entry to the frames that end before <paramref name="nextKey"/> diverges from it.</summary>
    private bool Advance(in ValueHash256 nextKey)
    {
        if (!_hasPending)
        {
            _hasPending = true;
            return true;
        }

        int common = CommonPrefix(_pending.Key, nextKey);
        if (common == KeyNibbles || (!_pending.IsLeaf && common >= _pending.BranchDepth))
        {
            throw new ArgumentException($"Keys must be distinct and ascend: {_pending.Key} then {nextKey}.");
        }

        while (_frameCount > 0 && _frames[_frameCount - 1].Depth > common)
        {
            if (!AttachPending(ref _frames[_frameCount - 1]) || !CloseTopFrame()) return false;
        }

        if (_frameCount == 0 || _frames[_frameCount - 1].Depth < common)
        {
            ref Frame frame = ref _frames[_frameCount++];
            frame.Depth = common;
            frame.Key = _pending.Key;
            frame.Leaves = 0;
            frame.Children = default;
        }

        return AttachPending(ref _frames[_frameCount - 1]);
    }

    private bool AttachPending(ref Frame frame)
    {
        int nibble = Nibble(_pending.Key, frame.Depth);
        if (!TryEncode(_pending, frame.Depth + 1, isRoot: false, out ChildRef child)) return false;
        frame.Children[nibble] = child;
        frame.Leaves += _pending.Leaves;
        return true;
    }

    /// <summary>Encodes the top frame's branch and makes it the pending entry.</summary>
    [SkipLocalsInit]
    private bool CloseTopFrame()
    {
        ref Frame frame = ref _frames[--_frameCount];
        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length = NodeRlp.WriteBranch(frame.Children, rlp);
        if (!TryReference(PathOf(frame.Key, frame.Depth), rlp[..length], isLeaf: false, frame.Leaves, isRoot: frame.Depth == 0, out ChildRef branch)) return false;

        _pending.Key = frame.Key;
        _pending.BranchDepth = frame.Depth;
        _pending.BranchRef = branch;
        _pending.Leaves = frame.Leaves;
        _pending.ValueLength = 0;
        return true;
    }

    /// <summary>Encodes <paramref name="entry"/> as the node at nibble <paramref name="depth"/> of its key.</summary>
    [SkipLocalsInit]
    private bool TryEncode(in Entry entry, int depth, bool isRoot, out ChildRef reference)
    {
        TreePath path = PathOf(entry.Key, depth);
        Span<byte> rlp = stackalloc byte[MaxNodeLength];
        int length;
        if (entry.IsLeaf)
        {
            length = _sink.WriteLeaf(entry, path, rlp);
            if (length < 0)
            {
                reference = default;
                return false;
            }
        }
        else if (entry.BranchDepth == depth)
        {
            reference = entry.BranchRef;
            return true;
        }
        else
        {
            Span<byte> nibbles = stackalloc byte[KeyNibbles];
            int count = entry.BranchDepth - depth;
            CopyNibbles(entry.Key, depth, entry.BranchDepth, nibbles);
            length = NodeRlp.WriteExtension(nibbles[..count], entry.BranchRef, rlp);
        }

        return TryReference(path, rlp[..length], entry.IsLeaf, entry.Leaves, isRoot, out reference);
    }

    /// <summary>Embeds a node shorter than a hash in its parent; hashes any other node and the root, and passes it to the sink.</summary>
    private bool TryReference(in TreePath path, ReadOnlySpan<byte> rlp, bool isLeaf, long leaves, bool isRoot, out ChildRef reference)
    {
        if (rlp.Length < ValueHash256.MemorySize && !isRoot)
        {
            reference = ChildRef.ForInline(rlp);
            return true;
        }

        ValueHash256 hash = ValueKeccak.Compute(rlp);
        reference = ChildRef.ForHash(hash, 0);
        return _sink.OnNode(path, rlp, hash, isLeaf, leaves);
    }

    private static int Nibble(in ValueHash256 key, int index)
    {
        byte b = key.Bytes[index >> 1];
        return (index & 1) == 0 ? b >> 4 : b & 0x0F;
    }

    private static int CommonPrefix(in ValueHash256 a, in ValueHash256 b)
    {
        ReadOnlySpan<byte> x = a.Bytes;
        ReadOnlySpan<byte> y = b.Bytes;
        int bytes = x.CommonPrefixLength(y);
        if (bytes == ValueHash256.MemorySize) return KeyNibbles;
        return 2 * bytes + ((x[bytes] ^ y[bytes]) < 0x10 ? 1 : 0);
    }
}
