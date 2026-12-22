// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Arkiv.Sync;

/// <summary>The stock full-state finder, which also finds the block the Arkiv store is at, however far below the best known header.</summary>
/// <remarks>The stock one looks 128 blocks down, and the headers move on while a peer's state is fetched: state sync would never end.</remarks>
public sealed class ArkivFullStateFinder(IFullStateFinder inner, ArkivChain chain, IBlockTree blockTree, IStateReader stateReader) : IFullStateFinder
{
    // After a kill the last account trie written is up to Pruning.MaxUnpersistedBlockCount (300) blocks below the store's head.
    private const int MaxLookupBack = 1024;

    public ulong FindBestFullState()
    {
        ulong found = inner.FindBestFullState();
        (ulong number, Hash256 hash) = chain.Head;
        if (number <= found || !chain.IsCanonical(number, hash)) return found;

        BlockHeader? header = blockTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number);
        for (int i = 0; i < MaxLookupBack && header is not null && header.Number > found; i++)
        {
            if (stateReader.HasStateForBlock(header)) return header.Number;
            header = blockTree.FindParentHeader(header, BlockTreeLookupOptions.TotalDifficultyNotNeeded);
        }
        return found;
    }

    public void OnStateSynced(ulong blockNumber) => inner.OnStateSynced(blockNumber);
}
