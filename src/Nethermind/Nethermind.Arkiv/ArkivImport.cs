// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Arkiv.Native;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Arkiv;

/// <summary>One import of a block (<see cref="ArkivChain.BeginImport"/>): executed at once, adopted and published only by <see cref="Accept"/>.</summary>
/// <remarks>
/// Disposed without <see cref="Accept"/>, it refuses the block and drops the root mappings staged through it; the hold it
/// leaves can serve a later import of the same block, but nothing adopts it unaccepted. Not thread-safe.
/// </remarks>
public sealed class ArkivImport : IDisposable
{
    private readonly ArkivChain _chain;
    private readonly bool _held;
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

    public Block Block { get; }

    public ArkivBlockResult Result { get; }

    /// <summary>Stages the local account trie root of block <paramref name="blockHash"/>: <see cref="Accept"/> persists it, <see cref="Dispose"/> drops it.</summary>
    public void MapRoot(Hash256 blockHash, Hash256 trieRoot)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _chain.StageRoot(blockHash, trieRoot);
        List<Hash256> staged = _stagedRoots ??= [];
        if (!staged.Contains(blockHash)) staged.Add(blockHash);
    }

    /// <summary>Adopts the block (<see cref="IArkivConfig.HoldHeadBlock"/> says when it is committed) and persists the root mappings staged here.</summary>
    /// <remarks>
    /// When a mapping cannot be written the block stays adopted, and another call writes what is left. When the adoption
    /// fails the block needs recovery, not a retry: if only its record could not be written, a child can still adopt it.
    /// </remarks>
    public void Accept()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_accepted) return;
        if (_held && !_adopted) _chain.AcceptImport(Block);
        _adopted = true;
        while (_stagedRoots is [Hash256 blockHash, ..] staged)
        {
            _chain.AcceptRoot(blockHash);
            staged.RemoveAt(0);
        }
        _accepted = true;
    }

    /// <summary>Drops the root mappings not written yet; a block already adopted stays so.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_stagedRoots is null) return;
        foreach (Hash256 blockHash in _stagedRoots) _chain.DiscardRoot(blockHash);
        _stagedRoots = null;
    }
}
