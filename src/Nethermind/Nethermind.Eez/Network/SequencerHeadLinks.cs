// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Network;

/// <summary>Where a sequencer sends each head it signs: the EEZ overlay, or the composers it serves.</summary>
public interface ISequencerHeadSink
{
    /// <param name="message">The signed head as <see cref="SequencerHeadCodec"/> encodes it.</param>
    void Publish(byte[] message);
}

/// <summary>Where a node that follows the sequencer gets its signed heads.</summary>
public interface ISequencerHeadFeed
{
    /// <summary>Waits <paramref name="delay"/>, or less once a head, or other work for the driver, arrives.</summary>
    Task WaitForHead(TimeSpan delay, CancellationToken token);
}

/// <summary>Reads the blocks under a signed head that the node does not hold yet.</summary>
public interface ISequencerAncestry
{
    /// <returns>The header with <paramref name="hash"/>, or <see langword="null"/> when no source serves it.</returns>
    Task<BlockHeader?> Header(Hash256 hash, CancellationToken token);

    /// <returns>The block of <paramref name="header"/>, its body checked against it, or <see langword="null"/> when no source serves it.</returns>
    Task<Block?> Block(BlockHeader header, CancellationToken token);
}
