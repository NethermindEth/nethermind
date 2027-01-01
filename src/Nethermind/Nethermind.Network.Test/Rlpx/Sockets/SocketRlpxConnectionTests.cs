// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Config;
using Nethermind.Consensus;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Exceptions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.Encoding;
using Nethermind.Core.Test.Modules;
using Nethermind.Logging;
using Nethermind.Network.Config;
using Nethermind.Network.Contract.P2P;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Analyzers;
using Nethermind.Network.P2P.EventArg;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.P2P.ProtocolHandlers;
using Nethermind.Network.P2P.Subprotocols.Eth.V62.Messages;
using Nethermind.Network.P2P.Subprotocols.Eth.V68;
using Nethermind.Network.P2P.Subprotocols.Eth.V69;
using Nethermind.Network.P2P.Subprotocols.Eth.V69.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Handshake;
using Nethermind.Network.Rlpx.Sockets;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Stats;
using Nethermind.Stats.Model;
using Nethermind.Synchronization;
using Nethermind.TxPool;
using NSubstitute;
using NUnit.Framework;
using Snappier;
using static Nethermind.Network.Rlpx.FrameEncoder;
using PeerPrivilege = Nethermind.Network.Test.P2P.RlpxErrorHandlerTests.PeerPrivilege;

namespace Nethermind.Network.Test.Rlpx.Sockets;

[Parallelizable(ParallelScope.All)]
public class SocketRlpxConnectionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task Receives_framed_chunked_and_snappy_packets_split_anywhere([Values(1, 7, 16, 23, int.MaxValue)] int maxReceiveLength)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(maxReceiveLength: maxReceiveLength);
        byte[] small = Content(100, 1);
        byte[] chunked = Content(3000, 2);
        byte[] compressed = Content(5000, 3);

        await test.Peer.SendAsync(test.Peer.Encode(0x10, small, EncodingMode.Framed));
        await test.Peer.SendAsync(test.Peer.Encode(0x11, chunked, EncodingMode.Framed));
        await test.WaitForEventsAsync(2);
        test.Connection.EnableSnappy();
        await test.Peer.SendAsync(test.Peer.Encode(0x12, compressed, EncodingMode.Snappy));
        await test.WaitForEventsAsync(3);

        Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (0x10, small), (0x11, chunked), (0x12, compressed) }));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Decompresses_a_packet_that_arrives_in_the_same_read_as_the_hello_enabling_snappy()
    {
        TaskCompletionSource queued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SocketRlpxConnection? connection = null;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: packet =>
        {
            if (packet.PacketType == P2PMessageCode.Hello)
            {
                // Waits until the next packet is queued behind it, then enables Snappy as P2PProtocolHandler does.
                queued.Task.Wait();
                connection!.EnableSnappy();
            }
        });
        connection = test.Connection;
        byte[] hello = Content(50, 1);
        byte[] compressed = Content(500, 2);
        byte[] frames = [.. test.Peer.Encode(P2PMessageCode.Hello, hello, EncodingMode.Framed), .. test.Peer.Encode(0x10, compressed, EncodingMode.Snappy)];
        long received = test.Socket.Received;

        await test.Peer.SendAsync(frames);
        Assert.That(() => test.Socket.Received, Is.EqualTo(received + frames.Length).After(5000, 10));
        Assert.That(() => test.Connection.QueuedReceiveBytes, Is.GreaterThan(SocketRlpxConnection.MinQueuedItemCharge).After(5000, 10), "the compressed packet is queued behind the hello");
        queued.SetResult();
        await test.WaitForEventsAsync(2);

        Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (P2PMessageCode.Hello, hello), (0x10, compressed) }));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Completes_the_handshake_before_init_and_decodes_bytes_that_follow_the_auth()
    {
        await using ConnectionUnderTest test = ConnectionUnderTest.Create();
        byte[] content = Content(50, 1);
        test.Start();

        // The AUTH and the first frame arrive in one read.
        await test.Peer.SendAsync([.. FakeHandshakeService.Message, .. test.Peer.Encode(0x10, content, EncodingMode.Framed)]);
        await test.WaitForEventsAsync(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.Handshake.Received, Is.EqualTo(new[] { FakeHandshakeService.Message }), "the size prefix reaches the handshake service");
            Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (0x10, content) }));
        }

        Received.InOrder(() =>
        {
            test.Session.Handshake(TestItem.PublicKeyB);
            test.Session.Init(5, test.Connection);
        });
        test.Session.Received(1).Handshake(Arg.Any<PublicKey>());
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Takes_a_handshake_message_up_to_the_size_limit(
        [Values(SocketRlpxConnection.MaxHandshakeLength, SocketRlpxConnection.MaxHandshakeLength + 1)] int length,
        [Values] HandshakeRole role)
    {
        await using ConnectionUnderTest test = ConnectionUnderTest.Create(role);
        bool accepted = length <= SocketRlpxConnection.MaxHandshakeLength;
        int bodyLength = length - sizeof(ushort);
        byte[] prefix = [(byte)(bodyLength >> 8), (byte)bodyLength];
        test.Start();

        if (accepted)
        {
            await test.Peer.SendAsync([.. prefix, .. new byte[bodyLength]]);
            await test.Initialized.Task.WaitAsync(Timeout);
        }
        else
        {
            await test.Peer.SendAsync(prefix);
            Task closed = test.Connection.Closed;
            Assert.That(await Task.WhenAny(closed, Task.Delay(1000)), Is.SameAs(closed), "rejected on the prefix, before the handshake timeout");
            test.Session.DidNotReceive().Handshake(Arg.Any<PublicKey>());
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Completes_the_handshake_while_the_ack_is_still_being_sent()
    {
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = ConnectionUnderTest.Create();
        test.Socket.SendGate = sending.Task;
        long sent = Interlocked.Read(ref Metrics.P2PBytesSent);
        test.Start();

        await test.Peer.SendAsync(FakeHandshakeService.Message);
        await test.Initialized.Task.WaitAsync(Timeout);
        Assert.That(Interlocked.Read(ref Metrics.P2PBytesSent), Is.GreaterThanOrEqualTo(sent + FakeHandshakeService.Message.Length), "the ACK counts as sent once queued");

        sending.SetResult();
        Assert.That(await test.Peer.ReceiveHandshakeAsync(test.Cancellation), Is.EqualTo(FakeHandshakeService.Message));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Stops_decoding_after_a_frame_fails_authentication(
        [Values] FrameCorruption corruption,
        [Values] bool privileged)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(privileged: privileged);
        // Frames are encoded in the order they are sent, since each one advances the peer's cipher and MAC.
        byte[] first = test.Peer.Encode(0x10, Content(100, 1), EncodingMode.Framed);
        byte[] corrupted = test.Peer.Encode(0x11, Content(100, 2), EncodingMode.Framed);
        byte[] last = test.Peer.Encode(0x12, Content(100, 3), EncodingMode.Framed);
        // A header MAC byte, or the payload MAC's last byte.
        corrupted[corruption == FrameCorruption.HeaderMac ? Frame.HeaderSize : ^1] ^= 0xFF;

        if (corruption == FrameCorruption.SplitFramePayloadMac)
        {
            // The corrupted frame's header arrives alone, so its payload MAC is checked after the payload is decrypted
            // across reads rather than in the whole-frame path.
            int headerLength = Frame.HeaderSize + Frame.MacSize;
            int frameSize = corrupted.Length - headerLength - Frame.MacSize;
            await test.Peer.SendAsync(first);
            await test.WaitForEventsAsync(1);
            int rentals = test.Pool.Rented.Length;
            await test.Peer.SendAsync(corrupted[..headerLength]);
            // The frame buffer is rented once the header is authenticated, so the rest can't join the header's read.
            Assert.That(() => test.Pool.Rented[rentals..], Does.Contain(Frame.HeaderSize + frameSize).After(5000, 10));
            await test.Peer.SendAsync([.. corrupted[headerLength..], .. last]);
        }
        else
        {
            await test.Peer.SendAsync([.. first, .. corrupted, .. last]);
        }

        string[] expected = privileged ? ["receive 16"] : ["receive 16", "disconnect Exception"];
        await test.WaitForEventsAsync(expected.Length);
        await Task.Delay(200);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.Events, Is.EqualTo(expected), "nothing after the failed frame is decoded");
            Assert.That(test.Connection.Closed.IsCompleted, Is.False, "the transport leaves closing to the session");
        }

        Assert.That(() => test.Pool.Outstanding, Is.Empty.After(5000, 10), "the frame buffers are released while the connection stays open");
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Grows_the_buffer_of_a_frame_that_arrives_in_pieces([Values] PartialFrameEnd end)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        // One doubling from the initial size, then the cap at a frame size that is not a power of two.
        byte[] content = Content(3 * Frame.InitialPartialFrameBufferSize + 1000, 1);
        byte[] frame = EncryptSingleFrame(test.Peer, 0x10, content);
        if (end == PartialFrameEnd.CorruptedMac)
        {
            frame[^1] ^= 0xFF;
        }

        const int headerLength = Frame.HeaderSize + Frame.MacSize;
        int frameBufferLength = frame.Length - Frame.MacSize - Frame.MacSize;
        int rentals = test.Pool.Rented.Length;
        await test.Peer.SendAsync(frame[..headerLength]);
        Assert.That(() => test.Pool.Rented[rentals..], Is.EqualTo(new[] { Frame.InitialPartialFrameBufferSize }).After(5000, 10),
            "an authenticated header alone does not reserve the frame size");

        int split = headerLength + Frame.InitialPartialFrameBufferSize;
        await test.Peer.SendAsync(frame[headerLength..split]);
        Assert.That(() => test.Pool.Rented[rentals..], Is.EqualTo(new[] { Frame.InitialPartialFrameBufferSize, 2 * Frame.InitialPartialFrameBufferSize }).After(5000, 10),
            "the buffer doubles with the payload rather than jumping to the frame size");
        if (end == PartialFrameEnd.Truncated)
        {
            test.Peer.Socket.Close();
            await test.Connection.Completion.WaitAsync(Timeout);
            await test.StopAsync();
            Assert.That(test.Events, Is.Empty, "the end of the stream is not an error");
        }
        else
        {
            await test.Peer.SendAsync(frame[split..]);
            await test.WaitForEventsAsync(1);
            if (end == PartialFrameEnd.Complete)
            {
                Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (0x10, content) }));
            }
            else
            {
                Assert.That(test.Events, Is.EqualTo(new[] { "disconnect Exception" }));
                Assert.That(() => test.Pool.Outstanding, Is.Empty.After(5000, 10), "the grown buffer is released while the connection stays open");
            }
        }

        int[] frameRentals = test.Pool.Rented[rentals..];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(frameRentals, Is.Ordered.Ascending);
            Assert.That(frameRentals[^1], Is.LessThanOrEqualTo(frameBufferLength), "the buffer grows no larger than the frame");
            if (end == PartialFrameEnd.Complete)
            {
                Assert.That(frameRentals[^1], Is.EqualTo(frameBufferLength));
            }
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Sizes_the_buffer_of_a_frame_from_the_bytes_already_received([Values] bool separateHeader)
    {
        TaskCompletionSource handling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource decoded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(afterDecoding: () =>
        {
            if (decoded.TrySetResult()) handling.Task.Wait(Timeout);
        });
        byte[] first = Content(100, 2);
        byte[] content = Content(3 * Frame.InitialPartialFrameBufferSize + 1000, 1);
        // Frames are encoded in the order they are sent, since each one advances the peer's cipher and MAC.
        byte[] firstFrame = separateHeader ? [] : test.Peer.Encode(0x11, first, EncodingMode.Framed);
        byte[] frame = EncryptSingleFrame(test.Peer, 0x10, content);

        // Pause after the first packet or the header so the receive loop buffers the rest across multiple segments.
        int rentals;
        try
        {
            int offset = separateHeader ? Frame.HeaderSize + Frame.MacSize : 0;
            await test.Peer.SendAsync(separateHeader ? frame[..offset] : firstFrame);
            await decoded.Task.WaitAsync(Timeout);
            long received = test.Socket.Received;
            rentals = test.Pool.Rented.Length;
            await test.Peer.SendAsync(frame[offset..]);
            Assert.That(() => test.Socket.ReceivedBeforeLastReceive, Is.EqualTo(received + frame.Length - offset).After(5000, 10), "the frame is in the pipe");
        }
        finally
        {
            handling.TrySetResult();
        }

        await test.WaitForEventsAsync(separateHeader ? 1 : 2);

        using (Assert.EnterMultipleScope())
        {
            (byte, byte[])[] expected = separateHeader ? [(0x10, content)] : [(0x11, first), (0x10, content)];
            Assert.That(test.Packets, Is.EqualTo(expected));
            Assert.That(test.Pool.Rented[rentals..], Is.EqualTo(new[] { frame.Length - Frame.MacSize - Frame.MacSize }),
                "a frame already received is held in one buffer of its size");
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Reports_a_merger_error_and_keeps_decoding([Values] bool privileged)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(privileged: privileged);
        byte[] malformed = EncryptMalformedFrame(test.Peer);
        long received = test.Socket.Received;

        // The next frame comes in a later read, after the error was handled.
        await test.Peer.SendAsync(malformed);
        Assert.That(() => test.Socket.Received, Is.EqualTo(received + malformed.Length).After(5000, 10));
        await Task.Delay(100);
        await test.Peer.SendAsync(test.Peer.Encode(0x10, Content(100, 1), EncodingMode.Framed));
        string[] expected = privileged ? ["receive 16"] : ["disconnect Exception", "receive 16"];
        await test.WaitForEventsAsync(expected.Length);

        Assert.That(test.Events, Is.EqualTo(expected));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Handles_a_packet_received_before_a_reset_first()
    {
        TaskCompletionSource decoding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(beforeDecoding: () => new ValueTask(decoding.Task));
        byte[] packet = test.Peer.Encode(0x01, Content(10, 1), EncodingMode.Framed);
        long received = test.Socket.Received;

        await test.Peer.SendAsync(packet);
        Assert.That(() => test.Socket.Received, Is.EqualTo(received + packet.Length).After(5000, 10), "the packet is in the pipe");
        test.Socket.FailReceive(new SocketException((int)SocketError.ConnectionReset));
        await test.Connection.Closed.WaitAsync(Timeout);
        decoding.SetResult();
        await test.WaitForEventsAsync(2);

        Assert.That(test.Events, Is.EqualTo(new[] { "receive 1", "disconnect ConnectionReset" }));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Fills_a_receive_segment_with_reads_smaller_than_it()
    {
        TaskCompletionSource decoding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(maxReceiveLength: 1024, beforeDecoding: () => new ValueTask(decoding.Task));
        byte[] content = Content(16 * 1024, 1);
        byte[] packet = test.Peer.Encode(0x10, content, EncodingMode.Framed);
        long received = test.Socket.Received;
        int segments = test.ReceivePool.Rentals;

        await test.Peer.SendAsync(packet);
        Assert.That(() => test.Socket.Received, Is.EqualTo(received + packet.Length).After(5000, 10), "the packet is in the pipe");
        int packetSegments = test.ReceivePool.Rentals - segments;
        decoding.SetResult();
        await test.WaitForEventsAsync(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(packetSegments, Is.LessThanOrEqualTo(3), "1 KiB reads share 16 KiB segments");
            Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (0x10, content) }));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Waits_for_data_only_after_a_read_that_left_its_buffer_space()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        // 72 full frames, so the reads fill their 16 KiB buffers except the last, which reads more than half of one.
        // The next packet then ends a wait only if the connection waits again after that read.
        byte[] content = Content(72 * 1024 - 1, 1);
        byte[] next = Content(100, 2);
        int waits = test.Socket.ZeroByteReceives;

        await test.Peer.SendAsync(test.Peer.Encode(0x10, content, EncodingMode.Framed));
        await test.WaitForEventsAsync(1);
        await test.Peer.SendAsync(test.Peer.Encode(0x11, next, EncodingMode.Framed));
        await test.WaitForEventsAsync(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.Socket.ZeroByteReceives - waits, Is.EqualTo(2), "only the waits the packets ended");
            Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (0x10, content), (0x11, next) }));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Pauses_reading_frames_while_the_processing_thread_holds_too_many_received_bytes()
    {
        TaskCompletionSource handling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TimeSpan readTimeout = TimeSpan.FromSeconds(1);
        await using ConnectionUnderTest test = ConnectionUnderTest.Create(
            readTimeout: readTimeout,
            maxQueuedReceiveBytes: 4 * 1024,
            onReceive: _ => handling.Task.Wait());
        // The largest packets that fit one frame each, so each holds its frame buffer, which is larger than its content.
        byte[][] contents = [.. Enumerable.Range(1, 20).Select(static seed => Content(1023, seed))];
        byte[] frames = [.. contents.SelectMany(content => test.Peer.Encode(0x10, content, EncodingMode.Framed))];
        byte[] sent = [.. FakeHandshakeService.Message, .. frames];

        // The frames follow the handshake at once, so the frame loop pauses as the read timeout starts, not after a
        // delay of the test that would count as the peer being idle.
        int[] heldBuffers;
        long queuedBytes;
        bool closedWhilePaused;
        long resumed;
        try
        {
            test.Start();
            await test.Peer.SendAsync(sent);
            await test.Peer.ReceiveHandshakeAsync(test.Cancellation);
            await test.Initialized.Task.WaitAsync(Timeout);
            Assert.That(() => test.Socket.Received, Is.EqualTo(sent.Length).After(5000, 10), "the packets are in the pipe");
            await Task.Delay(readTimeout * 1.5);
            heldBuffers = test.Pool.Outstanding;
            queuedBytes = test.Connection.QueuedReceiveBytes;
            closedWhilePaused = test.Connection.Closed.IsCompleted;
        }
        finally
        {
            resumed = Stopwatch.GetTimestamp();
            handling.TrySetResult();
        }

        await test.WaitForEventsAsync(contents.Length);
        await test.Connection.Closed.WaitAsync(Timeout);
        TimeSpan openAfterPause = Stopwatch.GetElapsedTime(resumed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(heldBuffers, Has.Length.EqualTo(4), "the packets up to 4 KiB, one of them being handled");
            Assert.That(queuedBytes, Is.EqualTo(heldBuffers.Sum()), "the bound counts the buffers the packets hold, not their content");
            Assert.That(closedWhilePaused, Is.False, "a pause isn't a read timeout");
            Assert.That(openAfterPause, Is.GreaterThanOrEqualTo(readTimeout * 0.9), "the read timeout restarts when the pause ends");
            Assert.That(test.Packets, Is.EqualTo(contents.Select(static content => ((byte)0x10, content)).ToArray()));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Decodes_the_frames_left_by_a_pause_that_ends_before_the_frame_loop_waits()
    {
        TaskCompletionSource handling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SocketRlpxConnection? connection = null;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(
            maxQueuedReceiveBytes: 1024,
            afterDecoding: () =>
            {
                // The processing thread catches up after the frame loop stopped for it, before the frame loop waits.
                if (connection is { QueuedReceiveBytes: >= 1024 } paused && !handling.Task.IsCompleted)
                {
                    handling.SetResult();
                    SpinWait.SpinUntil(() => paused.QueuedReceiveBytes == 0, Timeout);
                }
            },
            onReceive: _ => handling.Task.Wait());
        connection = test.Connection;
        byte[][] contents = [.. Enumerable.Range(1, 3).Select(static seed => Content(1024, seed))];

        // The frames arrive in one read, so nothing received later wakes the frame loop.
        await test.Peer.SendAsync([.. contents.SelectMany(content => test.Peer.Encode(0x10, content, EncodingMode.Framed))]);
        await test.WaitForEventsAsync(contents.Length);

        Assert.That(test.Packets, Is.EqualTo(contents.Select(static content => ((byte)0x10, content)).ToArray()));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Pauses_reading_frames_for_queued_packets_and_errors_without_content([Values] bool errors)
    {
        TaskCompletionSource handling = new(TaskCreationOptions.RunContinuationsAsynchronously);
        const long maxQueuedReceiveBytes = 4 * SocketRlpxConnection.MinQueuedItemCharge;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(
            maxQueuedReceiveBytes: maxQueuedReceiveBytes,
            onReceive: _ => handling.Task.Wait());
        // The first packet holds the processing thread, so everything after it stays queued.
        byte[] first = test.Peer.Encode(0x10, Content(10, 1), EncodingMode.Framed);
        byte[][] rest = [.. Enumerable.Range(0, 100).Select(_ => errors ? EncryptMalformedFrame(test.Peer) : test.Peer.Encode(0x11, [], EncodingMode.Framed))];

        await test.Peer.SendAsync([.. first, .. rest.SelectMany(static frame => frame)]);
        Assert.That(() => test.Connection.QueuedReceiveBytes, Is.EqualTo(maxQueuedReceiveBytes).After(5000, 10), "the frame loop pauses at the limit");
        handling.SetResult();

        Assert.That(() => test.Connection.QueuedReceiveBytes, Is.Zero.After(5000, 10), "every charge is released once handled");
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Handles_an_error_raised_by_a_packet_before_the_next_packet([Values] bool raisedByConsumer)
    {
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: packet =>
        {
            // Holds the processing thread, so that the next two packets wait in its queue.
            if (packet.PacketType == 0x20) held.Task.Wait();
            if (packet.PacketType == 0x21) throw new InvalidOperationException("consumer failure");
        });
        test.Connection.EnableSnappy();
        // Declares 5 bytes, then copies from before the start of the output.
        byte[] invalidSnappy = [0x05, 0xFF, 0xFF];

        byte[] first = Content(10, 1);
        byte[] last = Content(10, 2);
        // Each packet is smaller than the least charge.
        const int queuedBytes = 3 * SocketRlpxConnection.MinQueuedItemCharge;

        await test.Peer.SendAsync([
            .. test.Peer.Encode(0x20, first, EncodingMode.Snappy),
            .. (raisedByConsumer ? test.Peer.Encode(0x21, Content(10, 3), EncodingMode.Snappy) : test.Peer.Encode(0x21, invalidSnappy, EncodingMode.Framed)),
            .. test.Peer.Encode(0x22, last, EncodingMode.Snappy)]);
        Assert.That(() => test.Connection.QueuedReceiveBytes, Is.EqualTo(queuedBytes).After(5000, 10), "the next two packets are queued");
        held.SetResult();
        await test.WaitForEventsAsync(3);

        Assert.That(test.Events, Is.EqualTo(new[] { "receive 32", "disconnect Exception", "receive 34" }));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Malformed_status_is_rejected_inside_transport(
        [Values(68, 69)] byte version, [Values] bool snappy, [Values] PeerPrivilege privilege, [Values] bool scalarIsList)
    {
        TestLogger logger = new() { IsDebug = false };
        OneLoggerLogManager logManager = new(new ILogger(logger));
        MessageSerializationService serializer = new(
            SerializerInfo.Create(new StatusMessageSerializer()), SerializerInfo.Create(new StatusMessageSerializer69()));
        Node node = new(TestItem.PublicKeyB, "127.0.0.1", 30303)
        {
            IsStatic = privilege == PeerPrivilege.Static,
            IsTrusted = privilege == PeerPrivilege.Trusted
        };
        Eth68ProtocolHandler? protocol = null;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(createSession: connection =>
        {
            Session created = new(30303, node, connection, NullDisconnectsAnalyzer.Instance, logManager);
            IProtocolHandler p2p = Substitute.For<IProtocolHandler>();
            p2p.ProtocolCode.Returns(Protocol.P2P);
            p2p.Name.Returns(Protocol.P2P);
            p2p.MessageIdSpaceSize.Returns(0x10);
            created.AddProtocolHandler(p2p);
            protocol = CreateEthHandler(created, version, serializer, logManager);
            created.AddProtocolHandler(protocol);
            return created;
        });
        Session session = (Session)test.Session;
        IProtocolRegistrar registrar = Substitute.For<IProtocolRegistrar>();
        protocol!.Init(registrar);
        ConcurrentQueue<DisconnectEventArgs> disconnected = new();
        session.Disconnecting += (_, eventArgs) => disconnected.Enqueue(eventArgs);
        byte[] oversizedScalar = new byte[version == 68 ? 33 : 5];
        oversizedScalar.AsSpan().Fill(1);
        byte[] malformedScalar = scalarIsList ? RlpTestHelper.OfEmptyList : Rlp.Encode(oversizedScalar);
        byte[] forkId = RlpTestHelper.EncodeSequence(version == 68 ? Rlp.Encode(new byte[4]) : malformedScalar, RlpTestHelper.OfEmptyByteArray);
        byte[] payload = version == 68
            ? RlpTestHelper.EncodeSequence(Rlp.Encode(version), Rlp.Encode(1UL), malformedScalar,
                Rlp.Encode(TestItem.KeccakA), Rlp.Encode(TestItem.KeccakB), forkId)
            : RlpTestHelper.EncodeSequence(Rlp.Encode(version), Rlp.Encode(1UL), Rlp.Encode(TestItem.KeccakB),
                forkId, RlpTestHelper.OfEmptyByteArray, Rlp.Encode(1UL), Rlp.Encode(TestItem.KeccakA));
        bool limit = version == 68 && !scalarIsList;
        bool disconnect = limit || privilege == PeerPrivilege.None;
        DisconnectReason expectedReason = limit ? DisconnectReason.MessageLimitsBreached : DisconnectReason.BreachOfProtocol;
        if (snappy) test.Connection.EnableSnappy();
        EncodingMode mode = snappy ? EncodingMode.Snappy : EncodingMode.Framed;
        try
        {
            // The session counts the next packet's bytes even once it is closing, which shows the status was handled.
            await test.Peer.SendAsync([.. test.Peer.Encode(0x10, payload, mode), .. test.Peer.Encode(0x01, [0xc0], mode)]);
            Assert.That(() => session.BytesReceived, Is.EqualTo(payload.Length + 1).After(5000, 10));

            using (Assert.EnterMultipleScope())
            {
                registrar.DidNotReceiveWithAnyArgs().OnProtocolInitialized(default!, default!, default!);
                Assert.That(protocol.HeadHash, Is.Null);
                Assert.That(disconnected.Select(static args => args.DisconnectReason), Is.EqualTo(disconnect ? [expectedReason] : Array.Empty<DisconnectReason>()));
                Assert.That(disconnected.Select(static args => args.DisconnectType), Is.EqualTo(disconnect ? [DisconnectType.Local] : Array.Empty<DisconnectType>()));
                Assert.That(logger.GetSnapshot(), Has.Some.Contains("Failed to deserialize message StatusMessage"));
            }
        }
        finally
        {
            session.MarkDisconnected(DisconnectReason.ClientQuitting, DisconnectType.Remote, "test cleanup");
            session.Dispose();
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Stamps_a_packet_when_its_last_frame_arrives([Values] bool registered, [Values] bool chunked)
    {
        ManualTimestamper clock = new();
        ZeroPacket? received = null;
        TaskCompletionSource decoded = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(
            afterDecoding: () => decoded.TrySetResult(),
            onReceive: packet => received = packet);
        PacketReceiptTracker receipts = test.Session.InboundReceipts;
        receipts.BindClock(clock);
        if (registered) receipts.Activate();
        byte[] frames = test.Peer.Encode(0x10, Content(chunked ? Frame.DefaultMaxFrameSize + 100 : 100, 1), EncodingMode.Framed);
        int firstLength = chunked ? Frame.HeaderSize + Frame.MacSize + Frame.DefaultMaxFrameSize + Frame.MacSize : 1;

        await test.Peer.SendAsync(frames[..firstLength]);
        await decoded.Task.WaitAsync(Timeout);
        Assert.That(receipts.CaptureWatermark(), Is.Zero, "an incomplete packet has no receipt");
        clock.Add(TimeSpan.FromSeconds(11));
        await test.Peer.SendAsync(frames[firstLength..]);
        await test.WaitForEventsAsync(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(received!.ReceiptSequence, Is.EqualTo(registered ? 1 : 0));
            Assert.That(received.ReceivedAt, Is.EqualTo(registered ? clock.UtcNowOffset : (DateTimeOffset?)null));
            Assert.That(receipts.CaptureWatermark(), Is.EqualTo(registered ? 1 : 0));
            Assert.That(() => receipts.HasCompleted(receipts.CaptureWatermark()), Is.True.After(5000, 10));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Completes_the_receipt_of_a_packet_that_fails_and_keeps_receipts_open([Values] bool malformedCompressed)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: static _ => throw new InvalidOperationException("consumer failure"));
        if (malformedCompressed) test.Connection.EnableSnappy();
        PacketReceiptTracker receipts = test.Session.InboundReceipts;
        receipts.Activate();

        await test.Peer.SendAsync(test.Peer.Encode(0x10, malformedCompressed ? [0x80] : [0xc0], EncodingMode.Framed));
        await test.WaitForEventsAsync(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(() => receipts.HasCompleted(1), Is.True.After(5000, 10));
            Assert.That(receipts.CaptureWatermark(), Is.EqualTo(1));
            Assert.That(receipts.IsClosed, Is.False);
        }

        await test.StopAndAssertBuffersReturnedAsync();
        Assert.That(receipts.IsClosed, Is.True, "a stopped connection retires its receipts");
    }

    [Test]
    public async Task Keeps_receipts_open_after_a_merger_error()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        PacketReceiptTracker receipts = test.Session.InboundReceipts;
        receipts.Activate();

        await test.Peer.SendAsync([.. EncryptMalformedFrame(test.Peer), .. test.Peer.Encode(0x10, Content(100, 1), EncodingMode.Framed)]);
        await test.WaitForEventsAsync(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(receipts.CaptureWatermark(), Is.EqualTo(1));
            Assert.That(receipts.IsClosed, Is.False);
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Disconnects_a_privileged_peer_on_its_second_malformed_message([Values] bool privileged, [Values] bool internalFault)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(privileged: privileged, onReceive: packet =>
        {
            if (packet.PacketType == 0x10) throw internalFault ? new InternalRlpReaderException() : new RlpReaderException("malformed message");
        });
        const string disconnect = "disconnect BreachOfProtocol";
        string[] expected = (privileged, internalFault) switch
        {
            (_, true) => ["receive 17", "receive 18"],
            (true, false) => ["receive 17", disconnect, "receive 18"],
            (false, false) => [disconnect, "receive 17", disconnect, "receive 18"]
        };

        foreach (byte packetType in (byte[])[0x10, 0x11, 0x10, 0x12])
        {
            await test.Peer.SendAsync(test.Peer.Encode(packetType, [0xc0], EncodingMode.Framed));
        }

        await test.WaitForEventsAsync(expected.Length);
        Assert.That(test.Events, Is.EqualTo(expected));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    private sealed class InternalRlpReaderException() : RlpReaderException("local decoder fault"), IInternalNethermindException;

    [Test]
    public async Task Queued_disconnect_keeps_the_remote_reason_after_the_connection_closes()
    {
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource holding = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MessageSerializationService serializer = new(SerializerInfo.Create(new DisconnectMessageSerializer()));
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(createSession: connection =>
        {
            Session created = new(30303, new Node(TestItem.PublicKeyB, "127.0.0.1", 30303), connection, NullDisconnectsAnalyzer.Instance, LimboLogs.Instance);
            created.AddProtocolHandler(new P2PProtocolHandler(created, new Enode(TestItem.PublicKeyA, IPAddress.Loopback, 30303),
                Substitute.For<INodeStatsManager>(), serializer, RunImmediatelyScheduler.Instance, LimboLogs.Instance, new NetworkConfig()));
            return created;
        });
        Session session = (Session)test.Session;
        TaskCompletionSource<DisconnectEventArgs> disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Disconnected += (_, args) => disconnected.TrySetResult(args);
        // Holds the processing thread, so that the Disconnect waits in its queue while the connection closes.
        await using ConnectionUnderTest holder = await ConnectionUnderTest.StartAsync(threads: test.Threads, onReceive: _ =>
        {
            holding.TrySetResult();
            held.Task.Wait();
        });
        try
        {
            await holder.Peer.SendAsync(holder.Peer.Encode(0x10, [0xc0], EncodingMode.Framed));
            await holding.Task.WaitAsync(Timeout);
            using DisconnectMessage message = new(EthDisconnectReason.TooManyPeers);
            await test.Peer.SendAsync(test.Peer.Encode((byte)message.PacketType, serializer.SerializeToArray(message), EncodingMode.Framed));
            Assert.That(() => test.Connection.QueuedReceiveBytes, Is.GreaterThan(0).After(5000, 10));
            test.Peer.Socket.Close();
            await test.Connection.Closed.WaitAsync(Timeout);
            session.MarkChannelClosed();
            Assert.That(disconnected.Task.IsCompleted, Is.False);
        }
        finally
        {
            held.SetResult();
        }

        DisconnectEventArgs args = await disconnected.Task.WaitAsync(Timeout);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(args.DisconnectReason, Is.EqualTo(DisconnectReason.TooManyPeers));
            Assert.That(args.DisconnectType, Is.EqualTo(DisconnectType.Remote));
        }

        session.Dispose();
        await holder.StopAndAssertBuffersReturnedAsync();
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Rlp_limit_disconnect_is_preserved_without_a_second_disconnect([Values] bool snappy)
    {
        ISession? session = null;
        bool closing = false;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: packet =>
        {
            if (packet.PacketType == 0x10)
            {
                // As ProtocolHandlerBase does, the handler disconnects for the limit, then rethrows.
                session!.InitiateDisconnect(DisconnectReason.MessageLimitsBreached, "status exceeds decode limits");
                closing = true;
                throw new RlpLimitException("status exceeds decode limits");
            }
        });
        session = test.Session;
        session.IsClosing.Returns(_ => closing);
        if (snappy) test.Connection.EnableSnappy();
        EncodingMode mode = snappy ? EncodingMode.Snappy : EncodingMode.Framed;

        await test.Peer.SendAsync([.. test.Peer.Encode(0x10, [0xc0], mode), .. test.Peer.Encode(0x11, [0xc0], mode)]);
        await test.WaitForEventsAsync(2);

        Assert.That(test.Events, Is.EqualTo(new[] { "disconnect MessageLimitsBreached", "receive 17" }));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Releases_a_partly_received_packet_at_the_end_of_the_stream()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        byte[] frames = test.Peer.Encode(0x10, Content(3000, 1), EncodingMode.Framed);
        const int firstFrameLength = Frame.HeaderSize + Frame.MacSize + Frame.DefaultMaxFrameSize + Frame.MacSize;

        await test.Peer.SendAsync(frames[..firstFrameLength]);
        test.Peer.Socket.Close();
        await test.Connection.Completion.WaitAsync(Timeout);
        await test.StopAsync();

        Assert.That(test.Events, Is.Empty, "the end of the stream is not an error");
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Closes_after_the_read_timeout([Values] bool privileged)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(privileged: privileged, readTimeout: TimeSpan.FromMilliseconds(200));

        await test.Connection.Closed.WaitAsync(Timeout);
        await test.Connection.Completion.WaitAsync(Timeout);
        await test.StopAsync();

        Assert.That(test.Events, Is.EqualTo(privileged ? Array.Empty<string>() : ["disconnect Exception"]));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Closes_when_the_handshake_times_out()
    {
        await using ConnectionUnderTest test = ConnectionUnderTest.Create();
        long timeouts = Metrics.HandshakeTimeouts;
        test.Start();

        await test.Connection.Closed.WaitAsync(Timeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Metrics.HandshakeTimeouts, Is.GreaterThan(timeouts));
            test.Session.DidNotReceive().Handshake(Arg.Any<PublicKey>());
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Closes_without_a_session_handshake_when_the_handshake_service_fails([Values] HandshakeRole role)
    {
        TestLogger logger = new() { IsTrace = false, IsInfo = false, IsWarn = false, IsError = false };
        await using ConnectionUnderTest test = ConnectionUnderTest.Create(role, logManager: new OneLoggerLogManager(new ILogger(logger)));
        test.Handshake.Failure = new InvalidOperationException("malformed handshake message");
        test.Start();

        if (role == HandshakeRole.Initiator)
        {
            await test.Peer.ReceiveHandshakeAsync(test.Cancellation);
        }

        await test.Peer.SendAsync(FakeHandshakeService.Message);
        Task closed = test.Connection.Closed;
        Assert.That(await Task.WhenAny(closed, Task.Delay(Timeouts.Handshake / 2)), Is.SameAs(closed), "closed on the failure, before the handshake timeout");
        int sentAfterFailure = await test.Peer.Socket.ReceiveAsync(new byte[1], test.Cancellation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sentAfterFailure, Is.Zero, "nothing is sent after the failure");
            Assert.That(logger.GetSnapshot(), Has.Some.StartsWith("Handshake failure"), "a malformed handshake message is logged at debug");
            test.Session.DidNotReceive().Handshake(Arg.Any<PublicKey>());
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Disconnects_for_a_snappy_packet_over_the_size_limit()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        test.Connection.EnableSnappy();
        // Snappy rejects a declared length the payload cannot expand to, so the limit is exercised with real data.
        byte[] content = Snappy.CompressToArray(new byte[SnappyParameters.MaxSnappyLength + 1]);

        await test.Peer.SendAsync(test.Peer.Encode(0x10, content, EncodingMode.Framed));
        await test.WaitForEventsAsync(1);

        Assert.That(test.Events, Is.EqualTo(new[] { "disconnect BreachOfProtocol" }));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Does_not_decompress_a_snappy_packet_the_session_rejects()
    {
        const int rejectedLength = 1024 * 1024;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        test.Session.TryRejectMessage(0x10, rejectedLength).Returns(true);
        test.Connection.EnableSnappy();
        byte[] accepted = Content(100, 1);

        await test.Peer.SendAsync([.. test.Peer.Encode(0x10, new byte[rejectedLength], EncodingMode.Snappy), .. test.Peer.Encode(0x11, accepted, EncodingMode.Snappy)]);
        await test.WaitForEventsAsync(1);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (0x11, accepted) }));
            Assert.That(test.Pool.Rented, Has.None.GreaterThanOrEqualTo(rejectedLength));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Keeps_a_leased_packet_readable_after_later_packets_and_the_connection_stop([Values] bool snappy)
    {
        IMemoryOwner<byte>? lease = null;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: packet => lease ??= packet.LeaseContent());
        byte[] content = Content(100, 1);
        if (snappy) test.Connection.EnableSnappy();
        EncodingMode mode = snappy ? EncodingMode.Snappy : EncodingMode.Framed;

        // The next packet would be decompressed into the leased buffer if that buffer were kept for reuse.
        await test.Peer.SendAsync([.. test.Peer.Encode(0x10, content, mode), .. test.Peer.Encode(0x11, Content(100, 2), mode)]);
        await test.WaitForEventsAsync(2);
        await test.StopAsync();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lease!.Memory.ToArray(), Is.EqualTo(content));
            Assert.That(test.Pool.Outstanding, Has.Length.EqualTo(1), "the lease holds its buffer");
        }

        lease.Dispose();
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Decoded_transaction_survives_snappy_output_reuse()
    {
        Transaction source = new()
        {
            Data = new byte[] { 1, 2, 3, 4 },
            GasLimit = 21000,
            Signature = new Signature(1, 2, 27)
        };
        Hash256 expectedHash = Keccak.Compute(TxDecoder.Instance.Encode(source));
        MessageSerializationService serializer = new(SerializerInfo.Create(new TransactionsMessageSerializer()));
        byte[] payload;
        using (TransactionsMessage message = new(new ArrayPoolList<MempoolTransaction>(1) { source }))
        {
            payload = serializer.SerializeToArray(message);
        }

        Transaction? decoded = null;
        byte[]? firstBuffer = null;
        byte[]? reusedBuffer = null;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: packet =>
        {
            if (decoded is null)
            {
                firstBuffer = ((PooledPacket)packet).Buffer;
                using TransactionsMessage received = serializer.Deserialize<TransactionsMessage>(packet);
                decoded = received.Transactions[0].Transaction;
            }
            else
            {
                reusedBuffer = ((PooledPacket)packet).Buffer;
            }
        });
        test.Connection.EnableSnappy();
        byte[] overwrite = new byte[payload.Length];
        Array.Fill(overwrite, (byte)0xa5);
        try
        {
            await test.Peer.SendAsync([.. test.Peer.Encode(0x10, payload, EncodingMode.Snappy), .. test.Peer.Encode(0x11, overwrite, EncodingMode.Snappy)]);
            await test.WaitForEventsAsync(2);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(reusedBuffer, Is.SameAs(firstBuffer), "the next packet overwrites the decoder input");
                Assert.That(decoded!.Data.ToArray(), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
                // Read Hash only after reuse so its delayed preimage must survive the overwrite.
                Assert.That(decoded.Hash, Is.EqualTo(expectedHash));
            }

            await test.StopAndAssertBuffersReturnedAsync();
        }
        finally
        {
            if (decoded is not null) TxDecoder.TxObjectPool.Return(decoded);
        }
    }

    [Test]
    public async Task Reuses_the_snappy_output_up_to_64_KiB_and_resets_it([Values(0, 1, 65536, 65537)] int length)
    {
        byte[]? firstBuffer = null;
        byte[]? nextBuffer = null;
        string? nextProtocol = null;
        List<long> sequences = [];
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: packet =>
        {
            sequences.Add(packet.ReceiptSequence);
            if (firstBuffer is null)
            {
                firstBuffer = ((PooledPacket)packet).Buffer;
                packet.Protocol = "eth";
            }
            else
            {
                nextBuffer = ((PooledPacket)packet).Buffer;
                nextProtocol = packet.Protocol;
            }
        });
        test.Connection.EnableSnappy();
        test.Session.InboundReceipts.Activate();
        byte[] first = Content(length, 1);
        byte[] next = [9, 8, 7];
        // The test pool rents exact sizes, so a smaller retained buffer is replaced rather than reused.
        bool reused = length >= next.Length && length <= 64 * 1024;

        await test.Peer.SendAsync([.. test.Peer.Encode(0x10, first, EncodingMode.Snappy), .. test.Peer.Encode(0x11, next, EncodingMode.Snappy)]);
        await test.WaitForEventsAsync(2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.Packets, Is.EqualTo(new (byte, byte[])[] { (0x10, first), (0x11, next) }));
            Assert.That(ReferenceEquals(nextBuffer, firstBuffer), Is.EqualTo(reused), "the next packet is decompressed into the retained buffer");
            Assert.That(sequences, Is.EqualTo(new long[] { 1, 2 }), "the output carries the receipt of its own packet");
            Assert.That(nextProtocol, Is.Null, "the protocol resolved for the previous packet is cleared");
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Sends_each_thread_s_packets_in_order()
    {
        const int Threads = 4;
        const int PacketsPerThread = 100;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();

        Task[] senders = Enumerable.Range(0, Threads).Select(thread => Task.Run(() =>
        {
            for (int i = 0; i < PacketsPerThread; i++)
            {
                test.Enqueue([(byte)thread, (byte)i, .. Content(100 * (i % 20), i)]);
            }
        })).ToArray();
        await Task.WhenAll(senders);

        int[] next = new int[Threads];
        for (int i = 0; i < Threads * PacketsPerThread; i++)
        {
            (_, byte[] content) = await test.Peer.ReceivePacketAsync(test.Cancellation);
            Assert.That(content[1], Is.EqualTo(next[content[0]]++), $"thread {content[0]}'s packets arrive in order");
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Sends_and_receives_at_the_same_time()
    {
        const int Packets = 200;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        byte[][] inbound = [.. Enumerable.Range(0, Packets).Select(static i => Content(50 * (i % 40) + 1, i))];
        byte[][] outbound = [.. Enumerable.Range(0, Packets).Select(static i => Content(50 * (i % 40) + 1, Packets + i))];

        // Each direction has its own cipher and MAC, so the frame and send loops share no state.
        Task peerSends = Task.Run(async () =>
        {
            foreach (byte[] content in inbound)
            {
                await test.Peer.SendAsync(test.Peer.Encode(0x10, content, EncodingMode.Framed));
            }
        });
        Task connectionSends = Task.Run(() =>
        {
            foreach (byte[] content in outbound)
            {
                test.Enqueue(content);
            }
        });
        List<byte[]> peerReceived = [];
        for (int i = 0; i < Packets; i++)
        {
            peerReceived.Add((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content);
        }

        await Task.WhenAll(peerSends, connectionSends);
        await test.WaitForEventsAsync(Packets);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(peerReceived, Is.EqualTo(outbound));
            Assert.That(test.Packets.Select(static packet => packet.Item2), Is.EqualTo(inbound));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Sends_a_packet_larger_than_the_batch_and_the_one_after_it([Values(1, 7, 1000, int.MaxValue)] int maxSendLength)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        test.Socket.MaxSendLength = maxSendLength;
        byte[] large = Content(SocketRlpxConnection.SendBatchSize + 1000, 1);
        byte[] small = Content(10, 2);

        test.Enqueue(small);
        test.Enqueue(large);
        test.Enqueue(small);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content, Is.EqualTo(small));
            Assert.That((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content, Is.EqualTo(large));
            Assert.That((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content, Is.EqualTo(small));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Sends_a_lone_packet_larger_than_the_batch_without_renting_the_batch()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        byte[] large = Content(SocketRlpxConnection.SendBatchSize + 1000, 1);
        int rentals = test.Pool.Rented.Length;

        test.Enqueue(large);
        byte[] received = (await test.Peer.ReceivePacketAsync(test.Cancellation)).Content;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(received, Is.EqualTo(large));
            Assert.That(test.Pool.Rented[rentals..], Has.No.Member(SocketRlpxConnection.SendBatchSize), "the packet goes out from its own buffer");
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Releases_the_send_batch_once_the_queue_drains([Values] HandshakeRole role)
    {
        await using ConnectionUnderTest test = ConnectionUnderTest.Create(role);
        test.Start();

        if (role == HandshakeRole.Recipient)
        {
            await test.Peer.SendAsync(FakeHandshakeService.Message);
        }

        await test.Peer.ReceiveHandshakeAsync(test.Cancellation);
        Assert.That(() => test.Pool.Outstanding, Is.Empty.After(5000, 10), "released after the handshake message");

        if (role == HandshakeRole.Initiator)
        {
            await test.Peer.SendAsync(FakeHandshakeService.Message);
        }

        await test.Initialized.Task.WaitAsync(Timeout);
        test.Enqueue(Content(100, 1));
        await test.Peer.ReceivePacketAsync(test.Cancellation);
        Assert.That(() => test.Pool.Outstanding, Is.Empty.After(5000, 10), "released after the packet");

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Sends_the_handshake_without_the_simulated_latency([Values] HandshakeRole role)
    {
        await using ConnectionUnderTest test = ConnectionUnderTest.Create(role, sendLatency: TimeSpan.FromSeconds(30));
        using CancellationTokenSource quickly = new(TimeSpan.FromSeconds(3));
        test.Start();

        if (role == HandshakeRole.Recipient)
        {
            await test.Peer.SendAsync(FakeHandshakeService.Message);
        }

        Assert.That(await test.Peer.ReceiveHandshakeAsync(quickly.Token), Is.EqualTo(FakeHandshakeService.Message));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Sends_a_packet_once_the_simulated_latency_has_passed()
    {
        TimeSpan latency = TimeSpan.FromMilliseconds(500);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(sendLatency: latency);
        byte[] content = Content(100, 1);
        Stopwatch sending = Stopwatch.StartNew();

        test.Enqueue(content);
        (_, byte[] received) = await test.Peer.ReceivePacketAsync(test.Cancellation);
        TimeSpan elapsed = sending.Elapsed;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(received, Is.EqualTo(content));
            // Half, as the latency is timed with the coarser Environment.TickCount64.
            Assert.That(elapsed, Is.GreaterThan(latency / 2), "not sent before the latency");
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Keeps_the_encoding_mode_a_packet_was_queued_with()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(sendLatency: TimeSpan.FromMilliseconds(300));
        byte[] framed = Content(100, 1);
        byte[] compressed = Content(100, 2);

        test.Enqueue(framed);
        test.Connection.EnableSnappy();
        test.Enqueue(compressed);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content, Is.EqualTo(framed));
            Assert.That(Snappy.DecompressToArray((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content), Is.EqualTo(compressed));
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    [NonParallelizable]
    public async Task Stops_taking_packets_at_the_high_watermark_until_they_are_sent()
    {
        long dropped = Metrics.P2PMessagesDropped;
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        test.Socket.SendGate = sending.Task;
        byte[] content = Content(100_000, 1);

        int queued = 0;
        while (test.Connection.IsWritable && queued < 100)
        {
            Assert.That(test.Enqueue(content), Is.EqualTo(content.Length + 1));
            queued++;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(queued, Is.EqualTo(30), "3,000,000 bytes of 100,001-byte packets");
            Assert.That(test.Enqueue(content), Is.Zero, "a packet is dropped while the connection is not writable");
            Assert.That(Metrics.P2PMessagesDropped, Is.EqualTo(dropped + 1), "only the dropped packet is counted");
        }

        sending.SetResult();
        for (int i = 0; i < queued; i++)
        {
            await test.Peer.ReceivePacketAsync(test.Cancellation);
        }

        Assert.That(() => test.Connection.IsWritable, Is.True.After(5000, 10));
        await test.Connection.DisconnectAsync();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.Connection.IsWritable, Is.False, "a closed connection takes nothing");
            Assert.That(test.Enqueue(content), Is.Zero);
            Assert.That(Metrics.P2PMessagesDropped, Is.EqualTo(dropped + 2), "a packet for a closed connection is counted");
        }
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    [NonParallelizable]
    public async Task Drops_a_packet_whose_sender_checked_writability_before_another_crossed_the_high_watermark()
    {
        long dropped = Metrics.P2PMessagesDropped;
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        test.Socket.SendGate = sending.Task;
        byte[] bulk = Content(100_000, 1);
        byte[] late = Content(100, 2);
        byte[] next = Content(100, 3);
        int bulkPackets = 0;

        // The late packet passes the writability check, then another thread crosses the watermark while it serializes.
        Thread other = new(() =>
        {
            while (test.Connection.IsWritable)
            {
                test.Enqueue(bulk);
                bulkPackets++;
            }
        });
        int lateLength = test.Connection.Enqueue(new PayloadMessage(late, () => { other.Start(); other.Join(); }) { AdaptivePacketType = 0x10 });
        sending.SetResult();
        for (int i = 0; i < bulkPackets; i++)
        {
            await test.Peer.ReceivePacketAsync(test.Cancellation);
        }

        Assert.That(() => test.Connection.IsWritable, Is.True.After(5000, 10));
        test.Enqueue(next);
        (byte, byte[]) received = await test.Peer.ReceivePacketAsync(test.Cancellation);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(lateLength, Is.Zero, "the late packet is dropped");
            Assert.That(Metrics.P2PMessagesDropped, Is.EqualTo(dropped + 1), "the late packet is counted once");
            Assert.That(bulkPackets, Is.EqualTo(30));
            Assert.That(received, Is.EqualTo(((byte)0x10, next)), "the late packet is never sent");
        }

        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Charges_a_delayed_packet_when_it_is_queued()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(sendLatency: TimeSpan.FromSeconds(30));
        byte[] content = Content(100_000, 1);

        int queued = 0;
        while (test.Connection.IsWritable && queued < 100)
        {
            test.Enqueue(content);
            queued++;
        }

        Assert.That(queued, Is.EqualTo(30), "a delayed packet is charged when queued, not once its write starts");
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Keeps_a_partly_sent_packet_charged_until_its_last_byte_is_sent()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        using SemaphoreSlim permits = new(0);
        test.Socket.SendPermits = permits;
        test.Socket.MaxSendLength = 1_000_000;

        test.Enqueue(Content(3_100_000, 1));
        Assert.That(test.Connection.IsWritable, Is.False, "over the high watermark");

        // Three sends leave less than the low watermark unsent, but the packet is still incomplete.
        permits.Release(3);
        await test.Peer.Socket.ReceiveExactlyAsync(3_000_000, test.Cancellation);
        await Task.Delay(100);
        Assert.That(test.Connection.IsWritable, Is.False, "the packet is not sent until its last byte is");

        permits.Release(int.MaxValue / 2);
        Assert.That(() => test.Connection.IsWritable, Is.True.After(5000, 10));
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Releases_the_packets_still_queued_when_the_connection_closes()
    {
        TaskCompletionSource sending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        test.Socket.SendGate = sending.Task;

        for (int i = 0; i < 5; i++)
        {
            test.Enqueue(Content(100, i));
        }

        await test.Connection.DisconnectAsync();
        sending.SetResult();
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    [NonParallelizable]
    public async Task Releases_a_packet_serialized_while_the_connection_closes()
    {
        long dropped = Metrics.P2PMessagesDropped;
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        byte[] content = Content(100, 1);

        int length = test.Connection.Enqueue(new PayloadMessage(content, () => test.Connection.DisconnectAsync()) { AdaptivePacketType = 0x10 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(length, Is.EqualTo(content.Length + 1), "the packet counts as sent");
            Assert.That(Metrics.P2PMessagesDropped, Is.EqualTo(dropped), "a packet that counts as sent is not counted as dropped");
        }
        await test.StopAndAssertBuffersReturnedAsync();
    }

    /// <remarks>The claimed lengths encode into the shared send batch and into a buffer of the packet's own.</remarks>
    [Test]
    public async Task Sends_the_next_packet_after_one_fails_to_encode([Values(100, SocketRlpxConnection.SendBatchSize)] int claimedLength)
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(overclaimedLength: claimedLength);
        byte[] content = Content(100, 1);

        test.Enqueue(Content(10, 2));
        test.Enqueue(content);

        Assert.That((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content, Is.EqualTo(content), "the packet that failed to encode is dropped");
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Releases_the_buffer_of_a_message_that_fails_to_serialize()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        PayloadMessage failing = new(Content(100, 1), static () => throw new InvalidOperationException("serialization failure")) { AdaptivePacketType = 0x10 };
        byte[] next = Content(100, 2);

        Assert.That(() => test.Connection.Enqueue(failing), Throws.InvalidOperationException);
        test.Enqueue(next);

        Assert.That((await test.Peer.ReceivePacketAsync(test.Cancellation)).Content, Is.EqualTo(next), "nothing of the failed message is sent");
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [Test]
    public async Task Closes_without_reporting_a_failed_send()
    {
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync();
        test.Socket.SendError = new SocketException((int)SocketError.ConnectionReset);

        test.Enqueue(Content(10, 1));
        await test.Connection.Closed.WaitAsync(Timeout);
        await test.Connection.Completion.WaitAsync(Timeout);
        await test.StopAsync();

        Assert.That(test.Events, Is.Empty);
        await test.StopAndAssertBuffersReturnedAsync();
    }

    [TestCaseSource(nameof(P2PMessages))]
    public void Sends_the_packet_type_then_the_message(Func<IMessageSerializationService, (byte[] Buffer, int Length)> serialize, string expected)
    {
        using IContainer container = new ContainerBuilder().AddModule(new TestNethermindModule()).Build();

        (byte[] buffer, int length) = serialize(container.Resolve<IMessageSerializationService>());

        try
        {
            Assert.That(Convert.ToHexStringLower(buffer, 0, length), Is.EqualTo(expected));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static IEnumerable<TestCaseData> P2PMessages()
    {
        yield return Case("Hello", new HelloMessage
        {
            P2PVersion = 5,
            ClientId = "Nethermind",
            ListenPort = 30303,
            NodeId = TestItem.PublicKeyA,
            Capabilities = new ArrayPoolList<Capability>(2) { new("ETH", 68), new("snap", 1) }
        }, "80f85f058a4e65746865726d696e64cdc58365746844c684736e61700182765fb840a49ac7010c2e0a444dfeeabadbafa4856ba4a2d732acb86d20c577b3b365fdaeb0a70ce47f890cf2f9fca562a7ed784f76eb870a2c75c0f2ab476a70ccb67e92");
        yield return Case("AddCapability", new AddCapabilityMessage(new Capability("Snap", 1)), "04c684736e617001");
        yield return Case("Disconnect", new DisconnectMessage(EthDisconnectReason.TooManyPeers), "01c104");
        yield return Case("Ping", PingMessage.Instance, "02c0");
        yield return Case("Pong", PongMessage.Instance, "03c0");
        yield return Case("Packet_type_0x80", new DisconnectMessage(EthDisconnectReason.TooManyPeers), "8180c104", packetType: 0x80);

        static TestCaseData Case<T>(string name, T message, string expected, int? packetType = null) where T : P2PMessage
        {
            message.AdaptivePacketType = packetType ?? message.PacketType;
            Func<IMessageSerializationService, (byte[] Buffer, int Length)> serialize =
                serializer => SocketRlpxConnection.Serialize(serializer, message, ArrayPool<byte>.Shared);
            return new TestCaseData(serialize, expected).SetArgDisplayNames(name);
        }
    }

    [Test]
    public void Gives_a_non_empty_span_when_no_size_is_requested()
    {
        IMessageSerializationService serializer = Substitute.For<IMessageSerializationService>();
        serializer.When(static s => s.Serialize(Arg.Any<PayloadMessage>(), Arg.Any<IBufferWriter<byte>>())).Do(static call =>
        {
            IBufferWriter<byte> writer = call.Arg<IBufferWriter<byte>>();
            writer.GetSpan()[0] = 0xc0;
            writer.Advance(1);
        });

        (byte[] buffer, int length) = SocketRlpxConnection.Serialize(serializer, new PayloadMessage([]) { AdaptivePacketType = 0x10 }, new TrackingArrayPool());

        Assert.That(Convert.ToHexStringLower(buffer, 0, length), Is.EqualTo("10c0"));
    }

    /// <summary>Encrypts an authenticated frame whose header body is not a well formed RLP list.</summary>
    private static byte[] EncryptMalformedFrame(ScriptedRlpxPeer peer)
    {
        byte[] header = new byte[Frame.HeaderSize];
        header[2] = Frame.BlockSize;
        header[3] = 0xf7;
        return peer.EncryptFrame(header, new byte[Frame.BlockSize]);
    }

    /// <summary>Encrypts a packet as one frame of any size, where <see cref="ScriptedRlpxPeer.Encode"/> would split it into chunks.</summary>
    private static byte[] EncryptSingleFrame(ScriptedRlpxPeer peer, byte packetType, byte[] content)
    {
        int length = 1 + content.Length;
        byte[] payload = new byte[length + Frame.CalculatePadding(length)];
        payload[0] = packetType;
        content.CopyTo(payload, 1);
        return peer.EncryptFrame(ScriptedRlpxPeer.CreateSinglePacketHeader(length), payload);
    }

    private static byte[] Content(int length, int seed)
    {
        byte[] content = new byte[length];
        new Random(seed).NextBytes(content);
        return content;
    }

    private static Eth68ProtocolHandler CreateEthHandler(ISession session, byte version,
        IMessageSerializationService serializer, ILogManager logManager)
    {
        INodeStatsManager stats = Substitute.For<INodeStatsManager>();
        ISyncServer sync = Substitute.For<ISyncServer>();
        BlockHeader genesis = Build.A.Block.Genesis.TestObject.Header;
        sync.Genesis.Returns(genesis);
        sync.Head.Returns(genesis);
        ITxPool txPool = Substitute.For<ITxPool>();
        IGossipPolicy gossip = Substitute.For<IGossipPolicy>();
        IForkInfo forks = Substitute.For<IForkInfo>();
        ITxPoolConfig txConfig = Substitute.For<ITxPoolConfig>();
        IChainHeadSpecProvider spec = Substitute.For<IChainHeadSpecProvider>();
        return version == 68
            ? new Eth68ProtocolHandler(session, serializer, stats, sync, RunImmediatelyScheduler.Instance,
                txPool, gossip, forks, logManager, txConfig, spec)
            : new Eth69ProtocolHandler(session, serializer, stats, sync, RunImmediatelyScheduler.Instance,
                txPool, gossip, forks, logManager, txConfig, spec);
    }

    public enum FrameCorruption
    {
        HeaderMac,
        PayloadMac,
        /// <summary>The payload MAC of a frame whose header arrives in an earlier read.</summary>
        SplitFramePayloadMac,
    }

    private sealed class PayloadMessage(byte[] payload, Action? onSerialize = null) : P2PMessage
    {
        public override int PacketType => 0x10;

        public override string Protocol => "test";

        public byte[] Payload => payload;

        public Action? OnSerialize => onSerialize;
    }

    private sealed class PayloadSerializer : IMessageSerializer<PayloadMessage>
    {
        public int GetLength(PayloadMessage message) => message.Payload.Length;

        public int Serialize(Span<byte> destination, PayloadMessage message)
        {
            message.OnSerialize?.Invoke();
            message.Payload.CopyTo(destination);
            return message.Payload.Length;
        }

        public PayloadMessage Deserialize(ReadOnlySpan<byte> data) => throw new NotSupportedException();
    }

    /// <summary>Claims more content than it wrote for the first message, which then fails to encode.</summary>
    private sealed class OverclaimingSerializationService(IMessageSerializationService inner, int claimedLength) : IMessageSerializationService
    {
        private int _overclaimed;

        public void Serialize<T>(T message, IBufferWriter<byte> writer) where T : MessageBase
        {
            if (Interlocked.Exchange(ref _overclaimed, 1) == 1)
            {
                inner.Serialize(message, writer);
                return;
            }

            writer.GetSpan(1);
            writer.Advance(claimedLength);
        }

        public ArrayPoolSpan<byte> Serialize<T>(T message) where T : MessageBase => inner.Serialize(message);

        public T Deserialize<T>(ArraySegment<byte> bytes) where T : MessageBase => inner.Deserialize<T>(bytes);

        public T Deserialize<T>(ZeroPacket packet) where T : MessageBase => inner.Deserialize<T>(packet);
    }

    /// <summary>Rents from the shared memory pool and counts the rentals.</summary>
    private sealed class CountingMemoryPool : MemoryPool<byte>
    {
        private int _rentals;

        public int Rentals => Volatile.Read(ref _rentals);

        public override int MaxBufferSize => Shared.MaxBufferSize;

        public override IMemoryOwner<byte> Rent(int minBufferSize = -1)
        {
            Interlocked.Increment(ref _rentals);
            return Shared.Rent(minBufferSize);
        }

        protected override void Dispose(bool disposing)
        {
        }
    }

    /// <summary>A connection on an in-memory socket, its scripted peer, and a session that records what it is given.</summary>
    private sealed class ConnectionUnderTest : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = new(Timeout);
        private readonly HandshakeRole _role;
        private readonly bool _ownsThreads;
        private bool _stopped;

        private ConnectionUnderTest(
            HandshakeRole role,
            bool privileged,
            int maxReceiveLength,
            TimeSpan sendLatency,
            TimeSpan? readTimeout,
            long? maxQueuedReceiveBytes,
            Func<ValueTask>? beforeDecoding,
            Action? afterDecoding,
            Action<ZeroPacket>? onReceive,
            int overclaimedLength,
            Func<SocketRlpxConnection, ISession>? createSession,
            ILogManager logManager,
            RlpxProcessingThreads? threads = null)
        {
            _role = role;
            (EncryptionSecrets initiator, EncryptionSecrets recipient) = NetTestVectors.GetSecretsPair();
            (EncryptionSecrets local, EncryptionSecrets remote) = role == HandshakeRole.Initiator ? (initiator, recipient) : (recipient, initiator);
            (Socket, InMemoryRlpxSocket peerSocket) = InMemoryRlpxSocket.CreatePair();
            Socket.MaxReceiveLength = maxReceiveLength;
            Peer = new ScriptedRlpxPeer(peerSocket, remote);
            Handshake = new FakeHandshakeService(local, TestItem.PublicKeyB);
            _ownsThreads = threads is null;
            Threads = threads ?? new RlpxProcessingThreads(1, LimboLogs.Instance.GetClassLogger<SocketRlpxConnectionTests>());
            IMessageSerializationService serializationService = new MessageSerializationService(SerializerInfo.Create(new PayloadSerializer()),
                SerializerInfo.Create(new StatusMessageSerializer()), SerializerInfo.Create(new StatusMessageSerializer69()));
            Connection = new SocketRlpxConnection(
                Socket,
                role,
                Handshake,
                overclaimedLength > 0 ? new OverclaimingSerializationService(serializationService, overclaimedLength) : serializationService,
                Threads.Next(),
                logManager,
                sendLatency,
                Frame.DefaultMaxInboundFrameSize,
                Pool,
                ReceivePool)
            {
                ReadTimeout = readTimeout ?? SocketRlpxConnection.DefaultReadTimeout,
                MaxQueuedReceiveBytes = maxQueuedReceiveBytes ?? SocketRlpxConnection.DefaultMaxQueuedReceiveBytes,
                BeforeDecoding = beforeDecoding,
                AfterDecoding = afterDecoding
            };

            if (createSession is not null)
            {
                Session = createSession(Connection);
                Session.Initialized += (_, _) => Initialized.TrySetResult();
                return;
            }

            Session = Substitute.For<ISession>();
            Session.Node.Returns(new Node(TestItem.PublicKeyB, "127.0.0.1", 30303, isStatic: privileged));
            Session.RemoteNodeId.Returns(TestItem.PublicKeyB);
            Session.InboundReceipts.Returns(new PacketReceiptTracker());
            Session.When(static s => s.ReceiveMessage(Arg.Any<ZeroPacket>())).Do(call =>
            {
                ZeroPacket packet = call.Arg<ZeroPacket>();
                onReceive?.Invoke(packet);
                Packets.Enqueue((packet.PacketType, packet.Content.ToArray()));
                Events.Enqueue($"receive {packet.PacketType}");
            });
            Session.When(static s => s.InitiateDisconnect(Arg.Any<DisconnectReason>(), Arg.Any<string>()))
                .Do(call => Events.Enqueue($"disconnect {call.ArgAt<DisconnectReason>(0)}"));
            Session.When(static s => s.Init(Arg.Any<byte>(), Arg.Any<IPacketSender>())).Do(_ => Initialized.TrySetResult());
        }

        public SocketRlpxConnection Connection { get; }

        public InMemoryRlpxSocket Socket { get; }

        public ScriptedRlpxPeer Peer { get; }

        public FakeHandshakeService Handshake { get; }

        public ISession Session { get; }

        public RlpxProcessingThreads Threads { get; }

        public TrackingArrayPool Pool { get; } = new();

        public CountingMemoryPool ReceivePool { get; } = new();

        public ConcurrentQueue<string> Events { get; } = new();

        public ConcurrentQueue<(byte, byte[])> Packets { get; } = new();

        public TaskCompletionSource Initialized { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CancellationToken Cancellation => _cancellation.Token;

        public static ConnectionUnderTest Create(
            HandshakeRole role = HandshakeRole.Recipient,
            bool privileged = false,
            int maxReceiveLength = int.MaxValue,
            TimeSpan sendLatency = default,
            TimeSpan? readTimeout = null,
            long? maxQueuedReceiveBytes = null,
            Func<ValueTask>? beforeDecoding = null,
            Action<ZeroPacket>? onReceive = null,
            ILogManager? logManager = null)
            => new(role, privileged, maxReceiveLength, sendLatency, readTimeout, maxQueuedReceiveBytes, beforeDecoding, afterDecoding: null, onReceive, overclaimedLength: 0, createSession: null, logManager ?? LimboLogs.Instance);

        /// <summary>Starts the connection and completes the handshake as the peer.</summary>
        /// <param name="createSession">Creates the session instead of one that records what it is given.</param>
        public static async Task<ConnectionUnderTest> StartAsync(
            bool privileged = false,
            int maxReceiveLength = int.MaxValue,
            TimeSpan sendLatency = default,
            TimeSpan? readTimeout = null,
            long? maxQueuedReceiveBytes = null,
            Func<ValueTask>? beforeDecoding = null,
            Action? afterDecoding = null,
            Action<ZeroPacket>? onReceive = null,
            int overclaimedLength = 0,
            Func<SocketRlpxConnection, ISession>? createSession = null,
            RlpxProcessingThreads? threads = null)
        {
            ConnectionUnderTest test = new(HandshakeRole.Recipient, privileged, maxReceiveLength, sendLatency, readTimeout, maxQueuedReceiveBytes, beforeDecoding, afterDecoding, onReceive, overclaimedLength, createSession, LimboLogs.Instance, threads);
            test.Start();
            await test.Peer.SendAsync(FakeHandshakeService.Message);
            await test.Peer.ReceiveHandshakeAsync(test.Cancellation);
            await test.Initialized.Task.WaitAsync(Timeout);
            return test;
        }

        public void Start() => Connection.Start(Session);

        public int Enqueue(byte[] content) => Connection.Enqueue(new PayloadMessage(content) { AdaptivePacketType = 0x10 });

        public async Task WaitForEventsAsync(int count)
        {
            while (Events.Count < count)
            {
                await Task.Delay(5, Cancellation);
            }
        }

        /// <summary>Closes the connection and waits for its loops and processing thread to finish.</summary>
        public async Task StopAsync()
        {
            if (_stopped)
            {
                return;
            }

            _stopped = true;
            await Connection.DisconnectAsync();
            await Connection.Completion.WaitAsync(Timeout);
            if (_ownsThreads) await Threads.StopAsync().WaitAsync(Timeout);
            Peer.Socket.Close();
        }

        public async Task StopAndAssertBuffersReturnedAsync()
        {
            await StopAsync();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Pool.Outstanding, Is.Empty, "every rented buffer is returned");
                Assert.That(Pool.DoubleReturns, Is.Zero, "no buffer is returned twice");
            }
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            _cancellation.Dispose();
        }
    }
}
