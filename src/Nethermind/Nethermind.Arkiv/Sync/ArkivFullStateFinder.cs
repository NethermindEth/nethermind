// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Arkiv.Sync;

/// <summary>
/// Nethermind's full-state finder, which also finds the block the Arkiv store is at, however far that is below the best
/// known header.
/// </summary>
/// <remarks>
/// The stock finder looks 128 blocks down from the head and from the best known header. The headers of a node that takes a
/// peer's state move on meanwhile, and again while the node is down, so it would report no state and state sync would never end.
/// </remarks>
public sealed class ArkivFullStateFinder(IFullStateFinder inner, ArkivChain chain, IBlockTree blockTree, IStateReader stateReader) : IFullStateFinder
{
    // The account tries of the last blocks are in memory until pruning writes them (Pruning.MaxUnpersistedBlockCount, 300):
    // after a kill the last one written is that far below the store's head, and the blocks between are processed again.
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
