// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Runtime.CompilerServices;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.State.Proofs;

internal static partial class IndexedTrieRoot
{
    private readonly struct ProofState
    {
        public void Record(ReadOnlySpan<byte> encoded) { }
    }

    internal readonly ref partial struct Calculator<T, TEncoder>(ReadOnlySpan<T> items, TEncoder encoder)
    {
        private readonly ReadOnlySpan<T> _items = items;
        private readonly TEncoder _encoder = encoder;

        private ReadOnlySpan<NodeReference> Leaves => default;
        private int ProofPosition => -1;

        // Stateless guests run single-threaded without SIMD batching and never build RPC Merkle proofs.
        public Hash256 Calculate(bool canBeParallel = true, int minItemsForParallel = MinItemsForParallelRootHash)
        {
            if (_items.IsEmpty) return Keccak.EmptyTreeHash;
            _encoder.PreparePositions(_items, 0, _items.Length);
            if (_items.Length == 1) return ToRootHash(Leaf(GetKey(0, 1), 0, 0));
            return ToRootHash(Build<OffFlag, OffFlag>(0, _items.Length, 0, ref Unsafe.NullRef<ProofState>()));
        }

        private NodeReference ProofLeaf(Key key, int depth, int position, bool precomputed, ref ProofState proof) => default;

        private int GetLength(int position) => _encoder.GetLength(_items[GetIndex(position, _items.Length)]);
    }

    private static Key GetKeyFromZeroPosition(int position, int zeroPosition) => GetKeyCore(position, zeroPosition);
}
