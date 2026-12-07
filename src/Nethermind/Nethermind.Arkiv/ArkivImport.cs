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
/// import. Disposed without <see cref="Accept"/>, the block is refused: nothing of it is adopted or published, the root
/// mappings staged through it are dropped, and its hold, never adoptable unaccepted, serves a later import of the same
/// block or goes with the next adoption at its height. One owner; not thread-safe.
/// </summary>
public sealed class ArkivImport : IDisposable
{
    private readonly ArkivChain _chain;
    private readonly bool _held;
    private List<Hash256>? _stagedRoots;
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
    /// Stages that block <paramref name="blockHash"/> has local account trie root <paramref name="trieRoot"/>: readable
    /// through <see cref="ArkivChain.TrieRootOf"/> at once, persisted by <see cref="Accept"/>, dropped if the block is
    /// refused.
    /// </summary>
    public void MapRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _chain.StageRoot(blockHash, trieRoot);
        (_stagedRoots ??= []).Add(blockHash);
    }

    /// <summary>
    /// Adopts the block (committed now, or held until a child adopts it, as <see cref="IArkivConfig.HoldHeadBlock"/>
    /// says), publishes its result and persists the root mappings staged through this import. A read-only run, a block
    /// the store has gone past and genesis adopt nothing. Once accepted, a second call does nothing; if the adoption
    /// fails, the import is not accepted and may be accepted again or refused.
    /// </summary>
    public void Accept()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_accepted) return;
        if (_held) _chain.AcceptImport(Block);
        _accepted = true;
        if (_stagedRoots is null) return;
        foreach (Hash256 blockHash in _stagedRoots) _chain.AcceptRoot(blockHash);
        _stagedRoots = null;
    }

    /// <summary>Refuses the block unless <see cref="Accept"/> succeeded.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_accepted || _stagedRoots is null) return;
        foreach (Hash256 blockHash in _stagedRoots) _chain.DiscardRoot(blockHash);
        _stagedRoots = null;
    }
}
