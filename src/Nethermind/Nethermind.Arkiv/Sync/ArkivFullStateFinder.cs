// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Arkiv.Sync;

/// <summary>
/// Nethermind's full-state finder, which also reports the block the Arkiv store is at (<see cref="ArkivChain.Head"/>)
/// while that block is on the chain this node follows (<see cref="ArkivChain.IsCanonical"/>) and the node has its local
/// account trie, however far below the head and the best known header it is.
/// </summary>
/// <remarks>
/// <para>
/// The stock finder looks for state only within 128 blocks of the head and of the best known header. A store installed
/// from a peer's copy (<see cref="ArkivStateSyncRunner"/>) can be further below the best known header by the time the
/// install ends, as the node's headers keep moving while the copy downloads: the stock finder then reports no state,
/// the node stays in state sync, and every start fetches the same copy again. Sync mode selection, the block downloader
/// and the state-sync runner ask this finder, so the node goes on from the installed block whatever the distance.
/// </para>
/// <para>
/// Once the node processes blocks, the store follows them, and the stock finder reaches those from the head. A store at
/// a block that left the chain this node follows, or whose local trie the node does not hold, is not reported.
/// </para>
/// </remarks>
public sealed class ArkivFullStateFinder(IFullStateFinder inner, ArkivChain chain, IBlockTree blockTree, IStateReader stateReader) : IFullStateFinder
{
    public ulong FindBestFullState()
    {
        ulong found = inner.FindBestFullState();
        (ulong number, Hash256 hash) = chain.Head;
        if (number <= found || !chain.IsCanonical(number, hash)) return found;
        BlockHeader? header = blockTree.FindHeader(hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, number);
        return header is not null && stateReader.HasStateForBlock(header) ? number : found;
    }
}
