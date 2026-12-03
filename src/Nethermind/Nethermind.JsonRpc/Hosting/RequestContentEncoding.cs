// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Compression;
using Microsoft.Extensions.Primitives;

namespace Nethermind.JsonRpc.Hosting;

/// <summary>The <c>Content-Encoding</c> of an HTTP JSON-RPC request body.</summary>
public enum RequestContentEncoding
{
    Identity,
    Gzip,
    Deflate,
    Brotli,
    Unsupported
}

public static class RequestContentEncodings
{
    /// <summary>
    /// Reads the <c>Content-Encoding</c> header. One coding is supported; a list of codings, such as
    /// <c>gzip, br</c>, is <see cref="RequestContentEncoding.Unsupported"/>.
    /// </summary>
    public static RequestContentEncoding Parse(StringValues contentEncoding)
    {
        if (StringValues.IsNullOrEmpty(contentEncoding))
        {
            return RequestContentEncoding.Identity;
        }

        if (contentEncoding.Count != 1)
        {
            return RequestContentEncoding.Unsupported;
        }

        ReadOnlySpan<char> coding = contentEncoding[0].AsSpan().Trim();
        if (coding.IsEmpty || coding.Equals("identity", StringComparison.OrdinalIgnoreCase)) return RequestContentEncoding.Identity;
        if (coding.Equals("gzip", StringComparison.OrdinalIgnoreCase) || coding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase)) return RequestContentEncoding.Gzip;
        if (coding.Equals("deflate", StringComparison.OrdinalIgnoreCase)) return RequestContentEncoding.Deflate;
        if (coding.Equals("br", StringComparison.OrdinalIgnoreCase)) return RequestContentEncoding.Brotli;
        return RequestContentEncoding.Unsupported;
    }

    /// <summary>Creates a stream that decompresses <paramref name="body"/>, leaving it open.</summary>
    public static Stream CreateDecoder(RequestContentEncoding encoding, Stream body) => encoding switch
    {
        RequestContentEncoding.Gzip => new GZipStream(body, CompressionMode.Decompress, leaveOpen: true),
        // HTTP "deflate" is the zlib format (RFC 9110 section 8.4.1.2).
        RequestContentEncoding.Deflate => new ZLibStream(body, CompressionMode.Decompress, leaveOpen: true),
        RequestContentEncoding.Brotli => new BrotliStream(body, CompressionMode.Decompress, leaveOpen: true),
        _ => throw new ArgumentOutOfRangeException(nameof(encoding), encoding, "Not a compressed encoding.")
    };
}
