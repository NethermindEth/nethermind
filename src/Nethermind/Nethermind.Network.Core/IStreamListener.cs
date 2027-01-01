// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Network;

/// <summary>
/// A TCP listener that accepts <see cref="IStreamSocket"/> connections.
/// </summary>
/// <remarks>
/// Disposing the listener stops it: pending and later accepts fail with an <see cref="ObjectDisposedException"/>, an
/// <see cref="OperationCanceledException"/>, or a <see cref="SocketException"/> with
/// <see cref="SocketError.OperationAborted"/>.
/// </remarks>
public interface IStreamListener : IDisposable
{
    /// <summary>
    /// The endpoint the listener is bound to, or <c>null</c> before <see cref="Listen"/>.
    /// </summary>
    IPEndPoint? LocalEndpoint { get; }

    /// <summary>
    /// Binds the listener to <paramref name="localEndpoint"/> and starts listening.
    /// </summary>
    /// <exception cref="SocketException">The endpoint can't be bound, e.g. because it is in use.</exception>
    void Listen(IPEndPoint localEndpoint, int backlog);

    ValueTask<IStreamSocket> AcceptAsync(CancellationToken cancellationToken);
}
