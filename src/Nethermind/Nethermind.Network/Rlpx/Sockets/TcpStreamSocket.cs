// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Network.Rlpx.Sockets;

/// <summary>An <see cref="IStreamSocket"/> over a TCP socket.</summary>
internal sealed class TcpStreamSocket(Socket socket) : IStreamSocket
{
    public Socket Socket { get; } = socket;

    public IPEndPoint? RemoteEndpoint => Socket.RemoteEndPoint as IPEndPoint;

    public ValueTask ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
        => Socket.ConnectAsync(remoteEndpoint, cancellationToken);

    public ValueTask<int> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        => Socket.ReceiveAsync(buffer, SocketFlags.None, cancellationToken);

    public ValueTask<int> SendAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken)
        => Socket.SendAsync(buffer, SocketFlags.None, cancellationToken);

    public void Dispose() => Socket.Dispose();
}
