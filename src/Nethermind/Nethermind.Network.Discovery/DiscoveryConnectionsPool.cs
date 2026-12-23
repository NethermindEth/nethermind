// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using Nethermind.Logging;
using Nethermind.Network.Discovery.Discv5;

namespace Nethermind.Network.Discovery;

/// <summary>
/// Manages UDP sockets (<see cref="IDatagramSocket"/>) allocated for all Discovery protocol versions.
/// </summary>
/// <remarks> Not thread-safe </remarks>
public sealed class DiscoveryConnectionsPool(
    ILogger logger,
    IDiscoveryConfig discoveryConfig,
    NetworkListenerState listenerState)
{
    // https://github.com/ethereum/devp2p/blob/master/discv4.md#wire-protocol
    // https://github.com/ethereum/devp2p/blob/master/discv5/discv5-wire.md#udp-communication
    internal const int MaxPacketSize = 1280;

    // Must exceed MaxPacketSize so that oversized datagrams are detected instead of being truncated to a valid size.
    private const int ReceiveBufferSize = 2048 * 2;

    // Bounds the sender cache's memory when senders do not repeat, such as under spoofed traffic.
    private const int MaxCachedSenders = 4096;

    private readonly ILogger _logger = logger;
    private readonly IDiscoveryConfig _discoveryConfig = discoveryConfig;
    private readonly NetworkListenerState _listenerState = listenerState;
    private readonly Dictionary<int, Listener> _byPort = [];

    /// <summary>
    /// Binds a socket to <paramref name="port"/>, falling back to the listener's fallback address, and starts
    /// passing every valid received datagram to <paramref name="onReceive"/>.
    /// </summary>
    /// <param name="socketFactory">Creates an unbound socket suitable for the given local address.</param>
    /// <param name="port">The local port to bind.</param>
    /// <param name="onReceive">Takes ownership of each received datagram; called on the receive loop.</param>
    internal IDatagramSocket Bind(
        Func<IPAddress, IDatagramSocket> socketFactory,
        int port,
        Action<PooledUdpReceiveResult> onReceive)
    {
        if (_byPort.TryGetValue(port, out Listener? existing)) return existing.Socket;

        IDatagramSocket socket = BindWithFallback(socketFactory, port);
        Task receiveTask = Task.Run(() => ReceiveAsync(socket, onReceive));
        if (socket.LocalEndpoint is { } endpoint)
        {
            // A completed receive task can be observed before its continuations run, so stopping waits for the listener
            // state to be cleared instead.
            receiveTask = _listenerState.TrackDiscoveryAddress(endpoint.Address, receiveTask);
        }

        _byPort.Add(port, new Listener(socket, receiveTask));
        return socket;
    }

    /// <summary>
    /// Binds a socket to <paramref name="port"/> and attaches <paramref name="transport"/> to it, so the transport
    /// receives every valid datagram and sends through the bound socket.
    /// </summary>
    /// <param name="socketFactory">Creates an unbound UDP socket suitable for the given local address.</param>
    /// <param name="port">The local port to bind.</param>
    /// <param name="transport">The discv5 transport to attach.</param>
    public void Bind(Func<IPAddress, Socket> socketFactory, int port, DiscoveryV5Transport transport) =>
        transport.BindSocket(Bind(address => new UdpDatagramSocket(socketFactory(address)), port, transport.Receive));

    private IDatagramSocket BindWithFallback(Func<IPAddress, IDatagramSocket> socketFactory, int port)
    {
        IPAddress preferredAddress = _listenerState.PreferredAddress;
        IPAddress fallbackAddress = _listenerState.FallbackAddress;
        try
        {
            try
            {
                return Bind(socketFactory, preferredAddress, port);
            }
            catch (Exception e) when (!preferredAddress.Equals(fallbackAddress))
            {
                if (_logger.IsWarn) _logger.Warn($"Failed to bind discovery UDP channel on {preferredAddress:hide}:{port}. Retrying on {fallbackAddress:hide}:{port}. {e:hide}");
                return Bind(socketFactory, fallbackAddress, port);
            }
        }
        catch (Exception e)
        {
            _logger.Error($"Error when establishing discovery connection on port {port}", e);
            throw;
        }
    }

    private static IDatagramSocket Bind(Func<IPAddress, IDatagramSocket> socketFactory, IPAddress address, int port)
    {
        IDatagramSocket socket = socketFactory(address);
        bool transferred = false;
        try
        {
            IDatagramSocket bound = NetworkHelper.HandlePortTakenError(() =>
            {
                socket.Bind(new IPEndPoint(address, port));
                return socket;
            }, port);
            transferred = true;
            return bound;
        }
        finally
        {
            if (!transferred) socket.Dispose();
        }
    }

    private async Task ReceiveAsync(IDatagramSocket socket, Action<PooledUdpReceiveResult> onReceive)
    {
        byte[] buffer = new byte[ReceiveBufferSize];
        SocketAddress senderAddress = new(socket.LocalEndpoint!.AddressFamily);
        SenderEndpointCache senders = new(MaxCachedSenders);
        try
        {
            while (true)
            {
                int receivedBytes;
                try
                {
                    receivedBytes = await socket.ReceiveFromAsync(buffer, senderAddress);
                }
                // Windows reports ICMP errors caused by earlier sends on the next receive, and fails receives of datagrams
                // larger than the buffer; neither affects later datagrams.
                catch (SocketException e) when (e.SocketErrorCode is SocketError.ConnectionReset or SocketError.NetworkReset or SocketError.MessageSize)
                {
                    if (_logger.IsTrace) _logger.Trace($"Ignoring discovery receive error: {e.SocketErrorCode}");
                    continue;
                }

                Interlocked.Add(ref Metrics.DiscoveryBytesReceived, receivedBytes);
                if (receivedBytes is 0 or > MaxPacketSize)
                {
                    // Potential cases where this can happen:
                    // - Neighbors response containing 16+ nodes in a single packet
                    if (_logger.IsDebug) _logger.Debug($"Skipping discovery packet of invalid size: {receivedBytes}");
                    continue;
                }

                PooledUdpReceiveResult packet = PooledUdpReceiveResult.Copy(buffer.AsSpan(0, receivedBytes), senders.GetOrAdd(senderAddress));
                bool transferred = false;
                try
                {
                    onReceive(packet);
                    transferred = true;
                }
                catch (Exception e)
                {
                    if (_logger.IsError) _logger.Error("Exception when processing discovery messages", e);
                }
                finally
                {
                    if (!transferred) packet.Dispose();
                }
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException { SocketErrorCode: SocketError.OperationAborted })
        {
            if (_logger.IsTrace) _logger.Trace($"Discovery stopped receiving on a closed socket: {e.GetType().Name}");
        }
        catch (SocketException e)
        {
            if (_logger.IsWarn) _logger.Warn($"Discovery stopped receiving on {socket.LocalEndpoint:hide} after a socket error. {e:hide}");
        }
        catch (Exception e)
        {
            if (_logger.IsError) _logger.Error("Exception when receiving discovery messages", e);
        }
        finally
        {
            socket.Dispose();
        }
    }

    public async Task StopAsync()
    {
        foreach ((int port, Listener listener) in _byPort)
            await StopAsync(port, listener);
    }

    private async Task StopAsync(int port, Listener listener)
    {
        _logger.Info($"Stopping discovery udp channel on port {port}");
        listener.Socket.Dispose();

        try
        {
            await listener.Stopped.WaitAsync(TimeSpan.FromMilliseconds(_discoveryConfig.UdpChannelCloseTimeout));
        }
        catch (TimeoutException)
        {
            _logger.Error($"Could not close udp connection in {_discoveryConfig.UdpChannelCloseTimeout} milliseconds");
        }
    }

    private sealed record Listener(IDatagramSocket Socket, Task Stopped);
}
