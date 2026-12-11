// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain.Blocks;
using Nethermind.Core;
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
    private readonly Dictionary<ulong, Block> _blockNumDict = [];
    private readonly BlockDecoder _blockDecoder = new();

    public void Insert(Block block, WriteFlags writeFlags = WriteFlags.None)
    {
        _blockDict[block.Hash] = block;
        _blockNumDict[block.Number] = block;
    }

    /// <remarks>Simulation builds blocks and never receives encoded bodies.</remarks>
    public void Insert(BlockHeader header, ReadOnlySpan<byte> body, WriteFlags writeFlags = WriteFlags.None) =>
        throw new NotSupportedException();

    public void DeleteRange(ulong fromInclusive, ulong toExclusive)
    {
        // Iterates what is held rather than the span: the interface promises a cost independent of the range, and
        // a caller's chunk can be millions of heights wide.
        List<ulong> covered = [];
        foreach (ulong number in _blockNumDict.Keys)
        {
            if (number >= fromInclusive && number < toExclusive) covered.Add(number);
        }

        foreach (ulong number in covered)
        {
            if (_blockNumDict.Remove(number, out Block? block) && block.Hash is not null)
            {
                _blockDict.Remove(block.Hash);
            }
        }
    }

    public void Delete(ulong blockNumber, Hash256 blockHash)
    {
        _blockDict.Remove(blockHash);
        _blockNumDict.Remove(blockNumber);
    }

    public Block? Get(ulong blockNumber, Hash256 blockHash, RlpBehaviors rlpBehaviors = RlpBehaviors.None, bool shouldCache = true)
    {
        if (_blockNumDict.TryGetValue(blockNumber, out Block block))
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

    public byte[]? GetRlp(ulong blockNumber, Hash256 blockHash)
    {
        if (_blockNumDict.TryGetValue(blockNumber, out Block block))
        {
            return _blockDecoder.Encode(block);
        }
        return baseBlockStore.GetRlp(blockNumber, blockHash);
    }

    public ReceiptRecoveryBlock? GetReceiptRecoveryBlock(ulong blockNumber, Hash256 blockHash) =>
        _blockNumDict.TryGetValue(blockNumber, out Block block)
            ? new ReceiptRecoveryBlock(block)
            : baseBlockStore.GetReceiptRecoveryBlock(blockNumber, blockHash);

    public void Cache(Block block)
        => Insert(block);

    public Block? GetCached(Hash256 blockHash) =>
        _blockDict.TryGetValue(blockHash, out Block? block) ? block : baseBlockStore.GetCached(blockHash);

    public bool HasBlock(ulong blockNumber, Hash256 blockHash)
        => _blockNumDict.ContainsKey(blockNumber) || baseBlockStore.HasBlock(blockNumber, blockHash);

    void IClearableCache.ClearCache()
    {
        _blockDict.Clear();
        _blockNumDict.Clear();
    }
}
