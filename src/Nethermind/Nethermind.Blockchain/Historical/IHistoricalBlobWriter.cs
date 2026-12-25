// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <summary>Writes one blob to an era file, holding the lock of that file until it is disposed.</summary>
/// <remarks>Use and dispose it on the thread that created it. A blob that is not committed is dropped.</remarks>
public interface IHistoricalBlobWriter : IDisposable
{
    /// <summary>Appends to the payload of the blob.</summary>
    void Write(ReadOnlySpan<byte> payload);

    /// <summary>Makes the blob readable, replacing the one stored for the block number.</summary>
    void Commit(in ValueHash256 blockHash);
}
