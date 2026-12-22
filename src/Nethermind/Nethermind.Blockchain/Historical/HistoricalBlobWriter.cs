// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Compression;
using K4os.Compression.LZ4.Streams;
using Nethermind.Core.Crypto;
using Snappier;

namespace Nethermind.Blockchain.Historical;

/// <inheritdoc/>
internal sealed class HistoricalBlobWriter : IHistoricalBlobWriter
{
    private readonly HistoricalEraFile _file;
    private readonly int _slot;
    private readonly HistoricalBlobCodec _codec;
    private readonly long _offset;
    private readonly FileStream _output;
    private readonly Stream? _compressor;
    private uint _payloadLength;
    private bool _finished;
    private bool _disposed;

    /// <remarks>The caller holds the lock of <paramref name="file"/>, which <see cref="Dispose"/> releases.</remarks>
    public HistoricalBlobWriter(HistoricalEraFile file, int slot, HistoricalBlobCodec codec)
    {
        _file = file;
        _slot = slot;
        _codec = codec;
        _output = file.StartBlob(out _offset);
        _compressor = codec switch
        {
            HistoricalBlobCodec.Snappy => new SnappyStream(_output, CompressionMode.Compress, leaveOpen: true),
            HistoricalBlobCodec.Lz4 => LZ4Stream.Encode(_output, leaveOpen: true),
            _ => null,
        };
    }

    public void Write(ReadOnlySpan<byte> payload)
    {
        ObjectDisposedException.ThrowIf(_disposed || _finished, this);
        _payloadLength = checked(_payloadLength + (uint)payload.Length);
        if (_compressor is null) _output.Write(payload);
        else _compressor.Write(payload);
    }

    public void Commit(in ValueHash256 blockHash)
    {
        ObjectDisposedException.ThrowIf(_disposed || _finished, this);
        _finished = true;
        _compressor?.Dispose();
        _file.CommitBlob(_slot, _offset, _output.Position, _codec, _payloadLength, blockHash);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (!_finished) _compressor?.Dispose();
        }
        finally
        {
            _file.Lock.Exit();
        }
    }
}
