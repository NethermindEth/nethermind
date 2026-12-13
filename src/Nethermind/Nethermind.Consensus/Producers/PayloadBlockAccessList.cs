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
    private readonly byte[] _encoded = (byte[])encoded.Clone();
    internal ValueHash256 Hash { get; } = hash.ValueHash256;
    internal int ItemCount { get; } = itemCount;
    internal ReadOnlySpan<byte> Encoded => _encoded;

    private ReadOnlyBlockAccessList? _decoded;

    internal void Publish(ReadOnlyBlockAccessList decoded) => Volatile.Write(ref _decoded, decoded);

    // The decoded list exposes arrays. Only one request may take ownership.
    internal ReadOnlyBlockAccessList? TakeDecoded() => Interlocked.Exchange(ref _decoded, null);
}
