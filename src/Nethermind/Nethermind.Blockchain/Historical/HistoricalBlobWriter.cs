// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Crypto;

namespace Nethermind.Blockchain.Historical;

/// <inheritdoc/>
/// <remarks>The caller holds the lock of the file, which <see cref="Dispose"/> releases.</remarks>
internal sealed class HistoricalBlobWriter(HistoricalEraFile file, int slot, HistoricalBlobCodec codec) : IHistoricalBlobWriter
{
    private readonly PooledBufferWriter _payload = new();
    private bool _finished;
    private bool _disposed;

    public void Write(ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(_disposed || _finished, this);
        _payload.Write(payload);
    }

    public void Commit(in ValueHash256 blockHash)
    {
        ObjectDisposedException.ThrowIf(_disposed || _finished, this);
        _finished = true;
        using PooledBufferWriter compressed = new();
        ReadOnlySpan<byte> payload = _payload.WrittenSpan;
        file.AppendBlob(slot, codec, HistoricalEraFile.Encode(codec, payload, compressed), (uint)payload.Length, blockHash);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _payload.Dispose();
        }
        finally
        {
            file.Lock.Exit();
        }
    }
}
