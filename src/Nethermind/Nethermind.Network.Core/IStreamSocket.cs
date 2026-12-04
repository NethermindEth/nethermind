// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Network;

/// <summary>
/// A TCP socket's byte stream.
/// </summary>
/// <remarks>
/// Disposing the socket closes both directions: the peer sees the end of the stream, and pending and later operations
/// on this end fail.
/// </remarks>
public interface IStreamSocket : IDisposable
{
    /// <summary>
    /// The endpoint of the peer, or <c>null</c> before the socket is connected.
    /// </summary>
    IPEndPoint? RemoteEndpoint { get; }

    ValueTask ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken);

    /// <summary>
    /// Receives into <paramref name="buffer"/>; an empty buffer waits for data without taking any.
    /// </summary>
    /// <returns>The number of bytes received, or zero at the end of the stream for a non-empty buffer.</returns>
    ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);

    /// <summary>
    /// Sends some or all of <paramref name="buffer"/>.
    /// </summary>
    /// <returns>The number of bytes sent, which may be fewer than requested.</returns>
    ValueTask<int> SendAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken);
}
