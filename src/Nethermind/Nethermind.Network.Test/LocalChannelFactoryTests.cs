// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Test.Modules;
using Nethermind.Network.Config;
using Nethermind.Network.Rlpx.Sockets;
using NUnit.Framework;

namespace Nethermind.Network.Test;

[Parallelizable(ParallelScope.All)]
public class LocalChannelFactoryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly IPEndPoint ListenerEndpoint = new(IPAddress.Parse("192.0.2.1"), 1);
    private static readonly IPEndPoint DialerEndpoint = new(IPAddress.Parse("192.0.2.2"), 2);

    [Test]
    public async Task Connects_a_dial_to_the_listener_on_its_port()
    {
        await using Connection connection = await Connection.OpenAsync();

        await connection.Dialer.SendAsync(new byte[] { 1, 2 }, CancellationToken.None);
        await connection.Accepted.SendAsync(new byte[] { 3 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(connection.Dialer.RemoteEndpoint, Is.EqualTo(ListenerEndpoint));
            Assert.That(connection.Accepted.RemoteEndpoint, Is.EqualTo(DialerEndpoint), "the dialer's configured endpoint");
            Assert.That(await ReceiveAsync(connection.Accepted, 2), Is.EqualTo(new byte[] { 1, 2 }));
            Assert.That(await ReceiveAsync(connection.Dialer, 1), Is.EqualTo(new byte[] { 3 }));
        }
    }

    [Test]
    public void Refuses_a_dial_to_a_port_without_a_listener([Values] bool listenerDisposed)
    {
        (LocalChannelFactory listenerFactory, LocalChannelFactory dialerFactory) = CreateFactories();
        if (listenerDisposed)
        {
            Listen(listenerFactory).Dispose();
        }

        using IStreamSocket dialer = dialerFactory.CreateStreamSocket();

        Assert.That(async () => await dialer.ConnectAsync(ListenerEndpoint, CancellationToken.None),
            Throws.InstanceOf<SocketException>().With.Property(nameof(SocketException.SocketErrorCode)).EqualTo(SocketError.ConnectionRefused));
    }

    [Test]
    public void Refuses_a_second_listener_on_the_port()
    {
        (LocalChannelFactory listenerFactory, _) = CreateFactories();
        using IStreamListener listener = Listen(listenerFactory);
        using IStreamListener second = listenerFactory.CreateStreamListener();

        Assert.That(() => second.Listen(ListenerEndpoint, 1),
            Throws.InstanceOf<SocketException>().With.Property(nameof(SocketException.SocketErrorCode)).EqualTo(SocketError.AddressAlreadyInUse));
    }

    [Test]
    public async Task Waits_for_data_on_a_zero_byte_receive_without_taking_it()
    {
        await using Connection connection = await Connection.OpenAsync();
        ValueTask<int> wait = connection.Accepted.ReceiveAsync(Memory<byte>.Empty, CancellationToken.None);
        Assert.That(wait.IsCompleted, Is.False);

        await connection.Dialer.SendAsync(new byte[] { 1, 2, 3 }, CancellationToken.None);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await wait.AsTask().WaitAsync(Timeout), Is.Zero);
            Assert.That(await ReceiveAsync(connection.Accepted, 3), Is.EqualTo(new byte[] { 1, 2, 3 }));
        }
    }

    [Test]
    public async Task Receives_what_the_peer_sent_before_closing_and_then_the_end_of_the_stream()
    {
        await using Connection connection = await Connection.OpenAsync();
        await connection.Dialer.SendAsync(new byte[] { 1, 2 }, CancellationToken.None);
        connection.Dialer.Dispose();
        byte[] buffer = new byte[4];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await connection.Accepted.ReceiveAsync(buffer, CancellationToken.None), Is.EqualTo(2));
            Assert.That(await connection.Accepted.ReceiveAsync(buffer, CancellationToken.None), Is.Zero);
            Assert.That(async () => await connection.Accepted.SendAsync(new byte[] { 1 }, CancellationToken.None),
                Throws.InstanceOf<SocketException>().With.Property(nameof(SocketException.SocketErrorCode)).EqualTo(SocketError.ConnectionReset));
        }
    }

    [Test]
    public async Task Fails_a_pending_receive_when_closed([Values] bool zeroByte)
    {
        await using Connection connection = await Connection.OpenAsync();
        ValueTask<int> receive = connection.Accepted.ReceiveAsync(zeroByte ? Memory<byte>.Empty : new byte[4], CancellationToken.None);

        connection.Accepted.Dispose();

        Assert.That(async () => await receive.AsTask().WaitAsync(Timeout), Throws.InstanceOf<ObjectDisposedException>());
    }

    [Test]
    public async Task Fails_a_receive_when_closed_or_canceled_with_bytes_left_unread([Values] bool canceled)
    {
        await using Connection connection = await Connection.OpenAsync();
        await connection.Dialer.SendAsync(new byte[] { 1, 2 }, CancellationToken.None);
        Assert.That(await ReceiveAsync(connection.Accepted, 1), Is.EqualTo(new byte[] { 1 }));

        if (!canceled) connection.Accepted.Dispose();

        Assert.That(async () => await connection.Accepted.ReceiveAsync(new byte[4], new CancellationToken(canceled)),
            canceled ? Throws.InstanceOf<OperationCanceledException>() : Throws.InstanceOf<ObjectDisposedException>());
    }

    [Test]
    public async Task Fails_a_pending_accept_when_the_listener_is_disposed([Values] bool tcp)
    {
        IStreamListener listener;
        if (tcp)
        {
            listener = new TcpStreamListener(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
            listener.Listen(new IPEndPoint(IPAddress.Loopback, 0), 1);
        }
        else
        {
            listener = Listen(CreateFactories().Listener);
        }

        ValueTask<IStreamSocket> accept = listener.AcceptAsync(CancellationToken.None);

        listener.Dispose();

        Exception? exception = await Assert.CatchAsync(async () => await accept.AsTask().WaitAsync(Timeout));
        Assert.That(exception, Is.InstanceOf<ObjectDisposedException>().Or.InstanceOf<OperationCanceledException>()
            .Or.Matches<Exception>(e => e is SocketException { SocketErrorCode: SocketError.OperationAborted }));
    }

    private static (LocalChannelFactory Listener, LocalChannelFactory Dialer) CreateFactories()
    {
        string networkGroup = TestContext.CurrentContext.Test.ID;
        return (CreateFactory(networkGroup, ListenerEndpoint), CreateFactory(networkGroup, DialerEndpoint));

        static LocalChannelFactory CreateFactory(string networkGroup, IPEndPoint endpoint)
            => new(networkGroup, new NetworkConfig { LocalIp = endpoint.Address.ToString(), P2PPort = endpoint.Port });
    }

    private static IStreamListener Listen(LocalChannelFactory factory)
    {
        IStreamListener listener = factory.CreateStreamListener();
        listener.Listen(ListenerEndpoint, 1);
        return listener;
    }

    private static async Task<byte[]> ReceiveAsync(IStreamSocket socket, int length)
    {
        using CancellationTokenSource timeout = new(Timeout);
        byte[] data = new byte[length];
        for (int received = 0; received < length;)
        {
            int read = await socket.ReceiveAsync(data.AsMemory(received), timeout.Token);
            if (read == 0)
            {
                throw new InvalidOperationException($"The stream ended after {received} of {length} bytes.");
            }

            received += read;
        }

        return data;
    }

    private sealed class Connection(IStreamListener listener, IStreamSocket dialer, IStreamSocket accepted) : IAsyncDisposable
    {
        public IStreamSocket Dialer { get; } = dialer;
        public IStreamSocket Accepted { get; } = accepted;

        public static async Task<Connection> OpenAsync()
        {
            (LocalChannelFactory listenerFactory, LocalChannelFactory dialerFactory) = CreateFactories();
            IStreamListener listener = Listen(listenerFactory);
            IStreamSocket dialer = dialerFactory.CreateStreamSocket();
            await dialer.ConnectAsync(ListenerEndpoint, CancellationToken.None);
            using CancellationTokenSource timeout = new(Timeout);
            return new Connection(listener, dialer, await listener.AcceptAsync(timeout.Token));
        }

        public ValueTask DisposeAsync()
        {
            Dialer.Dispose();
            Accepted.Dispose();
            listener.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
