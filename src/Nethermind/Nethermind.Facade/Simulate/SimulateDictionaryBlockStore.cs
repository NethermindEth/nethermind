// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using Nethermind.Blockchain.Blocks;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Facade.Simulate;

/// <remarks>
/// The base store is the node's live writable one, so every mutator must stay overridden here.
/// </remarks>
public class SimulateDictionaryBlockStore(IBlockStore baseBlockStore) : IBlockStore, IClearableCache
{
    private readonly Dictionary<Hash256AsKey, Block> _blockDict = [];
    private readonly BlockDecoder _blockDecoder = new();

    public void Insert(Block block, WriteFlags writeFlags = WriteFlags.None) =>
        _blockDict[block.Hash!] = block;

    /// <remarks>Simulation builds blocks and never receives encoded bodies.</remarks>
    public void Insert(BlockHeader header, ReadOnlySpan<byte> body, WriteFlags writeFlags = WriteFlags.None) =>
        throw new NotSupportedException();

    /// <remarks>Everything inserted is held in memory for the simulation only.</remarks>
    public void Flush() { }

    public void DeleteRange(ulong fromInclusive, ulong toExclusive)
    {
        // Iterates what is held rather than the span: the interface promises a cost independent of the range, and
        // a caller's chunk can be millions of heights wide.
        List<Hash256AsKey> covered = [];
        foreach ((Hash256AsKey blockHash, Block block) in _blockDict)
        {
            if (block.Number >= fromInclusive && block.Number < toExclusive) covered.Add(blockHash);
        }

        foreach (Hash256AsKey blockHash in covered) _blockDict.Remove(blockHash);
    }

    public void Delete(ulong blockNumber, Hash256 blockHash) =>
        _blockDict.Remove(blockHash);

    public Block? Get(ulong blockNumber, Hash256 blockHash, RlpBehaviors rlpBehaviors = RlpBehaviors.None, bool shouldCache = true)
    {
        if (_blockDict.TryGetValue(blockHash, out Block? block))
        {
            return block;
        }

        block = baseBlockStore.Get(blockNumber, blockHash, rlpBehaviors, false);
        if (block is not null && shouldCache)
        {
            Cache(block);
        }
        return block;
    }

    public MemoryManager<byte>? GetOwnedRlp(ulong blockNumber, Hash256 blockHash)
    {
        if (_blockDict.TryGetValue(blockHash, out Block? block))
        {
            return ArrayMemoryManager.From(_blockDecoder.Encode(block));
        }
        return baseBlockStore.GetOwnedRlp(blockNumber, blockHash);
    }

    public ReceiptRecoveryBlock? GetReceiptRecoveryBlock(ulong blockNumber, Hash256 blockHash) =>
        _blockDict.TryGetValue(blockHash, out Block? block)
            ? new ReceiptRecoveryBlock(block)
            : baseBlockStore.GetReceiptRecoveryBlock(blockNumber, blockHash);

    public void Cache(Block block)
        => Insert(block);

    public bool HasBlock(ulong blockNumber, Hash256 blockHash)
        => _blockDict.ContainsKey(blockHash) || baseBlockStore.HasBlock(blockNumber, blockHash);

    void IClearableCache.ClearCache() =>
        _blockDict.Clear();
}
