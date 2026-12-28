// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Nethermind.Logging;

namespace Nethermind.Network.Discovery.Discv5;

/// <summary>
/// Queues inbound discv5 datagrams for the protocol workers and sends outbound datagrams through the discovery socket.
/// </summary>
/// <remarks>
/// The discovery socket is shared with discv4 and bound only when discovery starts, so it is attached late
/// through <see cref="BindSocket"/>.
/// </remarks>
public sealed class DiscoveryV5Transport(ILogManager logManager)
{
    internal const int WorkerCount = 4;
    private const int MaxMessagesBuffered = 1024;

    private readonly ILogger _logger = logManager.GetClassLogger<DiscoveryV5Transport>();
    private readonly Channel<PooledUdpReceiveResult>[] _inboundQueues = CreateQueues();
    private int _buffered;

    private static Channel<PooledUdpReceiveResult>[] CreateQueues()
    {
        Channel<PooledUdpReceiveResult>[] queues = new Channel<PooledUdpReceiveResult>[WorkerCount];
        for (int i = 0; i < queues.Length; i++)
        {
            queues[i] = Channel.CreateUnbounded<PooledUdpReceiveResult>();
        }
        return queues;
    }

    // A follow-up packet must not replace the challenge while its handshake is being verified.
    internal static int GetWorker(IPEndPoint endpoint) => (int)((uint)endpoint.GetHashCode() % WorkerCount);

    private IDatagramSocket? _socket;
    private int _activeReaders;
    internal FixedWindowLimiter ChallengeLimiter { private get; init; } = new(256, TimeSpan.FromMilliseconds(100));
    internal FixedWindowLimiter HandshakeLimiter { private get; init; } = new(256, TimeSpan.FromMilliseconds(100));
    internal AddressBurstLimiter SourceLimiter { private get; init; } = new(32, 8192, TimeSpan.FromMilliseconds(100));

    internal void BindSocket(IDatagramSocket socket) => _socket = socket;

    /// <summary>
    /// Queues a received datagram, taking ownership of its buffer; the datagram is dropped when the queue is full or closed.
    /// </summary>
    internal void Receive(PooledUdpReceiveResult result)
    {
        if (!SourceLimiter.TryAccept(result.RemoteEndPoint.Address))
        {
            result.Dispose();
            Interlocked.Increment(ref Metrics.DiscoveryV5MessagesDropped);
            return;
        }

        int size = result.Buffer.Length;
        // Keep one shared limit so a burst from one endpoint cannot increase total buffering.
        if (Interlocked.Increment(ref _buffered) <= MaxMessagesBuffered &&
            _inboundQueues[GetWorker(result.RemoteEndPoint)].Writer.TryWrite(result))
        {
            if (_logger.IsTrace) _logger.Trace($"Queued discv5 UDP packet from {result.RemoteEndPoint:hide}, bytes: {size}.");
            return;
        }

        Interlocked.Decrement(ref _buffered);
        result.Dispose();
        Interlocked.Increment(ref Metrics.DiscoveryV5MessagesDropped);
        if (_logger.IsTrace) _logger.Trace("Skipping discovery v5 message as inbound buffer is full or closed");
    }

    internal bool TryAcceptChallenge() => TryAccept(ChallengeLimiter);

    internal bool TryAcceptHandshake() => TryAccept(HandshakeLimiter);

    private static bool TryAccept(FixedWindowLimiter limiter)
    {
        if (limiter.TryAcquire()) return true;
        Interlocked.Increment(ref Metrics.DiscoveryV5MessagesDropped);
        return false;
    }

    public async Task SendAsync(byte[] data, IPEndPoint destination, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        IDatagramSocket socket = _socket ?? throw new InvalidOperationException("Discovery channel is not initialized.");

        try
        {
            if (_logger.IsTrace) _logger.Trace($"Sending discv5 UDP packet to {destination:hide}, bytes: {data.Length}.");
            await socket.SendToAsync(data, destination, token);
            Interlocked.Add(ref Metrics.DiscoveryBytesSent, data.Length);
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            if (_logger.IsTrace) TraceAddressNotAvailable(destination, exception);
            throw;
        }
        catch (SocketException exception)
        {
            _logger.DebugError($"Error sending data: {exception.SocketErrorCode}", SensitiveLogMasking.Enabled ? null : exception);
            throw;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void TraceAddressNotAvailable(IPEndPoint failedDestination, SocketException exception) =>
            _logger.TraceError($"Failed to send discv5 UDP packet to {failedDestination:hide}", SensitiveLogMasking.Enabled ? null : exception);
    }

    internal async IAsyncEnumerable<PooledUdpReceiveResult> ReadMessagesAsync(int worker, [EnumeratorCancellation] CancellationToken token = default)
    {
        Interlocked.Increment(ref _activeReaders);
        try
        {
            // Start every worker even if the first queue is already busy.
            await Task.Yield();
            await foreach (PooledUdpReceiveResult result in _inboundQueues[worker].Reader.ReadAllAsync(token))
            {
                Interlocked.Decrement(ref _buffered);
                yield return result;
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _activeReaders) == 0)
            {
                ReleaseQueuedPackets();
            }
        }
    }

    public void Close()
    {
        foreach (Channel<PooledUdpReceiveResult> queue in _inboundQueues) queue.Writer.TryComplete();
        if (Volatile.Read(ref _activeReaders) == 0)
        {
            ReleaseQueuedPackets();
        }
    }

    private void ReleaseQueuedPackets()
    {
        foreach (Channel<PooledUdpReceiveResult> queue in _inboundQueues)
        {
            while (queue.Reader.TryRead(out PooledUdpReceiveResult? result))
            {
                Interlocked.Decrement(ref _buffered);
                result.Dispose();
            }
        }
    }
}
