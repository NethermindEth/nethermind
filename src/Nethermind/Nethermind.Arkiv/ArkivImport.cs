// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Arkiv;

/// <summary>
/// One import of a block (<see cref="ArkivChain.BeginImport"/>): executed, and for a committing run held over the
/// store's head, but adopted and published only by <see cref="Accept"/>, once the block has passed the rest of its
/// import. Disposed with no call to <see cref="Accept"/>, the block is refused: nothing of it is adopted or published,
/// the root mappings staged through it are dropped, and its hold, never adoptable unaccepted, serves a later import of
/// the same block or goes with the next adoption at its height (a call to <see cref="Accept"/> that failed may have
/// left more behind: see there). The root mappings are the import's own: another import or build of the same block,
/// accepted or refused, neither persists nor drops them. One owner; not thread-safe.
/// </summary>
public sealed class ArkivImport : IDisposable
{
    private readonly ArkivChain _chain;
    private readonly bool _held;
    // The blocks whose root mappings are staged through this import and not persisted yet.
    private List<Hash256>? _stagedRoots;
    private bool _adopted;
    private bool _accepted;
    private bool _disposed;

    internal ArkivImport(ArkivChain chain, Block block, ArkivBlockResult result, bool held)
    {
        _chain = chain;
        _held = held;
        Block = block;
        Result = result;
    }

    /// <summary>The block being imported.</summary>
    public Block Block { get; }

    /// <summary>What Arkiv's executor reported for the block.</summary>
    public ArkivBlockResult Result { get; }

    /// <summary>
    /// Stages, as this import's own, that block <paramref name="blockHash"/> has local account trie root
    /// <paramref name="trieRoot"/>: persisted by <see cref="Accept"/>, dropped by <see cref="Dispose"/> if not written by
    /// then. Until then <see cref="ArkivChain.TrieRootOf"/> reads it while it is the block's mapping staged last and no
    /// persisted mapping of the block is cached. <see cref="Execution.ArkivBlockProcessor"/> maps nothing through a
    /// read-only run's import, so such a run leaves no mapping, staged or persisted.
    /// </summary>
    public void MapRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _chain.StageRoot(blockHash, trieRoot, this);
        List<Hash256> staged = _stagedRoots ??= [];
        if (!staged.Contains(blockHash)) staged.Add(blockHash);
    }

    /// <summary>
    /// Adopts the block (committed now, or held until a child adopts it, as <see cref="IArkivConfig.HoldHeadBlock"/>
    /// says), publishes its result and persists the root mappings staged through this import. A read-only run, a block
    /// the store has gone past and genesis adopt nothing. Once accepted, a second call does nothing. If a root mapping
    /// fails to be written, the block stays adopted and a repeated call writes the mappings not written yet. If the
    /// adoption fails, the call throws and the block needs recovery, not a retry: a hold the call had already marked
    /// accepted, before the durable record of its adoption failed, can still be adopted by a child built over it, and
    /// disposing this import then drops its staged mappings unwritten.
    /// </summary>
    public void Accept()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_accepted) return;
        if (_held && !_adopted) _chain.AcceptImport(Block);
        _adopted = true;
        // A mapping leaves the list only once it is written.
        while (_stagedRoots is [Hash256 blockHash, ..] staged)
        {
            _chain.AcceptRoot(blockHash, this);
            staged.RemoveAt(0);
        }
        _accepted = true;
    }

    /// <summary>
    /// Drops the root mappings this import staged and has not written. With no call to <see cref="Accept"/>, the block is
    /// refused. After an <see cref="Accept"/> that failed, what it did stays: a block adopted before its mapping write
    /// failed stays adopted, without that mapping, and a hold marked accepted before its adoption failed stays
    /// adoptable (see <see cref="Accept"/>).
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_stagedRoots is null) return;
        foreach (Hash256 blockHash in _stagedRoots) _chain.DiscardRoot(blockHash, this);
        _stagedRoots = null;
    }
}
