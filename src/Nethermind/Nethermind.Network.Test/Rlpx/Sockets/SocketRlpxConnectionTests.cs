// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Logging;
using Nethermind.Network.P2P;
using Nethermind.Network.P2P.Messages;
using Nethermind.Network.Rlpx;
using Nethermind.Network.Rlpx.Handshake;
using Nethermind.Network.Rlpx.Sockets;
using Nethermind.Stats.Model;
using NSubstitute;
using NUnit.Framework;
using Snappier;
using static Nethermind.Network.Rlpx.FrameEncoder;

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

    [TestCase(SocketRlpxConnection.MaxHandshakeLength, true)]
    [TestCase(SocketRlpxConnection.MaxHandshakeLength + 1, false)]
    public async Task Takes_a_handshake_message_up_to_the_size_limit(int length, bool accepted)
    {
        await using ConnectionUnderTest test = ConnectionUnderTest.Create();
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
    public async Task Handles_an_error_raised_by_a_packet_before_the_next_packet()
    {
        TaskCompletionSource held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ConnectionUnderTest test = await ConnectionUnderTest.StartAsync(onReceive: packet =>
        {
            // Holds the processing thread, so that the next two packets wait in its queue.
            if (packet.PacketType == 0x20) held.Task.Wait();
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
            .. test.Peer.Encode(0x21, invalidSnappy, EncodingMode.Framed),
            .. test.Peer.Encode(0x22, last, EncodingMode.Snappy)]);
        Assert.That(() => test.Connection.QueuedReceiveBytes, Is.EqualTo(queuedBytes).After(5000, 10), "the next two packets are queued");
        held.SetResult();
        await test.WaitForEventsAsync(3);

        Assert.That(test.Events, Is.EqualTo(new[] { "receive 32", "disconnect Exception", "receive 34" }));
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

        Assert.That(queued, Is.EqualTo(30), "unlike DotNetty, which charges a delayed packet once its write starts");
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

        // Three sends leave less than the low watermark unsent, but the packet is still incomplete, as DotNetty counts it.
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
            Assert.That(length, Is.EqualTo(content.Length + 1), "as on DotNetty, the packet counts as sent");
            Assert.That(Metrics.P2PMessagesDropped, Is.EqualTo(dropped), "a packet that counts as sent is not counted as dropped");
        }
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
            Action<ZeroPacket>? onReceive)
        {
            _role = role;
            (EncryptionSecrets initiator, EncryptionSecrets recipient) = NetTestVectors.GetSecretsPair();
            (EncryptionSecrets local, EncryptionSecrets remote) = role == HandshakeRole.Initiator ? (initiator, recipient) : (recipient, initiator);
            (Socket, InMemoryRlpxSocket peerSocket) = InMemoryRlpxSocket.CreatePair();
            Socket.MaxReceiveLength = maxReceiveLength;
            Peer = new ScriptedRlpxPeer(peerSocket, remote);
            Handshake = new FakeHandshakeService(local, TestItem.PublicKeyB);
            Threads = new RlpxProcessingThreads(1, LimboLogs.Instance.GetClassLogger<SocketRlpxConnectionTests>());
            Connection = new SocketRlpxConnection(
                Socket,
                role,
                Handshake,
                new MessageSerializationService(SerializerInfo.Create(new PayloadSerializer())),
                Threads.Next(),
                LimboLogs.Instance,
                sendLatency,
                ZeroFrameDecoder.DefaultMaxInboundFrameSize,
                Pool,
                ReceivePool)
            {
                ReadTimeout = readTimeout ?? SocketRlpxConnection.DefaultReadTimeout,
                MaxQueuedReceiveBytes = maxQueuedReceiveBytes ?? SocketRlpxConnection.DefaultMaxQueuedReceiveBytes,
                BeforeDecoding = beforeDecoding,
                AfterDecoding = afterDecoding
            };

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
            Action<ZeroPacket>? onReceive = null)
            => new(role, privileged, maxReceiveLength, sendLatency, readTimeout, maxQueuedReceiveBytes, beforeDecoding, afterDecoding: null, onReceive);

        /// <summary>Starts the connection and completes the handshake as the peer.</summary>
        public static async Task<ConnectionUnderTest> StartAsync(
            bool privileged = false,
            int maxReceiveLength = int.MaxValue,
            TimeSpan sendLatency = default,
            TimeSpan? readTimeout = null,
            long? maxQueuedReceiveBytes = null,
            Func<ValueTask>? beforeDecoding = null,
            Action? afterDecoding = null,
            Action<ZeroPacket>? onReceive = null)
        {
            ConnectionUnderTest test = new(HandshakeRole.Recipient, privileged, maxReceiveLength, sendLatency, readTimeout, maxQueuedReceiveBytes, beforeDecoding, afterDecoding, onReceive);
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
            await Threads.StopAsync().WaitAsync(Timeout);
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
