// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Arkiv.Sync;

/// <summary>
/// Nethermind's full-state finder, which also reports the block of a peer's store copy this node installed
/// (<see cref="ArkivChain.InstalledPeerStore"/>) while the open native store is that copy, its block is the recorded
/// head and on the chain this node follows (<see cref="ArkivChain.IsCanonical"/>), and the node has its local account
/// trie, however far below the head and the best known header the block is. Everywhere else the stock answer stands.
/// </summary>
/// <remarks>
/// <para>
/// A cold search of the stock finder checks 128 headers down from the head and from the best known header, each
/// including its start; once it has found state it can search back to that height. A store installed from a peer's
/// copy (<see cref="ArkivStateSyncRunner"/>) can be further below the best known header by the time the install ends,
/// as the node's headers keep moving while the copy downloads: the stock finder then reports no state, the node stays
/// in state sync, and every start fetches the same copy again. Sync mode selection, the block downloader and the
/// state-sync runner ask this finder, so the node goes on from the installed block whatever the distance.
/// </para>
/// <para>
/// Which store is open is checked as it opens and as an install publishes, not here: while an install swaps the
/// stores, or after a start on a store other than the installed copy, the stock answer stands, and a swap rolled back
/// restores the installed one. Once the node executes blocks on the store, the stock finder reaches them from the head.
/// The stock answer, when it is the installed block or past it, is returned without any further lookup.
/// </para>
/// </remarks>
public sealed class ArkivFullStateFinder(IFullStateFinder inner, ArkivChain chain, IBlockTree blockTree, IStateReader stateReader) : IFullStateFinder
{
    public ulong FindBestFullState()
    {
        ulong found = inner.FindBestFullState();
        if (chain.InstalledPeerStore is not { } installed || installed.Number <= found) return found;
        if (chain.Head != installed || !chain.IsCanonical(installed.Number, installed.Hash)) return found;
        BlockHeader? header = blockTree.FindHeader(installed.Hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, installed.Number);
        if (header is null || !stateReader.HasStateForBlock(header)) return found;
        // The store can have been swapped while this looked: the block stands only if its store is still the open one.
        return chain.InstalledPeerStore is { } still && still.Number == installed.Number && still.Hash == installed.Hash ? installed.Number : found;
    }
}
