// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;

namespace Nethermind.Consensus.Producers;

/// <summary>A private copy of the bytes hashed by the producer's block access list encoder.</summary>
internal sealed class PayloadBlockAccessList(byte[] encoded, Hash256 hash, int itemCount)
{
    private static readonly object Preparing = new();

    private readonly byte[] _encoded = (byte[])encoded.Clone();
    internal ValueHash256 Hash { get; } = hash.ValueHash256;
    internal int ItemCount { get; } = itemCount;
    internal ReadOnlySpan<byte> Encoded => _encoded;

    // null: not prepared, Preparing: decode queued, a decoded list: ready, this: taken by an import.
    private object? _decoded;

    /// <summary>Claims the only background decode of this list.</summary>
    /// <returns><c>false</c> if a decode was already claimed or an import already took its turn.</returns>
    internal bool TryClaimPreparation() => Interlocked.CompareExchange(ref _decoded, Preparing, null) is null;

    internal bool IsDecoded => Volatile.Read(ref _decoded) is ReadOnlyBlockAccessList;

    /// <remarks>A decode that finishes after an import took its turn is dropped, so nothing keeps it alive.</remarks>
    internal void Publish(ReadOnlyBlockAccessList decoded) => Interlocked.CompareExchange(ref _decoded, decoded, Preparing);

    // The decoded list exposes arrays. Only one request may take ownership.
    internal ReadOnlyBlockAccessList? TakeDecoded() => Interlocked.Exchange(ref _decoded, this) as ReadOnlyBlockAccessList;
}
