// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie.Pruning;
using static Nethermind.Trie.BranchData;

[assembly: InternalsVisibleTo("Ethereum.Trie.Test")]
[assembly: InternalsVisibleTo("Nethermind.Blockchain.Test")]
[assembly: InternalsVisibleTo("Nethermind.Trie.Test")]

namespace Nethermind.Trie
{
    public sealed partial class TrieNode
    {
        internal const int BranchesCount = 16;
#if DEBUG
        private static int _idCounter;

        public int Id = Interlocked.Increment(ref _idCounter);
#endif

        private static readonly object _nullNode = new();
        private static readonly AccountDecoder _accountDecoder = new();

        private const byte _dirtyMask = 0b001;
        private const byte _persistedMask = 0b010;
        private const byte _boundaryProof = 0b100;

        private byte _blockAndFlags = 0;

        // Seqlock for torn-read safety: CappedArray<byte> is 12 bytes (ref + int),
        // not atomically readable on x64. Split into two 8-byte fields that are
        // individually atomic, with a sequence counter to detect concurrent writes.
        private byte[]? _rlpArray;
        private ulong _rlpSeqAndLength; // bits 0-31: length, bits 32-63: sequence (even = stable, odd = writing)
        private INodeData? _nodeData;

        /// <summary>
        /// Direct field initialization — no seqlock needed during single-threaded construction.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void InitRlp(CappedArray<byte> value)
        {
            _rlpArray = value.UnderlyingArray;
            _rlpSeqAndLength = (uint)value.Length;
        }

        /// <summary>
        /// Sealed node is the one that is already immutable except for reference counting and resolving existing data
        /// </summary>
        public bool IsSealed => !IsDirty;

        public bool IsPersisted
        {
            get => (ReadBlockAndFlags() & _persistedMask) != 0;
            set
            {
                byte previousValue = ReadBlockAndFlags();
                byte currentValue;
                do
                {
                    currentValue = previousValue;
                    byte newValue = (byte)(value ? (currentValue | _persistedMask) : (currentValue & ~_persistedMask));
                    previousValue = ExchangeBlockAndFlags(newValue, currentValue);
                } while (previousValue != currentValue);
            }
        }

        public bool IsBoundaryProofNode
        {
            get => (ReadBlockAndFlags() & _boundaryProof) != 0;
            set
            {
                byte previousValue = ReadBlockAndFlags();
                byte currentValue;
                do
                {
                    currentValue = previousValue;
                    byte newValue = (byte)(value ? (currentValue | _boundaryProof) : (currentValue & ~_boundaryProof));
                    previousValue = ExchangeBlockAndFlags(newValue, currentValue);
                } while (previousValue != currentValue);
            }
        }

        public bool IsDirty => (ReadBlockAndFlags() & _dirtyMask) != 0;

        /// <summary>
        /// Node will no longer be mutable
        /// </summary>
        public void Seal()
        {
            byte previousValue = ReadBlockAndFlags();
            byte currentValue;
            do
            {
                if ((previousValue & _dirtyMask) == 0)
                {
                    ThrowAlreadySealed();
                }

                currentValue = previousValue;
                byte newValue = (byte)(currentValue & ~_dirtyMask);
                previousValue = ExchangeBlockAndFlags(newValue, currentValue);
            } while (previousValue != currentValue);

            [DoesNotReturn, StackTraceHidden]
            void ThrowAlreadySealed() => throw new InvalidOperationException($"{nameof(TrieNode)} {this} is already sealed.");
        }

        public Hash256? Keccak { get; internal set; }

        public bool HasRlp => ReadRlpArray() is not null;

        public CappedArray<byte> FullRlp => ReadRlp();

        public INodeData? NodeData => ReadNodeData();

        // BranchData is sealed and the only branch data, so one type test answers this without the NodeType dispatch.
        public bool IsBranch => ReadNodeData() is BranchData;

        public byte[]? Key
        {
            get => ReadKey();
            internal set
            {
                if (_nodeData is not INodeWithKey node)
                {
                    ThrowDoesNotSupportKey();
                }

                if (IsSealed)
                {
                    if (node.Key.AsSpan().SequenceEqual(value))
                    {
                        // No change, parallel read
                        return;
                    }

                    ThrowAlreadySealed();
                }

                node.Key = value;
                Keccak = null;
                OnKeyChanged();

                [DoesNotReturn, StackTraceHidden]
                void ThrowDoesNotSupportKey() => throw new InvalidOperationException(
                        $"{NodeType} {this} is does not support having a {nameof(Key)}.");

                [DoesNotReturn, StackTraceHidden]
                void ThrowAlreadySealed() => throw new InvalidOperationException(
                        $"{nameof(TrieNode)} {this} is already sealed when setting {nameof(Key)}.");
            }
        }

        public CappedArray<byte> Value
        {
            get
            {
                if (_nodeData is LeafData data)
                {
                    return data.Value;
                }

                // branches that we use for state will never have value set as all the keys are equal length
                return CappedArray<byte>.Empty;
            }
            set
            {
                if (_nodeData is not LeafData leafData)
                {
                    ThrowNoValueOnBranches();
                }

                if (IsSealed)
                {
                    CappedArray<byte> current = leafData.Value;
                    if ((current.IsNull && value.IsNull) || (!current.IsNull && !value.IsNull && current.AsSpan().SequenceEqual(value.AsSpan())))
                    {
                        // No change, parallel read
                        return;
                    }

                    ThrowAlreadySealed();
                }

                _nodeData = leafData.CloneWithNewValue(value);

                [DoesNotReturn, StackTraceHidden]
                void ThrowAlreadySealed() => throw new InvalidOperationException(
                        $"{nameof(TrieNode)} {this} is already sealed when setting {nameof(Value)}.");

                [DoesNotReturn, StackTraceHidden]
                static void ThrowNoValueOnBranches() => throw new TrieException("Optimized Patricia Trie does not support setting values on branches.");
            }
        }

        public bool IsValidWithOneNodeLess
        {
            get
            {
                int nonEmptyNodes = 0;
                for (int i = 0; i < BranchesCount; i++)
                {
                    if (!IsChildNull(i))
                    {
                        nonEmptyNodes++;
                    }

                    if (nonEmptyNodes > 2)
                    {
                        return true;
                    }
                }

                return false;
            }
        }

        private TrieNode(TrieNode node)
        {
            _blockAndFlags = _dirtyMask;
            _nodeData = node._nodeData?.Clone();
            CopyTakenChildrenFrom(node);
        }

        /// <summary>Gives this clone the branch slots <paramref name="node"/> has recorded as changed.</summary>
        partial void CopyTakenChildrenFrom(TrieNode node);

        public TrieNode(NodeType nodeType)
        {
            _blockAndFlags = _dirtyMask;
            _nodeData = CreateNodeData(nodeType);
        }

        public TrieNode(INodeData nodeData)
        {
            _blockAndFlags = _dirtyMask;
            _nodeData = nodeData;
        }

        public TrieNode(NodeType nodeType, Hash256 keccak)
        {
            Keccak = keccak ?? throw new ArgumentNullException(nameof(keccak));
            if (nodeType == NodeType.Unknown)
            {
                // Not yet published, so the flag needs no exchange.
                _blockAndFlags = _persistedMask;
            }
            else
            {
                _nodeData = CreateNodeData(nodeType);
            }
        }

        public TrieNode(NodeType nodeType, CappedArray<byte> rlp, bool isDirty = false)
        {
            if (isDirty)
            {
                _blockAndFlags |= _dirtyMask;
            }

            _nodeData = CreateNodeData(nodeType);

            InitRlp(rlp);
        }

        public TrieNode(NodeType nodeType, byte[]? rlp, bool isDirty = false) : this(nodeType, new CappedArray<byte>(rlp),
            isDirty)
        {
        }

        public TrieNode(NodeType nodeType, Hash256 keccak, ReadOnlySpan<byte> rlp)
            : this(nodeType, keccak, new CappedArray<byte>(rlp.ToArray()))
        {
        }

        public TrieNode(NodeType nodeType, Hash256 keccak, CappedArray<byte> rlp)
            : this(nodeType, rlp)
        {
            Keccak = keccak;
            if (nodeType == NodeType.Unknown)
            {
                IsPersisted = true;
            }
        }

        private INodeData? CreateNodeData(NodeType nodeType) => nodeType switch
        {
            NodeType.Branch => new BranchData(),
            NodeType.Extension => new ExtensionData(),
            NodeType.Leaf => new LeafData(),
            _ => null,
        };

        public override string ToString() =>
#if DEBUG
            $"[{NodeType}({(FullRlp.IsNotNullOrEmpty ? FullRlp.Length : 0)}){(FullRlp.IsNotNullOrEmpty && FullRlp.Length < 32 ? $"{FullRlp.AsSpan().ToHexString()}" : "")}" +
                $"|{Id}|{Keccak}|D:{IsDirty}|S:{IsSealed}|P:{IsPersisted}|";
#else
            $"[{NodeType}({(FullRlp.IsNotNullOrEmpty ? FullRlp.Length : 0)})|{Keccak?.ToShortString()}|D:{IsDirty}|S:{IsSealed}|P:{IsPersisted}|";
#endif

        public void ResolveNode(ITrieNodeResolver tree, in TreePath path, ReadFlags readFlags = ReadFlags.None,
            ICappedArrayPool? bufferPool = null)
        {
            // Keeps the resolved check small enough to inline; the handler lives out of line.
            if (NodeType != NodeType.Unknown) return;

            ResolveUnknownNodeWithContext(tree, path, readFlags, bufferPool);
        }

        /// <summary>Reports a node that is resolved from the RLP it holds rather than loaded, where this build does; see
        /// <c>TrieNode.std.cs</c>.</summary>
        partial void OnEmbeddedNodeResolving(ITrieNodeResolver tree, in TreePath path, CappedArray<byte> rlp);

        /// <summary>
        /// Highly optimized
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ResolveUnknownNode(ITrieNodeResolver tree, in TreePath path, ReadFlags readFlags = ReadFlags.None,
            ICappedArrayPool? bufferPool = null)
        {
            CappedArray<byte> rlp = ReadRlp();
            if (rlp.IsNull)
            {
                Hash256 keccak = Keccak ?? ThrowMissingKeccak();

                byte[]? fullRlp = tree.LoadRlp(path, keccak, readFlags);

                if (fullRlp == null)
                {
                    ThrowNullRlp();
                }

                // Warmer jobs share one node, so a racing resolver may have published its decode during the load.
                if (NodeType != NodeType.Unknown) return;

                WriteLoadedRlp(rlp = new CappedArray<byte>(fullRlp));
                // A node referenced by hash is constructed persisted already.
                if (!IsPersisted) IsPersisted = true;
            }
            else
            {
                OnEmbeddedNodeResolving(tree, path, rlp);
            }

            if (!DecodeRlp(rlp.AsSpan(), bufferPool, out int numberOfItems))
            {
                ThrowUnexpectedNumberOfItems(numberOfItems, path);
            }

            [DoesNotReturn, StackTraceHidden]
            void ThrowUnexpectedNumberOfItems(int numberOfItems, in TreePath path) => throw new TrieNodeException(
                    $"Unexpected number of items = {numberOfItems} when decoding a node from RLP ({FullRlp.AsSpan().ToHexString()})",
                    path, Keccak ?? Nethermind.Core.Crypto.Keccak.Zero);
        }

        [DoesNotReturn, StackTraceHidden]
        private static Hash256 ThrowMissingKeccak() => throw new TrieException("Unable to resolve node without Keccak");

        [DoesNotReturn, StackTraceHidden]
        private byte[] ThrowNullRlp() => throw new TrieException($"Trie returned a NULL RLP for node {Keccak}");

        /// <summary>
        /// Highly optimized
        /// </summary>
        public bool TryResolveNode(ITrieNodeResolver tree, ref TreePath path, ReadFlags readFlags = ReadFlags.None,
            ICappedArrayPool? bufferPool = null)
        {
            if (NodeType != NodeType.Unknown) return true;

            try
            {
                CappedArray<byte> rlp = ReadRlp();
                if (rlp.IsNull)
                {
                    Hash256? keccak = Keccak;
                    if (keccak is null)
                    {
                        return false;
                    }

                    byte[]? fullRlp = tree.TryLoadRlp(path, keccak, readFlags);

                    if (fullRlp is null)
                    {
                        return false;
                    }

                    // Warmer jobs share one node, so a racing resolver may have published its decode during the load.
                    if (NodeType != NodeType.Unknown) return true;

                    WriteRlp(rlp = new CappedArray<byte>(fullRlp));
                    IsPersisted = true;
                }

                return TryDecodeRlp(in rlp, bufferPool);
            }
            catch (RlpReaderException)
            {
                return false;
            }
        }

        /// <remarks>
        /// Unverified persistence bytes reach the decoder, and a malformed body can surface as an out-of-range read
        /// rather than an <see cref="RlpReaderException"/>: <c>NodeRlpReader</c> slices past the end on an offset
        /// past the data, <c>HexPrefix</c> indexes an empty key. Both mean "not a node", which is what the <c>Try</c>
        /// variant reports as <c>false</c>. Scoped to the decode so an out-of-range fault raised by the resolver
        /// still propagates instead of being reported as an absent node.
        /// </remarks>
        private bool TryDecodeRlp(in CappedArray<byte> rlp, ICappedArrayPool? bufferPool)
        {
            try
            {
                return DecodeRlp(rlp.AsSpan(), bufferPool, out _);
            }
            catch (TrieException)
            {
                return false;
            }
            catch (IndexOutOfRangeException)
            {
                return false;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool DecodeRlp(ReadOnlySpan<byte> data, ICappedArrayPool? bufferPool, out int itemsCount)
        {
            Metrics.IncrementTreeNodeRlpDecodings();

            int position = 0;
            int numberOfItems;
            if (StartsWithThreeHashes(data))
            {
                numberOfItems = itemsCount = 3;
            }
            else
            {
                NodeRlpReader reader = new(data);
                reader.ReadSequenceLength(ref position, out _);
                numberOfItems = itemsCount = CountUpToThreeItems(reader, position, data.Length);
            }

            if (numberOfItems < 2)
            {
                return false;
            }
            else if (numberOfItems > 2)
            {
                Volatile.Write(ref _nodeData, new BranchData());
            }
            else
            {
                DecodeLeafOrExtension(data, position, bufferPool);
            }

            return true;
        }

        /// <summary>Whether <paramref name="data"/> is a long list whose first three items are 32-byte strings.</summary>
        /// <remarks>
        /// The shape of most branches a trie walk resolves, told from five byte loads instead of reading the list header
        /// and three item lengths. Gives the item count the full read does, as three 33-byte items from offset 3 are three
        /// items whatever follows, but does not validate the list header.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool StartsWithThreeHashes(ReadOnlySpan<byte> data) =>
            data.Length >= 3 + 3 * (Hash256.Size + 1)
            && data[0] == 0xf9 && data[3] == 0xa0 && data[3 + Hash256.Size + 1] == 0xa0 && data[3 + 2 * (Hash256.Size + 1)] == 0xa0;

        /// <summary>Counts the items from <paramref name="position"/> to <paramref name="end"/>, stopping at three.</summary>
        /// <remarks>
        /// Unrolled: telling a branch from a two-item node needs no more than three items, and a loop's
        /// counter and limit test cost about as much per item as reading the item's length.
        /// The third item's length is still read, so a malformed one throws as it did in the loop.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int CountUpToThreeItems(NodeRlpReader reader, int position, int end)
        {
            if (position >= end) return 0;
            position += reader.PeekNextRlpLength(position);
            if (position >= end) return 1;
            position += reader.PeekNextRlpLength(position);
            if (position >= end) return 2;
            reader.PeekNextRlpLength(position);
            return 3;
        }

        /// <summary>Decodes the key, and a leaf's value, of a two-item node whose items start at <paramref name="position"/>.</summary>
        /// <remarks>
        /// Out of line so that <see cref="DecodeRlp"/> keeps no span or key locals of its own: those
        /// would make every call zero a large stack frame, and most decodes are branches, which need
        /// none of this.
        /// </remarks>
        [MethodImpl(MethodImplOptions.NoInlining)]
        private void DecodeLeafOrExtension(ReadOnlySpan<byte> data, int position, ICappedArrayPool? bufferPool)
        {
            NodeRlpReader reader = new(data);
            reader.DecodeByteArraySpan(ref position, out ReadOnlySpan<byte> keySpan);
            int keyEnd = position;
            // A malformed node, such as one in a peer's proof, must fail as a trie error rather than an index error.
            if (keySpan.IsEmpty) throw new TrieException("A compact trie path must contain a prefix byte.");
            if ((keySpan[0] & 0x20) != 0)
            {
                reader.DecodeByteArraySpan(ref position, out ReadOnlySpan<byte> valueSpan);
                Volatile.Write(ref _nodeData, CreateLeafData(keySpan, keyEnd, valueSpan, position, bufferPool));
            }
            else
            {
                Volatile.Write(ref _nodeData, new ExtensionData(HexPrefix.FromBytes(keySpan).key));
            }
        }

        public void ResolveKey(ITrieNodeResolver tree, ref TreePath path,
            ICappedArrayPool? bufferPool = null, bool canBeParallel = true)
        {
            if (Keccak is not null)
            {
                // please note it is totally fine to leave the RLP null here
                // this node will simply act as a ref only node (a ref to some node with unresolved data in the DB)
                return;
            }

            Keccak = GenerateKey(tree, ref path, bufferPool, canBeParallel);
        }

        public void ResolveExpectedKey(ITrieNodeResolver resolver, ref TreePath path, Hash256 expected)
        {
            Hash256? actual = Keccak ?? GenerateKey(resolver, ref path);
            if (actual != expected)
            {
                throw new InvalidOperationException($"Persisted node at {path} has hash {actual}, expected {expected}.");
            }

            Keccak = expected;
        }

        public Hash256? GenerateKey(ITrieNodeResolver tree, ref TreePath path,
            ICappedArrayPool? bufferPool = null, bool canBeParallel = true)
        {
            bool isRoot = path.Length == 0;
            CappedArray<byte> rlp = PrepareRlp(tree, ref path, bufferPool, canBeParallel, hashedAtOnce: true, out PreviousRlp previous);

            // Descendant nodes with RLP shorter than a hash are embedded in their parent.
            if (rlp.Length >= 32 || isRoot)
            {
                Metrics.IncrementTreeNodeHashCalculations();
                return ComputeKeccak(rlp.AsSpan(), previous);
            }

            return null;
        }

        internal CappedArray<byte> PrepareRlp(ITrieNodeResolver tree, ref TreePath path,
            ICappedArrayPool? bufferPool, bool canBeParallel) =>
            PrepareRlp(tree, ref path, bufferPool, canBeParallel, hashedAtOnce: false, out _);

        /// <param name="hashedAtOnce">Whether the caller hashes the returned RLP before encoding another node, and reads it no later.</param>
        /// <param name="previous">A re-encoded branch's RLP from before the re-encode, which <see cref="ComputeKeccak"/> may resume from.</param>
        [MethodImpl(PrepareRlpInlining)]
        private CappedArray<byte> PrepareRlp(ITrieNodeResolver tree, ref TreePath path,
            ICappedArrayPool? bufferPool, bool canBeParallel, bool hashedAtOnce, out PreviousRlp previous)
        {
            bool isRoot = path.Length == 0;
            previous = default;
            CappedArray<byte> rlp = ReadRlp();
            if (rlp.IsNull || IsDirty)
            {
                CappedArray<byte> fullRlp;
                if (IsBranch)
                {
                    previous = ReadPreviousRlp();
                    fullRlp = TrieNodeDecoder.RlpEncodeBranch(this, tree, ref path, bufferPool,
                        canBeParallel: isRoot && canBeParallel);
                    if (KeepsRlpOfHashedBranch)
                    {
                        if (hashedAtOnce && (isRoot || fullRlp.Length >= Hash256.Size)) return fullRlp;
                        fullRlp = StorableBranchRlp(fullRlp, bufferPool);
                    }
                }
                else
                {
                    fullRlp = IsLeaf ? TrieNodeDecoder.EncodeLeaf(this, bufferPool) : RlpEncode(tree, ref path, bufferPool, canBeParallel);
                }

                if (bufferPool is not null && rlp.IsNotNullOrEmpty)
                {
                    bufferPool.Return(in rlp);
                }

                WriteRlp(rlp = fullRlp);
            }

            return rlp;
        }

        internal void ResolvePreparedKey()
        {
            CappedArray<byte> rlp = ReadRlp();
            ResolvePreparedKey(in rlp);
        }

        private void ResolvePreparedKey(in CappedArray<byte> rlp)
        {
            if (rlp.Length >= 32)
            {
                Metrics.IncrementTreeNodeHashCalculations();
                Keccak = Nethermind.Core.Crypto.Keccak.Compute(rlp.AsSpan());
            }
        }

        internal void SetPreparedKey(in ValueHash256 hash)
        {
            Metrics.IncrementTreeNodeHashCalculations();
            Keccak = new Hash256(in hash);
        }

        internal CappedArray<byte> RlpEncode(ITrieNodeResolver tree, ref TreePath path, ICappedArrayPool? bufferPool = null, bool canBeParallel = false)
        {
            return NodeType switch
            {
                NodeType.Branch => TrieNodeDecoder.RlpEncodeBranch(this, tree, ref path, bufferPool,
                    canBeParallel: canBeParallel),
                NodeType.Extension => TrieNodeDecoder.EncodeExtension(this, tree, ref path, bufferPool, canBeParallel),
                NodeType.Leaf => TrieNodeDecoder.EncodeLeaf(this, bufferPool),
                _ => ThrowUnhandledNodeType(this)
            };

            [DoesNotReturn, StackTraceHidden]
            static CappedArray<byte> ThrowUnhandledNodeType(TrieNode item) => throw new TrieException($"An attempt was made to encode a trie node of type {item.NodeType}");
        }

        public Hash256? GetChildHash(int i)
        {
            CappedArray<byte> rlp = ReadRlp();
            if (rlp.IsNull)
            {
                return null;
            }

            NodeRlpReader nodeRlp = new(rlp);
            int position = SeekChildPosition(nodeRlp, i);
            if (!IsChildHashNext(nodeRlp, position))
            {
                return null;
            }

            nodeRlp.DecodeKeccak(ref position, out Hash256 keccak);
            return keccak;
        }

        /// <summary>Tells whether the child at <paramref name="position"/> is stored as its hash.</summary>
        /// <remarks>
        /// One prefix test on the common path: the trie embeds a child only below 32 bytes, so on well-formed
        /// data the hash prefix is the only item with 32 bytes of content. Anything else claiming 32 bytes is
        /// malformed and answers "hash" here, leaving the decode to reject it rather than reading it back as
        /// an embedded child.
        /// </remarks>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsChildHashNext(NodeRlpReader nodeRlp, int position)
        {
            if ((uint)position >= (uint)nodeRlp.Data.Length) throw new TrieException("Missing child prefix.");
            return nodeRlp.Data[position] == NodeRlpReader.KeccakRlpPrefix
                || nodeRlp.PeekPrefixAndContentLength(position).ContentLength == Hash256.Size;
        }

        public byte[]? GetInlineNodeRlp(int i)
        {
            CappedArray<byte> rlp = ReadRlp();
            if (rlp.IsNull)
            {
                return null;
            }

            NodeRlpReader nodeRlp = new(rlp);
            int position = SeekChildPosition(nodeRlp, i);

            if (!nodeRlp.IsSequenceNext(position))
            {
                return null;
            }

            return nodeRlp.Data.Slice(position, nodeRlp.PeekNextRlpLength(position)).ToArray();
        }

        public bool GetChildHashAsValueKeccak(int i, out ValueHash256 keccak)
        {
            Unsafe.SkipInit(out keccak);
            CappedArray<byte> rlp = ReadRlp();
            if (rlp.IsNull)
            {
                return false;
            }

            ReadOnlySpan<byte> span = rlp.AsSpan();
            if (span.Length == FullBranchRlpLength && (uint)i < BranchesCount)
            {
                // The length and index checks keep the child inside the span, so the reads need no bounds checks.
                ref byte child = ref Unsafe.Add(ref MemoryMarshal.GetReference(span), 3 + i * Rlp.LengthOfKeccakRlp);
                if (child == NodeRlpReader.KeccakRlpPrefix && IsBranch)
                {
                    keccak = Unsafe.ReadUnaligned<ValueHash256>(ref Unsafe.Add(ref child, 1));
                    return true;
                }
            }

            NodeRlpReader nodeRlp = new(span);
            int position = SeekChildPosition(nodeRlp, i);
            if (!IsChildHashNext(nodeRlp, position))
            {
                return false;
            }

            nodeRlp.DecodeValueKeccakNonNull(ref position, out keccak);
            return true;
        }

        public bool IsChildNull(int i)
        {
            if (!IsBranch)
            {
                ThrowNotABranch();
            }

            ref object? data = ref DataItem(i);
            if (data is null)
            {
                CappedArray<byte> rlp = ReadRlp();
                if (rlp.IsNotNull)
                {
                    NodeRlpReader nodeRlp = new(rlp);
                    return nodeRlp.PeekNextRlpLength(SeekChildPosition(nodeRlp, i)) == 1;
                }
            }

            return data is null || ReferenceEquals(data, _nullNode);

            [DoesNotReturn, StackTraceHidden]
            static void ThrowNotABranch() => throw new TrieException(
                    "An attempt was made to ask about whether a child is null on a non-branch node.");
        }

        /// <summary>The index of this branch's only non-null child, as <see cref="IsChildNull"/> tells them apart.</summary>
        /// <returns>The index; <c>-1</c> when the branch has no child; <see cref="SeveralChildren"/> when it has more than one.</returns>
        /// <remarks>One walk over the RLP, where asking <see cref="IsChildNull"/> per child seeks each from the start.</remarks>
        internal int FindOnlyChild()
        {
            if (!IsBranch)
            {
                ThrowNotABranch();
            }

            CappedArray<byte> rlp = ReadRlp();
            NodeRlpReader nodeRlp = new(rlp);
            int position = rlp.IsNotNull ? SeekChildPosition(nodeRlp, 0) : 0;
            int onlyChild = -1;
            for (int i = 0; i < BranchesCount; i++)
            {
                object? data = DataItem(i);
                bool isNull;
                if (data is null && rlp.IsNotNull)
                {
                    int length = nodeRlp.PeekNextRlpLength(position);
                    position += length;
                    isNull = length == 1;
                }
                else
                {
                    if (rlp.IsNotNull) position += nodeRlp.PeekNextRlpLength(position);
                    isNull = data is null || ReferenceEquals(data, _nullNode);
                }

                if (isNull) continue;
                if (onlyChild != -1) return SeveralChildren;
                onlyChild = i;
            }

            return onlyChild;

            [DoesNotReturn, StackTraceHidden]
            static void ThrowNotABranch() => throw new TrieException(
                    "An attempt was made to ask for the only child of a non-branch node.");
        }

        /// <summary>What <see cref="FindOnlyChild"/> returns for a branch with more than one child.</summary>
        internal const int SeveralChildren = -2;

        public bool TryGetDirtyChild(int i, [NotNullWhen(true)] out TrieNode? dirtyChild)
        {
            if (IsExtension)
            {
                i++;
            }

            ref object? data = ref DataItem(i);
            if (data is null)
            {
                dirtyChild = null;
                return false;
            }

            if (ReferenceEquals(data, _nullNode))
            {
                dirtyChild = null;
                return false;
            }

            if (data is Hash256)
            {
                dirtyChild = null;
                return false;
            }

            dirtyChild = (TrieNode)data;
            return dirtyChild.IsDirty;
        }

        public TrieNode? this[int i]
        {
            set { SetChild(i, value); }
        }

        public int AppendChildPath(ref TreePath currentPath, int childIndex)
        {
            int previousLength = currentPath.Length;
            if (IsExtension)
            {
                currentPath.AppendMut(Key);
            }
            else
            {
                currentPath.AppendMut(childIndex);
            }

            return previousLength;
        }

        public TrieNode? GetChild(ITrieNodeResolver tree, ref TreePath path, int childIndex)
        {
            int originalLength = path.Length;
            AppendChildPath(ref path, childIndex);
            TrieNode? childNode = GetChildWithChildPath(tree, ref path, childIndex);
            path.TruncateMut(originalLength);
            return childNode;
        }

        [MethodImpl(GetChildWithChildPathInlining)]
        public TrieNode? GetChildWithChildPath(ITrieNodeResolver tree, ref TreePath childPath, int childIndex, bool keepChildRef = false)
        {
            // No index shift for an extension: both ExtensionData slots hold the child, and SeekChildPosition skips the key.
            object? childOrRef = ResolveChildWithChildPath(tree, ref childPath, childIndex);

            TrieNode? child;
            if (ReferenceEquals(childOrRef, _nullNode) || childOrRef is null)
            {
                child = null;
            }
            else if (childOrRef is TrieNode childNode)
            {
                child = childNode;
            }
            else if (childOrRef is Hash256 reference)
            {
                child = tree.FindCachedOrUnknown(childPath, reference);
            }
            else
            {
                // we expect this to happen as a Trie traversal error (please see the stack trace above)
                // we need to investigate this case when it happens again
                ThrowUnexpectedTypeException(childIndex, childOrRef);
            }

            // pruning trick so we never store long persisted paths
            // Don't unresolve nodes with path length <= 4; there should be relatively few and they should fit
            // in RAM, but they are hit quite a lot, and don't have very good data locality.
            // That said, in practice, it does nothing notable, except for significantly improving benchmark score.
            if (PruneTraversedChildren && child?.IsPersisted == true && !keepChildRef && childPath.Length > 4 && childPath.Length % 2 == 0)
            {
                UnresolveChild(childIndex);
            }

            return child;

            [DoesNotReturn, StackTraceHidden]
            void ThrowUnexpectedTypeException(int childIndex, object childOrRef)
            {
                bool isKeccakCalculated = Keccak is not null && FullRlp.IsNotNull;
                bool isKeccakCorrect =
                    isKeccakCalculated && Keccak == Nethermind.Core.Crypto.Keccak.Compute(FullRlp.AsSpan());
                throw new TrieException(
                    $"Unexpected type found at position {childIndex} of {this} with {nameof(_nodeData)} of length {_nodeData?.Length}. Expected a {nameof(TrieNode)} or {nameof(Keccak)} but found {childOrRef?.GetType()} with a value of {childOrRef}. Keccak calculated? : {isKeccakCalculated}; Keccak correct? : {isKeccakCorrect}");
            }
        }

        [MethodImpl(SetChildInlining)]
        public void SetChild(int i, TrieNode? node)
        {
            if (IsSealed)
            {
                ThrowAlreadySealed();
            }

            SetItem(i, node);
            Keccak = null;

            [DoesNotReturn, StackTraceHidden]
            void ThrowAlreadySealed() => throw new InvalidOperationException(
                    $"{nameof(TrieNode)} {this} is already sealed when setting a child.");
        }

        /// <summary>
        /// Method to avoid expensive Stelem_Ref covariant checks
        /// when setting to object[] array
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetItem(int i, TrieNode? node) => DataItem(i) = node ?? _nullNode;

        public TrieNode CloneWithChangedKey(byte[] key)
        {
            TrieNode trieNode = Clone();
            trieNode.Key = key;
            return trieNode;
        }

        public TrieNode CloneForReadOnly(ITrieNodeResolver resolver, in TreePath path, Hash256 keccak)
        {
            CappedArray<byte> fullRlp = FullRlp;
            if (fullRlp.IsNull)
            {
                // // this happens in SyncProgressResolver
                // throw new InvalidAsynchronousStateException("Read only trie store is trying to read a transient node.");
                return new TrieNode(NodeType.Unknown, keccak);
            }

            // AsSpan forces an owned copy via the ReadOnlySpan ctor overload: FullRlp may be
            // pool-backed and returned to the pool while this read-only clone is still in use.
            TrieNode trieNode = new(NodeType.Unknown, keccak, fullRlp.AsSpan());
            trieNode.ResolveNode(resolver, path);
            trieNode.Keccak = keccak;
            return trieNode;
        }

        public TrieNode Clone()
        {
            TrieNode trieNode = new(this);

            CappedArray<byte> rlp = ReadRlp();
            if (rlp.IsNotNull)
            {
                trieNode.InitClonedRlp(rlp, this);
            }

            return trieNode;
        }

        /// <summary>
        /// Imagine a branch like this:
        ///        B
        /// ||||||||||||||||
        /// -T--TP-K--P--TT-
        /// where T is a transient child (not yet persisted) and P is a persisted child node and K is node hash
        /// After calling this method with <paramref name="skipPersisted"/> == <value>false</value> you will end up with
        ///        B
        /// ||||||||||||||||
        /// -A--AA-K--A--AA-
        /// where A is a <see cref="TrieNode"/> on which the <paramref name="action"/> was invoked.
        /// After calling this method with <paramref name="skipPersisted"/> == <value>true</value> you will end up with
        ///        B
        /// ||||||||||||||||
        /// -A--AP-K--P--AA-
        /// where A is a <see cref="TrieNode"/> on which the <paramref name="action"/> was invoked.
        /// Note that nodes referenced by hash are not called.
        /// </summary>
        public void CallRecursively(
            Action<TrieNode, Hash256?, TreePath> action,
            Hash256? storageAddress,
            ref TreePath currentPath,
            ITrieNodeResolver resolver,
            bool skipPersisted,
            in ILogger logger,
            int maxPathLength = Int32.MaxValue,
            bool resolveStorageRoot = true)
        {
            if (skipPersisted && IsPersisted)
            {
                if (logger.IsTrace) logger.Trace($"Skipping {this} - already persisted");
                return;
            }

            if (currentPath.Length >= maxPathLength)
            {
                action(this, storageAddress, currentPath);
                return;
            }

            if (_nodeData is BranchData branchData)
            {
                ref readonly BranchArray data = ref branchData.Branches;
                int previousLength = AppendChildPath(ref currentPath, 0);
                for (int i = 0; i < BranchArray.Length; i++)
                {
                    if (data[i] is TrieNode child)
                    {
                        if (logger.IsTrace) logger.Trace($"Persist recursively on child {i} {child} of {this}");
                        currentPath.SetLast(i);
                        child.CallRecursively(action, storageAddress, ref currentPath, resolver, skipPersisted, logger,
                            maxPathLength, resolveStorageRoot);
                    }
                }

                currentPath.TruncateMut(previousLength);
            }
            else if (_nodeData is ExtensionData extensionData)
            {
                if (extensionData.Value is TrieNode child)
                {
                    if (logger.IsTrace) logger.Trace($"Persist recursively on child 0 {child} of {this}");
                    int previousLength = AppendChildPath(ref currentPath, 0);
                    child.CallRecursively(action, storageAddress, ref currentPath, resolver, skipPersisted, logger,
                        maxPathLength, resolveStorageRoot);
                    currentPath.TruncateMut(previousLength);
                }
            }
            else if (_nodeData is LeafData leafData)
            {
                TrieNode? storageRoot = leafData.StorageRoot;
                if (resolveStorageRoot && (storageRoot is not null ||
                                           TryResolveStorageRoot(resolver, ref currentPath, out storageRoot)))
                {
                    if (logger.IsTrace)
                        logger.Trace($"Persist recursively on storage root {leafData.StorageRoot} of {this}");
                    Hash256 storagePathAddr;
                    using (currentPath.ScopedAppend(Key))
                    {
                        if (currentPath.Length != 64)
                            throw new TrieException(
                                $"unexpected storage path length. Total nibble count should add up to 64. Got {currentPath.Length}.");
                        storagePathAddr = currentPath.Path.ToCommitment();
                    }

                    TreePath emptyPath = TreePath.Empty;
                    storageRoot!.CallRecursively(
                        action,
                        storagePathAddr,
                        ref emptyPath,
                        resolver.GetStorageTrieNodeResolver(storagePathAddr),
                        skipPersisted,
                        logger);
                }
            }

            action(this, storageAddress, currentPath);
        }

        public ValueTask CallRecursivelyAsync(
            Func<TrieNode, Hash256?, TreePath, ValueTask> action,
            Hash256? storageAddress,
            ref TreePath currentPath,
            ITrieNodeResolver resolver,
            ILogger logger)
        {
            if (IsPersisted)
            {
                if (logger.IsTrace) logger.Trace($"Skipping {this} - already persisted");
                return default;
            }

            if (currentPath.Length >= Int32.MaxValue)
            {
                return action(this, storageAddress, currentPath);
            }

            if (_nodeData is not LeafData leafData)
            {
                if (_nodeData is null)
                {
                    return action(this, storageAddress, currentPath);
                }

                return CallRecursivelyNotLeafAsync(
                    action,
                    storageAddress,
                    currentPath,
                    resolver,
                    logger);
            }
            else
            {
                return CallRecursivelyLeafAsync(
                    action,
                    storageAddress,
                    currentPath,
                    resolver,
                    leafData,
                    logger);
            }
        }

        private async ValueTask CallRecursivelyNotLeafAsync(
            Func<TrieNode, Hash256?, TreePath, ValueTask> action,
            Hash256? storageAddress,
            TreePath currentPath,
            ITrieNodeResolver resolver,
            ILogger logger)
        {
            if (_nodeData is BranchData branchData)
            {
                for (int i = 0; i < BranchArray.Length; i++)
                {
                    if (branchData.Branches[i] is TrieNode child)
                    {
                        if (logger.IsTrace) logger.Trace($"Persist recursively on child {i} {child} of {this}");
                        int previousLength = AppendChildPath(ref currentPath, i);
                        await child.CallRecursivelyAsync(action, storageAddress, ref currentPath, resolver, logger);
                        currentPath.TruncateMut(previousLength);
                    }
                }
            }
            else if (_nodeData is ExtensionData extensionData)
            {
                if (extensionData.Value is TrieNode child)
                {
                    if (logger.IsTrace) logger.Trace($"Persist recursively on child 0 {child} of {this}");
                    int previousLength = AppendChildPath(ref currentPath, 0);
                    await child.CallRecursivelyAsync(action, storageAddress, ref currentPath, resolver, logger);
                    currentPath.TruncateMut(previousLength);
                }
            }

            await action(this, storageAddress, currentPath);
        }

        private async ValueTask CallRecursivelyLeafAsync(
            Func<TrieNode, Hash256?, TreePath, ValueTask> action,
            Hash256? storageAddress,
            TreePath currentPath,
            ITrieNodeResolver resolver,
            LeafData leafData,
            ILogger logger)
        {
            TrieNode? storageRoot = leafData.StorageRoot;
            if (storageRoot is not null || TryResolveStorageRoot(resolver, ref currentPath, out storageRoot))
            {
                if (logger.IsTrace) logger.Trace($"Persist recursively on storage root {storageRoot} of {this}");
                Hash256 storagePathAddr;
                using (currentPath.ScopedAppend(Key))
                {
                    if (currentPath.Length != 64)
                        throw new TrieException("unexpected storage path length. Total nibble count should add up to 64.");
                    storagePathAddr = currentPath.Path.ToCommitment();
                }

                TreePath emptyPath = TreePath.Empty;
                await storageRoot!.CallRecursivelyAsync(
                    action,
                    storagePathAddr,
                    ref emptyPath,
                    resolver.GetStorageTrieNodeResolver(storagePathAddr),
                    logger);
            }

            await action(this, storageAddress, currentPath);
        }

        /// <summary>
        /// Imagine a branch like this:
        ///        B
        /// ||||||||||||||||
        /// -T--TP----P--TT-
        /// where T is a transient child (not yet persisted) and P is a persisted child node
        /// After calling this method you will end up with
        ///        B
        /// ||||||||||||||||
        /// -T--T?----?--TT-
        /// where ? stands for an unresolved child (unresolved child is one for which we know the hash in RLP
        /// and for which we do not have an in-memory .NET object representation - TrieNode)
        /// Unresolved child can be resolved by calling ResolveChild(child_index).
        /// </summary>
        /// <param name="maxLevelsDeep">How many levels deep we will be pruning the child nodes.</param>
        public void PrunePersistedRecursively(int maxLevelsDeep)
        {
            maxLevelsDeep--;
            if (_nodeData is not LeafData leafData)
            {
                if (_nodeData is BranchData branchData)
                {
                    ref readonly BranchArray data = ref branchData.Branches;
                    for (int i = 0; i < BranchArray.Length; i++)
                    {
                        object? o = data[i];
                        if (o is TrieNode child)
                        {
                            if (child.IsPersisted)
                            {
                                Pruning.Metrics.DeepPrunedPersistedNodesCount++;
                                UnresolveChild(i);
                            }
                            else if (maxLevelsDeep != 0)
                            {
                                child.PrunePersistedRecursively(maxLevelsDeep);
                            }
                        }
                    }
                }
                else if (_nodeData is ExtensionData extension)
                {
                    if (extension.Value is TrieNode child)
                    {
                        if (child.IsPersisted)
                        {
                            Pruning.Metrics.DeepPrunedPersistedNodesCount++;
                            UnresolveChild(0);
                        }
                        else if (maxLevelsDeep != 0)
                        {
                            child.PrunePersistedRecursively(maxLevelsDeep);
                        }
                    }
                }
            }
            else if (leafData.StorageRoot?.IsPersisted == true)
            {
                leafData.StorageRoot = null;
            }

            // else
            // {
            //     // we assume that the storage root will get resolved during persistence even if not persisted yet
            //     // if this is not true then the code above that is commented out would be critical to call instead
            //     _storageRoot = null;
            // }
        }

        internal bool TryResolveStorageRoot(ITrieNodeResolver resolver, ref TreePath currentPath,
            [NotNullWhen(true)] out TrieNode? storageRoot)
        {
            bool hasStorage = false;

            if (_nodeData is LeafData data)
            {
                storageRoot = data.StorageRoot;
                if (storageRoot is not null)
                {
                    hasStorage = true;
                }
                else if (Value.Length > 64) // if not a storage leaf
                {
                    Hash256 storageRootKey = _accountDecoder.DecodeStorageRootOnly(Value.AsSpan());
                    if (storageRootKey != Nethermind.Core.Crypto.Keccak.EmptyTreeHash)
                    {
                        Hash256 storagePath;
                        using (currentPath.ScopedAppend(Key))
                        {
                            storagePath = currentPath.Path.ToCommitment();
                        }

                        hasStorage = true;
                        TreePath emptyPath = TreePath.Empty;
                        data.StorageRoot = storageRoot = resolver.GetStorageTrieNodeResolver(storagePath)
                            .FindCachedOrUnknown(in emptyPath, storageRootKey);
                    }
                }
            }
            else
            {
                storageRoot = null;
            }

            return hasStorage;
        }

        /// <summary>Returns the offset of child <paramref name="index"/> within this node's RLP.</summary>
        /// <param name="nodeRlp">This node's RLP; every caller has already established that it is present.</param>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int SeekChildPosition(NodeRlpReader nodeRlp, int index)
        {
            Debug.Assert(!nodeRlp.Data.IsEmpty, "Seeking a child of a node with no RLP");
            if (nodeRlp.Data.Length == FullBranchRlpLength && IsBranch)
            {
                return 3 + index * Rlp.LengthOfKeccakRlp;
            }
            if (index == 0 && IsExtension)
            {
                // Corner case, index is zero, but we are an extension
                // so we need to move to next item
                index = 1;
            }

            int position = 0;
            nodeRlp.SkipLength(ref position);
            nodeRlp.SkipItems(ref position, index);
            return position;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private object? ResolveChildWithChildPath(ITrieNodeResolver tree, ref TreePath childPath, int i)
        {
            // A resolved child needs no RLP, so the seqlock read stays behind that check. A branch's
            // slot is read from its inline array directly rather than through the interface indexer.
            ref object? data = ref _nodeData is BranchData branch ? ref branch[i] : ref DataItem(i);
            return data ?? ResolveChildFromRlp(tree, ref childPath, ref data, i);
        }

        /// <summary>Resolves child <paramref name="i"/> from this node's RLP and caches it in <paramref name="data"/>, its slot.</summary>
        /// <remarks>
        /// A hashed child of a full branch, the most common case, is resolved here; every other shape goes to
        /// <see cref="ResolveChildFromSparseRlp"/>, so that no item scan makes this frame save every register.
        /// </remarks>
        [MethodImpl(ResolveChildFromRlpInlining)]
        private object? ResolveChildFromRlp(ITrieNodeResolver tree, ref TreePath childPath, ref object? data, int i)
        {
            CappedArray<byte> rlp = ReadRlp();
            ReadOnlySpan<byte> span = rlp.AsSpan();
            int position = 3 + i * Rlp.LengthOfKeccakRlp;
            return span.Length == FullBranchRlpLength && IsBranch && span[position] == 160
                ? ResolveHashedChild(tree, ref childPath, ref data, span.Slice(position + 1, Hash256.Size))
                : ResolveChildFromSparseRlp(tree, ref childPath, ref data, i, rlp);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private object? ResolveChildFromAnyRlp(ITrieNodeResolver tree, ref TreePath childPath, ref object? data, int i, CappedArray<byte> rlp)
        {
            object? childOrRef = null;
            if (rlp.IsNotNull)
            {
                // Allows to load children in parallel
                NodeRlpReader nodeRlp = new(rlp);
                int position = SeekChildPosition(nodeRlp, i);

                if ((uint)position >= (uint)nodeRlp.Data.Length) throw new TrieException("Missing child prefix.");
                switch (nodeRlp.Data[position])
                {
                    case 0:
                    case 128:
                        {
                            data = childOrRef = _nullNode;
                            break;
                        }
                    case 160:
                        {
                            childOrRef = ResolveHashedChild(tree, ref childPath, ref data, nodeRlp.Data.Slice(position + 1, Hash256.Size));
                            break;
                        }
                    default:
                        {
                            int length = nodeRlp.PeekNextRlpLength(position);
                            TrieNode child = new(NodeType.Unknown, nodeRlp.Data.Slice(position, length).ToArray());
                            data = childOrRef = child;
                            break;
                        }
                }
            }

            return childOrRef;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static TrieNode ResolveHashedChild(ITrieNodeResolver tree, ref TreePath childPath, ref object? data, ReadOnlySpan<byte> hash)
        {
            // Not interned: both interned hashes are of payloads short enough to be embedded rather than hashed.
            Hash256 keccak = ReadChildHash(hash);
            TrieNode child = tree.FindCachedOrUnknown(childPath, keccak);
            data = child;
            return child;
        }

        /// <summary>
        /// Fast path for trie visitor which visit ranges. Assume node is persisted and has RLP. Does not check for
        /// data[i] and does not modify it as it assume its not in the cache most of the time.
        /// </summary>
        /// <param name="tree"></param>
        /// <param name="path"></param>
        /// <param name="output"></param>
        internal int ResolveAllChildBranch(ITrieNodeResolver tree, ref TreePath path, Span<TrieNode?> output)
        {
            int chCount = 0;
            CappedArray<byte> rlp = ReadRlp();
            if (rlp.IsNull)
            {
                path.AppendMut(0);
                for (int i = 0; i < 16; i++)
                {
                    path.SetLast(i);
                    TrieNode? n = GetChildWithChildPath(tree, ref path, i);
                    if (n is not null) chCount++;
                    output[i] = n;
                }

                path.TruncateOne();
                return chCount;
            }

            NodeRlpReader nodeRlp = new(rlp);
            int position = 0;
            nodeRlp.SkipLength(ref position);

            path.AppendMut(0);
            for (int i = 0; i < 16; i++)
            {
                if ((uint)position >= (uint)nodeRlp.Data.Length) throw new TrieException("Missing child prefix.");
                switch (nodeRlp.Data[position])
                {
                    case 0:
                    case 128:
                        {
                            position++;
                            output[i] = null;
                            break;
                        }
                    case 160:
                        {
                            path.SetLast(i);
                            nodeRlp.DecodeKeccak(ref position, out Hash256 keccak);
                            TrieNode child = tree.FindCachedOrUnknown(path, keccak);
                            chCount++;
                            output[i] = child;

                            break;
                        }
                    default:
                        {
                            int length = nodeRlp.PeekNextRlpLength(position);
                            TrieNode child = new(NodeType.Unknown, nodeRlp.Data.Slice(position, length).ToArray());
                            position += length;
                            chCount++;
                            output[i] = child;
                            break;
                        }
                }
            }

            path.TruncateOne();

            return chCount;
        }

        internal void UnresolveChild(int i)
        {
            ref object? data = ref DataItem(i);
            if (IsPersisted)
            {
                data = null;
            }
            else
            {
                if (data is TrieNode childNode)
                {
                    if (!childNode.IsPersisted)
                    {
                        ThrowNotPersisted();
                    }
                    else if (childNode.Keccak is not null) // if not by value node
                    {
                        data = childNode.Keccak;
                    }
                }
            }

            [DoesNotReturn, StackTraceHidden]
            static void ThrowNotPersisted() => throw new InvalidOperationException("Cannot unresolve a child that is not persisted yet.");
        }

        public ChildIterator CreateChildIterator() => new(this);

        // Allow faster forward child iteration by not re-skipping items on each child seek
        public ref struct ChildIterator(TrieNode node)
        {
            /// <summary>Sentinel for <see cref="_currentStreamIndex"/> before the first seek.</summary>
            private const int NoCursor = -1;

            private NodeRlpReader _nodeRlp;
            private int _position;

            /// <summary>Index of the child <see cref="_position"/> sits at, or <see cref="NoCursor"/>.</summary>
            private int _currentStreamIndex = NoCursor;

            private object? ResolveChildWithChildPath(ITrieNodeResolver tree, ref TreePath childPath, int i)
            {
                // A resolved child needs no RLP, so the seqlock read stays behind that check.
                ref object? data = ref node.DataItem(i);
                object? childOrRef = data;
                if (childOrRef is null)
                {
                    CappedArray<byte> rlp = node.ReadRlp();
                    if (rlp.IsNotNull)
                    {
                        // The cursor is only meaningful against the buffer it was measured on, and
                        // ReadRlp() can hand back a different one once WriteRlp swaps the node's array.
                        NodeRlpReader nodeRlp;
                        int position;
                        if ((uint)_currentStreamIndex <= (uint)i)
                        {
                            nodeRlp = _nodeRlp;
                            int toSkip = i - _currentStreamIndex;
                            position = _position;
                            nodeRlp.SkipItems(ref position, toSkip);
                            _currentStreamIndex += toSkip;
                        }
                        else
                        {
                            nodeRlp = _nodeRlp = new(rlp.AsSpan());
                            position = 0;
                            nodeRlp.SkipLength(ref position);
                            if (node.IsExtension)
                            {
                                nodeRlp.SkipItem(ref position);
                                i--;
                            }
                            else
                            {
                                nodeRlp.SkipItems(ref position, i);
                            }

                            _currentStreamIndex = i;
                        }

                        if ((uint)position >= (uint)nodeRlp.Data.Length) throw new TrieException("Missing child prefix.");
                        switch (nodeRlp.Data[position])
                        {
                            case 0:
                            case 128:
                                {
                                    data = childOrRef = _nullNode;
                                    position++;
                                    _currentStreamIndex++;
                                    break;
                                }
                            case 160:
                                {
                                    nodeRlp.DecodeKeccak(ref position, out Hash256 keccak);
                                    _currentStreamIndex++;

                                    TrieNode child = tree.FindCachedOrUnknown(childPath, keccak);
                                    data = childOrRef = child;

                                    break;
                                }
                            default:
                                {
                                    int length = nodeRlp.PeekNextRlpLength(position);
                                    TrieNode child = new(NodeType.Unknown, nodeRlp.Data.Slice(position, length).ToArray());
                                    data = childOrRef = child;
                                    break;
                                }
                        }

                        _position = position;
                    }
                }

                return childOrRef;
            }

            public TrieNode? GetChildWithChildPath(ITrieNodeResolver tree, ref TreePath childPath, int childIndex)
            {
                /* extensions store value before the child while branches store children before the value
                 * so just to treat them in the same way we update index on extensions
                 */
                childIndex = node.IsExtension ? childIndex + 1 : childIndex;
                object? childOrRef = ResolveChildWithChildPath(tree, ref childPath, childIndex);

                TrieNode? child;
                if (ReferenceEquals(childOrRef, _nullNode) || childOrRef is null)
                {
                    child = null;
                }
                else if (childOrRef is TrieNode childNode)
                {
                    child = childNode;
                }
                else if (childOrRef is Hash256 reference)
                {
                    child = tree.FindCachedOrUnknown(childPath, reference);
                }
                else
                {
                    // we expect this to happen as a Trie traversal error (please see the stack trace above)
                    // we need to investigate this case when it happens again
                    ThrowUnexpectedTypeException(node, childIndex, childOrRef);
                }

                // pruning trick so we never store long persisted paths
                // Don't unresolve nodes with path length <= 4; there should be relatively few and they should fit
                // in RAM, but they are hit quite a lot, and don't have very good data locality.
                // That said, in practice, it does nothing notable, except for significantly improving benchmark score.
                if (child?.IsPersisted == true && childPath.Length > 4 && childPath.Length % 2 == 0)
                {
                    node.UnresolveChild(childIndex);
                }

                return child;

                [DoesNotReturn, StackTraceHidden]
                static void ThrowUnexpectedTypeException(TrieNode @this, int childIndex, object childOrRef)
                {
                    bool isKeccakCalculated = @this.Keccak is not null && @this.FullRlp.IsNotNull;
                    bool isKeccakCorrect =
                        isKeccakCalculated && @this.Keccak == Nethermind.Core.Crypto.Keccak.Compute(@this.FullRlp.AsSpan());
                    throw new TrieException(
                        $"Unexpected type found at position {childIndex} of {@this} with {nameof(_nodeData)} of length {@this._nodeData?.Length}. Expected a {nameof(TrieNode)} or {nameof(Keccak)} but found {childOrRef?.GetType()} with a value of {childOrRef}. Keccak calculated? : {isKeccakCalculated}; Keccak correct? : {isKeccakCorrect}");
                }
            }
        }
    }
}
