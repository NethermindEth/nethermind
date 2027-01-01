// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nethermind.Network.Rlpx.Sockets;

/// <summary>An <see cref="IStreamListener"/> over a TCP socket.</summary>
internal sealed class TcpStreamListener(Socket socket) : IStreamListener
{
    public IPEndPoint? LocalEndpoint => socket.LocalEndPoint as IPEndPoint;

    public void Listen(IPEndPoint localEndpoint, int backlog)
    {
        socket.Bind(localEndpoint);
        socket.Listen(backlog);
    }

    public async ValueTask<IStreamSocket> AcceptAsync(CancellationToken cancellationToken)
        => new TcpStreamSocket(await socket.AcceptAsync(cancellationToken));

    public void Dispose() => socket.Dispose();
}
