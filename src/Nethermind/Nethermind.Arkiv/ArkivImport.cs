// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Arkiv;

/// <summary>One import of a block (<see cref="ArkivChain.BeginImport"/>): executed at once, adopted and published only by <see cref="Accept"/>.</summary>
/// <remarks>
/// Disposed without <see cref="Accept"/>, it refuses the block and drops the root mapping staged through it; the hold it
/// leaves can serve a later import of the same block, but nothing adopts it unaccepted. Not thread-safe.
/// </remarks>
public sealed class ArkivImport : IDisposable
{
    private readonly ArkivChain _chain;
    private readonly bool _held;
    private (Hash256 BlockHash, Hash256 TrieRoot)? _stagedRoot;
    private bool _adopted;
    private bool _disposed;

    internal ArkivImport(ArkivChain chain, Block block, ArkivBlockResult result, bool held)
    {
        _chain = chain;
        _held = held;
        Block = block;
        Result = result;
    }

    public Block Block { get; }

    public ArkivBlockResult Result { get; }

    /// <summary>Stages the block's local account trie root under <paramref name="blockHash"/>: <see cref="Accept"/> persists it, <see cref="Dispose"/> drops it.</summary>
    public void MapRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _chain.StageRoot(blockHash, trieRoot);
        _stagedRoot = (blockHash, trieRoot);
    }

    /// <summary>Adopts the block (<see cref="IArkivConfig.HoldHeadBlock"/> says when it is committed) and persists the root mapping staged here.</summary>
    /// <remarks>
    /// When the mapping cannot be written the block stays adopted, and another call writes it. When the adoption fails the
    /// block needs recovery, not a retry: if only its record could not be written, a child can still adopt it.
    /// </remarks>
    public void Accept()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_held && !_adopted) _chain.AcceptImport(Block);
        _adopted = true;
        // This import's own root: another run of the block that ended first has dropped the staged one.
        if (_stagedRoot is { } root) _chain.MapRoot(root.BlockHash, root.TrieRoot);
        _stagedRoot = null;
    }

    /// <summary>Drops the root mapping if it is not written yet; a block already adopted stays so.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_stagedRoot is { } root) _chain.DiscardRoot(root.BlockHash);
    }
}
