// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Trie;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Nethermind.State.Flat.History")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("Nethermind.State.Flat.History.Test")]

namespace Nethermind.State.Proofs
{
    /// <summary>
    /// EIP-1186 style proof collector.
    /// Uses path-based traversal via <see cref="TreePathContextWithStorage"/> instead of
    /// hash-based node tracking, which correctly handles inline trie nodes (nodes smaller
    /// than 32 bytes that have no standalone hash).
    /// </summary>
    public class AccountProofCollector : ITreeVisitor<TreePathContextWithStorage>
    {
        private readonly Address _address = Address.Zero;
        private readonly AccountProof _accountProof;
        private bool _accountExists;

        private readonly ValueHash256 _hashedAddress;
        private readonly ValueHash256[] _hashedStorageKeys;
        private readonly List<byte[]> _accountProofItems = [];
        private readonly List<byte[]>[] _storageProofItems;
        private readonly CancellationToken _cancellationToken;

        // Measured crossover: up to four keys a linear scan is as fast as sorting once and binary searching per node.
        private const int SortedLookupMinKeys = 5;

        // The requested keys in trie order and the request index of each. All keys under one trie path form one
        // contiguous run here, so a node finds its keys with one binary search instead of a scan of every key.
        // Built on the first storage node, so account-only proofs and small requests never pay for it.
        private ValueHash256[]? _sortedStorageKeys;
        private int[]? _sortedStorageKeyIndices;

        internal CancellationToken CancellationToken => _cancellationToken;

        internal ValueHash256 HashedAddress => _hashedAddress;

        internal List<byte[]> AccountProofItems => _accountProofItems;

        internal List<byte[]> StorageProofItems(int index) => _storageProofItems[index];

        internal void SetStorageValue(int index, byte[] value) => _accountProof.StorageProofs[index].Value = value;

        internal void SetAccount(in AccountStruct account)
        {
            _accountExists = true;
            _accountProof.Nonce = account.Nonce;
            _accountProof.Balance = account.Balance;
            _accountProof.StorageRoot = account.StorageRoot.ToCommitment();
            _accountProof.CodeHash = account.CodeHash.ToCommitment();
        }

        internal ReadOnlyMemory<ValueHash256> GetHashedStorageKeys() => _hashedStorageKeys;

        private static ValueHash256 ToKey(byte[] index) => ValueKeccak.Compute(index);

        private static byte[] ToKey(UInt256 index)
        {
            byte[] bytes = new byte[32];
            index.ToBigEndian(bytes);
            return bytes;
        }

        private AccountProofCollector(ReadOnlySpan<byte> hashedAddress, IEnumerable<ValueHash256>? keccakStorageKeys, int length, byte[][]? storageKeys)
        {
            keccakStorageKeys ??= [];

            ArgumentOutOfRangeException.ThrowIfNotEqual(hashedAddress.Length, Hash256.Size, nameof(hashedAddress));
            _hashedAddress = new ValueHash256(hashedAddress);

            _accountProof = new AccountProof
            {
                StorageProofs = new StorageProof[length],
                Address = _address
            };

            _hashedStorageKeys = new ValueHash256[length];
            _storageProofItems = new List<byte[]>[length];
            for (int i = 0; i < _storageProofItems.Length; i++)
            {
                _storageProofItems[i] = [];
            }

            int j = 0;
            foreach (ValueHash256 storageKey in keccakStorageKeys)
            {
                _hashedStorageKeys[j] = storageKey;
                _accountProof.StorageProofs[j] = new StorageProof
                {
                    Key = storageKeys?[j].WithoutLeadingZeros().ToArray(),
                    Value = Bytes.ZeroByte
                };
                j++;
            }
        }

        /// <summary>Only for testing</summary>
        internal AccountProofCollector(ReadOnlySpan<byte> hashedAddress, Hash256[]? keccakStorageKeys)
            : this(hashedAddress, keccakStorageKeys?.Select(static keccak => (ValueHash256)keccak).ToArray()) { }

        /// <summary>Only for testing</summary>
        internal AccountProofCollector(ReadOnlySpan<byte> hashedAddress, ValueHash256[]? keccakStorageKeys)
            : this(hashedAddress, keccakStorageKeys, keccakStorageKeys?.Length ?? 0, null) { }

        public AccountProofCollector(ReadOnlySpan<byte> hashedAddress, params byte[][]? storageKeys)
            : this(hashedAddress, storageKeys?.Select(ToKey), storageKeys?.Length ?? 0, storageKeys) { }

        public AccountProofCollector(Address address, params byte[][] storageKeys)
            : this(Keccak.Compute(address.Bytes).Bytes, storageKeys)
            => _accountProof.Address = _address = address;

        public AccountProofCollector(Address address, IEnumerable<UInt256> storageKeys)
            : this(address, storageKeys.Select(ToKey).ToArray()) { }

        public AccountProofCollector(Address address, IReadOnlyCollection<UInt256> storageKeys, CancellationToken cancellationToken = default)
        {
            _cancellationToken = cancellationToken;
            _accountProof = new AccountProof
            {
                StorageProofs = new StorageProof[storageKeys.Count],
                Address = _address = address
            };
            _hashedAddress = ValueKeccak.Compute(_address.Bytes);
            _hashedStorageKeys = new ValueHash256[storageKeys.Count];
            _storageProofItems = new List<byte[]>[storageKeys.Count];

            if (KeccakHash.MaxBatchWidth != 0 && storageKeys.Count >= (Avx512F.IsSupported ? 2 : KeccakHash.MaxBatchWidth))
            {
                InitializeBatchedStorageProofs(storageKeys);
                return;
            }

            ValueHash256 keyBuffer = default;
            using IEnumerator<UInt256> keys = storageKeys.GetEnumerator();
            for (int j = 0; keys.MoveNext(); j++)
            {
                keys.Current.ToBigEndian(keyBuffer.BytesAsSpan);
                _hashedStorageKeys[j] = ValueKeccak.Compute(keyBuffer.Bytes);
                SetStorageProof(j, keyBuffer.Bytes);
            }
        }

        private void SetStorageProof(int index, ReadOnlySpan<byte> key)
        {
            _storageProofItems[index] = [];
            _accountProof.StorageProofs[index] = new StorageProof
            {
                Key = key.ToArray(),
                Value = Bytes.ZeroByte
            };
        }

        private const int MaxHashBatchSize = 8;
        private const int KeccakRate = 136;
        private const int VectorByteLength = 32;
        private const int StorageHashBufferLength = MaxHashBatchSize * (KeccakRate + Keccak.Size);

        [InlineArray(StorageHashBufferLength / VectorByteLength)]
        private struct StorageHashBuffer
        {
            private Vector256<byte> _element0;
        }

        [SkipLocalsInit]
        private void InitializeBatchedStorageProofs(IReadOnlyCollection<UInt256> storageKeys)
        {
            int rate = Avx512F.IsSupported ? Keccak.Size : KeccakRate;
            int batchSize = KeccakHash.MaxBatchWidth;
            Unsafe.SkipInit(out StorageHashBuffer buffer);
            Span<byte> storage = MemoryMarshal.AsBytes((Span<Vector256<byte>>)buffer);
            Span<byte> blocks = storage[..(batchSize * rate)];
            Span<byte> hashes = storage[(MaxHashBatchSize * rate)..];
            blocks.Clear();
            for (int i = 0; !Avx512F.IsSupported && i < batchSize; i++)
            {
                blocks[i * rate + Keccak.Size] = 1;
                blocks[i * rate + rate - 1] = 128;
            }
            int j = 0;
            int pending = 0;
            using IEnumerator<UInt256> keys = storageKeys.GetEnumerator();
            for (; keys.MoveNext(); j++)
            {
                Span<byte> key = blocks.Slice(pending * rate, Keccak.Size);
                keys.Current.ToBigEndian(key);
                SetStorageProof(j, key);
                if (++pending == batchSize)
                {
                    SetStoragePaths(blocks, hashes, j + 1 - batchSize, batchSize);
                    pending = 0;
                }
            }
            int tailStart = 0;
            if (Avx512F.IsSupported && pending >= 2)
            {
                SetStoragePaths(blocks, hashes, j - pending, pending);
                tailStart = pending;
            }
            for (int i = tailStart; i < pending; i++)
                _hashedStorageKeys[j - pending + i] = ValueKeccak.Compute(blocks.Slice(i * rate, Keccak.Size));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetStoragePaths(Span<byte> blocks, Span<byte> hashes, int start, int count)
        {
            if (Avx512F.IsSupported)
                KeccakHash.ComputeHash32Bytes8Avx512(ref blocks[0], ref hashes[0]);
            else
                KeccakHash.ComputePaddedBatch(ref blocks[0], KeccakRate, KeccakHash.MaxBatchWidth, ref hashes[0]);
            for (int i = 0; i < count; i++)
                _hashedStorageKeys[start + i] = new ValueHash256(hashes.Slice(i * Keccak.Size, Keccak.Size));
        }

        public AccountProof BuildResult()
        {
            // EIP-1186 distinguishes a non-existent account from an empty existing account by
            // returning zero hashes for the absent account case instead of the canonical empty hashes.
            if (!_accountExists)
            {
                _accountProof.CodeHash = Hash256.Zero;
                _accountProof.StorageRoot = Hash256.Zero;
            }

            _accountProof.Proof = _accountProofItems.ToArray();
            for (int i = 0; i < _storageProofItems.Length; i++)
            {
                _accountProof.StorageProofs[i].Proof = _storageProofItems[i].ToArray();
            }
            return _accountProof;
        }

        public (IReadOnlyList<byte[]> AccountProof, IReadOnlyList<byte[]>[] StorageProof) GetRawResult()
            => (_accountProofItems, _storageProofItems);

        public bool IsFullDbScan => false;

        public bool ShouldVisit(in TreePathContextWithStorage ctx, in ValueHash256 nextNode)
        {
            _cancellationToken.ThrowIfCancellationRequested();

            if (ctx.Storage is null)
            {
                // Account trie: follow the path leading to our target account. Once we've reached
                // the target leaf, only descend further (into the storage trie) when storage slots
                // were actually requested.
                if (!IsPrefix(_hashedAddress, ctx.Path)) return false;
                return _hashedStorageKeys.Length != 0 || ctx.Path.Length < Hash256.Size * 2;
            }

            // Storage trie: visit nodes on the path to any requested storage slot
            if (EnsureSortedLookup())
            {
                int first = FirstSortedKeyAtOrAfter(ctx.Path);
                return first < _sortedStorageKeys!.Length && ComparePrefix(_sortedStorageKeys[first], ctx.Path) == 0;
            }

            for (int i = 0; i < _hashedStorageKeys.Length; i++)
            {
                if (IsPrefix(_hashedStorageKeys[i], ctx.Path))
                    return true;
            }
            return false;
        }

        public void VisitTree(in TreePathContextWithStorage ctx, in ValueHash256 rootHash) { }

        // Only nodes on a requested path get here, and without one the result would read as an absent account or slot.
        public void VisitMissingNode(in TreePathContextWithStorage ctx, in ValueHash256 nodeHash) =>
            throw new MissingTrieNodeException($"missing trie node {nodeHash} (path {ctx.Path})", ctx.Storage, ctx.Path, new Hash256(nodeHash));

        public void VisitBranch(in TreePathContextWithStorage ctx, TrieNode node)
            => AddProofItem(node, ctx);

        public void VisitExtension(in TreePathContextWithStorage ctx, TrieNode node)
            => AddProofItem(node, ctx);

        public void VisitLeaf(in TreePathContextWithStorage ctx, TrieNode node)
        {
            AddProofItem(node, ctx);

            // Account-leaf fields are written from VisitAccount (the visitor framework decodes
            // the account for us, so we avoid decoding the same RLP twice).
            if (ctx.Storage is null) return;

            // Storage leaf: record the decoded value for every requested slot whose full path
            // ends at this leaf. Storage leaf Values are always RLP-encoded in a valid trie.
            if (EnsureSortedLookup())
            {
                ValueHash256[] sortedKeys = _sortedStorageKeys!;
                for (int j = FirstSortedKeyAtOrAfter(ctx.Path); j < sortedKeys.Length && ComparePrefix(sortedKeys[j], ctx.Path) == 0; j++)
                {
                    if (IsFullPathMatch(sortedKeys[j], ctx.Path, node.Key))
                    {
                        RlpReader reader = new(node.Value.AsSpan());
                        _accountProof.StorageProofs[_sortedStorageKeyIndices![j]].Value = reader.DecodeByteArray();
                    }
                }
                return;
            }

            for (int i = 0; i < _hashedStorageKeys.Length; i++)
            {
                if (IsFullPathMatch(_hashedStorageKeys[i], ctx.Path, node.Key))
                {
                    RlpReader reader = new(node.Value.AsSpan());
                    _accountProof.StorageProofs[i].Value = reader.DecodeByteArray();
                }
            }
        }

        public void VisitAccount(in TreePathContextWithStorage ctx, TrieNode node, in AccountStruct account)
        {
            // ctx.Path here already includes the leaf's key (it's leafContext, not nodeContext).
            if (IsFullPathMatch(_hashedAddress, ctx.Path)) SetAccount(account);
        }

        private void AddProofItem(TrieNode node, in TreePathContextWithStorage ctx)
        {
            // Inline nodes have no standalone hash; their RLP is already embedded in the parent's
            // RLP, so EIP-1186 / go-ethereum convention is to omit them from the proof entries.
            if (node.Keccak is null) return;

            byte[] rlp = node.FullRlp.ToArray() ?? throw new TrieException("A visited proof node must have encoded RLP.");
            if (ctx.Storage is null)
            {
                _accountProofItems.Add(rlp);
                return;
            }

            // Add the node RLP to every storage proof whose path passes through this node.
            if (EnsureSortedLookup())
            {
                ValueHash256[] sortedKeys = _sortedStorageKeys!;
                for (int j = FirstSortedKeyAtOrAfter(ctx.Path); j < sortedKeys.Length && ComparePrefix(sortedKeys[j], ctx.Path) == 0; j++)
                {
                    _storageProofItems[_sortedStorageKeyIndices![j]].Add(rlp);
                }
                return;
            }

            for (int i = 0; i < _hashedStorageKeys.Length; i++)
            {
                if (IsPrefix(_hashedStorageKeys[i], ctx.Path))
                    _storageProofItems[i].Add(rlp);
            }
        }

        /// <summary>
        /// Returns whether the request has enough keys for the sorted lookup, and builds the sorted keys on the first call.
        /// </summary>
        private bool EnsureSortedLookup()
        {
            if (_sortedStorageKeys is not null) return true;
            if (_hashedStorageKeys.Length < SortedLookupMinKeys) return false;

            ValueHash256[] sortedKeys = _hashedStorageKeys.AsSpan().ToArray();
            int[] indices = new int[sortedKeys.Length];
            for (int i = 0; i < indices.Length; i++) indices[i] = i;
            Array.Sort(sortedKeys, indices);
            _sortedStorageKeyIndices = indices;
            _sortedStorageKeys = sortedKeys;
            return true;
        }

        /// <summary>
        /// Returns the first position in the sorted keys whose leading <paramref name="path"/> nibbles are not below the path.
        /// </summary>
        private int FirstSortedKeyAtOrAfter(in TreePath path)
        {
            ValueHash256[] sortedKeys = _sortedStorageKeys!;
            int low = 0;
            int high = sortedKeys.Length;
            while (low < high)
            {
                int middle = low + ((high - low) >> 1);
                if (ComparePrefix(sortedKeys[middle], path) < 0)
                    low = middle + 1;
                else
                    high = middle;
            }
            return low;
        }

        /// <summary>
        /// Compares the leading <paramref name="path"/> nibbles of <paramref name="key"/> with the path.
        /// </summary>
        private static int ComparePrefix(in ValueHash256 key, in TreePath path)
        {
            int length = path.Length;
            int fullBytes = length / 2;
            int result = key.Bytes[..fullBytes].SequenceCompareTo(path.Path.Bytes[..fullBytes]);
            if (result != 0 || (length & 1) == 0) return result;
            return (key.Bytes[fullBytes] >> 4) - (path.Path.Bytes[fullBytes] >> 4);
        }

        /// <summary>
        /// Returns true if <paramref name="currentPath"/> is a prefix of <paramref name="targetPath"/>.
        /// An empty path is a prefix of every target.
        /// </summary>
        private static bool IsPrefix(in ValueHash256 targetPath, in TreePath currentPath) =>
            currentPath.Length <= Hash256.Size * 2 && ComparePrefix(targetPath, currentPath) == 0;

        /// <summary>
        /// Returns true if the full trie path (context path + leaf node key) exactly equals <paramref name="targetPath"/>.
        /// </summary>
        private static bool IsFullPathMatch(in ValueHash256 targetPath, TreePath ctxPath, byte[]? nodeKey)
        {
            if (nodeKey is null || ctxPath.Length + nodeKey.Length != Hash256.Size * 2 || !IsPrefix(targetPath, ctxPath)) return false;

            for (int i = 0; i < nodeKey.Length; i++)
            {
                int depth = ctxPath.Length + i;
                byte packed = targetPath.Bytes[depth / 2];
                int nibble = depth % 2 == 0 ? packed >> 4 : packed & 0x0F;
                if (nodeKey[i] != nibble) return false;
            }
            return true;
        }

        /// <summary>
        /// Returns true if <paramref name="fullPath"/> exactly equals <paramref name="targetPath"/>.
        /// Used at the account leaf where the context path already includes the leaf's key.
        /// </summary>
        private static bool IsFullPathMatch(in ValueHash256 targetPath, TreePath fullPath) =>
            fullPath.Length == Hash256.Size * 2 && fullPath.Path == targetPath;
    }
}
