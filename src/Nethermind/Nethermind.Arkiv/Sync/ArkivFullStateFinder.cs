// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.State;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Arkiv.Sync;

/// <summary>
/// Nethermind's full-state finder, which also reports the block of a peer's store copy this node installed
/// (<see cref="ArkivChain.InstalledPeerStore"/>) while the open native store is that copy at that block, the block is on
/// the chain this node follows (<see cref="ArkivChain.IsCanonical"/>), and the local account trie whose root was written
/// for the install is there, however far below the head and the best known header the block is. Everywhere else the
/// stock answer stands.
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
/// Which store is open, and at which block, is checked by the chain as the store opens and as an install publishes, not
/// here: while an install swaps the stores, after a start on a store other than the installed copy, and from the moment
/// a block is adopted on the store, the stock answer stands; a swap rolled back restores the installed one. The trie is
/// looked up by the root written for the install, not by a root staged for the block since, which block processing
/// reads first. The stock answer, when it is the installed block or past it, is returned without any further lookup;
/// the installed block's answer allocates nothing once its lookup header is made.
/// </para>
/// </remarks>
public sealed class ArkivFullStateFinder(IFullStateFinder inner, ArkivChain chain, IBlockTree blockTree, IStateReader stateReader) : IFullStateFinder
{
    // The header the installed trie is looked up by, for the install it was made for.
    private InstalledTrie? _lookup;

    private sealed record InstalledTrie(Hash256 Hash, Hash256 TrieRoot, BlockHeader Header);

    public ulong FindBestFullState()
    {
        ulong found = inner.FindBestFullState();
        if (chain.InstalledPeerStore is not { } installed || installed.Number <= found) return found;
        if (!chain.IsCanonical(installed.Number, installed.Hash)) return found;
        if (Lookup(installed) is not { } header || !stateReader.HasStateForBlock(header)) return found;
        // The store can have been swapped, or a block adopted on it, while this looked: the block stands only if the
        // installed store is still the open one at that block.
        return chain.InstalledPeerStore == installed ? installed.Number : found;
    }

    /// <summary>
    /// The installed block's header with the trie root written for the install as its state root, and no hash: a state
    /// reader that maps a block's hash to a local trie root (the staged mapping first) passes it on unchanged.
    /// </summary>
    private BlockHeader? Lookup((ulong Number, Hash256 Hash, Hash256 TrieRoot) installed)
    {
        if (_lookup is { } made && made.Hash == installed.Hash && made.TrieRoot == installed.TrieRoot) return made.Header;
        if (blockTree.FindHeader(installed.Hash, BlockTreeLookupOptions.TotalDifficultyNotNeeded, installed.Number) is not { } found) return null;
        BlockHeader header = found.Clone();
        header.StateRoot = installed.TrieRoot;
        header.Hash = null;
        _lookup = new InstalledTrie(installed.Hash, installed.TrieRoot, header);
        return header;
    }
}
