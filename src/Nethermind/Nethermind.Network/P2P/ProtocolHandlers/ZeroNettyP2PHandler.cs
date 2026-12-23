// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Diagnostics;
using DotNetty.Buffers;
using DotNetty.Common.Utilities;
using DotNetty.Transport.Channels;
using Nethermind.Core.Exceptions;
using Nethermind.Logging;
using Nethermind.Network.Rlpx;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Stats.Model;

namespace Nethermind.Network.P2P.ProtocolHandlers;

public class ZeroNettyP2PHandler(ISession session, ILogManager logManager) : SimpleChannelInboundHandler<NettyBufferPacket>
{
    private const int MaxRetainedOutputCapacity = 64 * 1024;
    private NettyBufferPacket? _outputPacket;
    private bool _stopped;
    private int _privilegedRlpViolations;
    private readonly ISession _session = session ?? throw new ArgumentNullException(nameof(session));
    private readonly ILogger _logger = logManager?.GetClassLogger<ZeroNettyP2PHandler>() ?? throw new ArgumentNullException(nameof(logManager));
    private readonly SnappyOutputWriter _snappyOutputWriter = new();

    public bool SnappyEnabled { get; private set; }

    public override void ChannelRegistered(IChannelHandlerContext context)
    {
        if (_logger.IsDebug) _logger.Debug($"Registering {nameof(ZeroNettyP2PHandler)}");
        base.ChannelRegistered(context);
    }

    protected override void ChannelRead0(IChannelHandlerContext ctx, NettyBufferPacket input)
    {
        PacketReceiptTracker receipts = _session.InboundReceipts;
        try
        {
            ReceivePacket(ctx, input);
        }
        finally
        {
            receipts.Complete(input.ReceiptSequence);
        }
    }

    private void ReceivePacket(IChannelHandlerContext ctx, NettyBufferPacket input)
    {
        IByteBuffer content = input.Buffer;
        int readableBytes = content.ReadableBytes;
        if (!SnappyDecoder.IsWithinSizeLimit(readableBytes))
        {
            _session.InitiateDisconnect(DisconnectReason.BreachOfProtocol, "Max message size exceeded");
            return;
        }
        if (SnappyEnabled)
        {
            ReadOnlyMemory<byte> snappyInput = content.Array.AsMemory(content.ArrayOffset + content.ReaderIndex, readableBytes);
            if (SnappyDecoder.IsUncompressedDisconnect(input.PacketType, snappyInput.Span))
            {
                ReceiveMessage(ctx, input);
                return;
            }

            int uncompressedLength;
            try
            {
                if (!SnappyDecoder.TryGetUncompressedLength(snappyInput, out uncompressedLength, _logger))
                {
                    _session.InitiateDisconnect(DisconnectReason.BreachOfProtocol, "Max message size exceeded");
                    return;
                }
            }
            catch (InvalidFrameException exception)
            {
                throw exception.ToCorruptedFrameException();
            }

            if (_session.TryRejectMessage(input.PacketType, uncompressedLength))
            {
                return;
            }

            if (readableBytes > SnappyParameters.MaxSnappyLength / 4)
            {
                if (_logger.IsTrace) _logger.Trace($"Big Snappy message of length {readableBytes}");
            }
            else
            {
                if (_logger.IsTrace) _logger.Trace($"Uncompressing with Snappy a message of length {readableBytes}");
            }

            NettyBufferPacket outputPacket = TakeOutputPacket(ctx, uncompressedLength);
            IByteBuffer output = outputPacket.Buffer;

            try
            {
                _snappyOutputWriter.Buffer = output;
                SnappyDecoder.Decompress(snappyInput, _snappyOutputWriter, _logger);
                Debug.Assert(output.ReadableBytes == uncompressedLength, "Validated Snappy output must match its declared length.");
            }
            catch (InvalidFrameException exception)
            {
                output.SafeRelease();
                throw exception.ToCorruptedFrameException();
            }
            catch (Exception)
            {
                output.SafeRelease();
                throw;
            }
            finally
            {
                _snappyOutputWriter.Buffer = null;
            }

            content.SkipBytes(readableBytes);
            try
            {
                outputPacket.Protocol = null;
                outputPacket.PacketType = input.PacketType;
                outputPacket.ReceiptSequence = input.ReceiptSequence;
                outputPacket.ReceivedAt = input.ReceivedAt;
                ReceiveMessage(ctx, outputPacket);
            }
            finally
            {
                // A retained downstream reference prevents reuse, including after a consumer throws.
                // Consumers must retain the buffer for aliases that escape ReceiveMessage. Span-backed RLP
                // readers copy transaction pre-hash bytes, so those transactions do not alias this buffer.
                if (!_stopped && _outputPacket is null && output.ReferenceCount == 1 && output.Capacity <= MaxRetainedOutputCapacity)
                    _outputPacket = outputPacket;
                else
                    outputPacket.SafeRelease();
            }
        }
        else
        {
            ReceiveMessage(ctx, input);
        }
    }

    private void ReceiveMessage(IChannelHandlerContext context, ZeroPacket packet)
    {
        try
        {
            _session.ReceiveMessage(packet);
        }
        catch (RlpReaderException exception) when (exception is not IInternalNethermindException)
        {
            if (!_session.IsClosing)
            {
                ExceptionCaught(context, exception);
            }
        }
    }

    private NettyBufferPacket TakeOutputPacket(IChannelHandlerContext context, int length)
    {
        NettyBufferPacket? packet = _outputPacket;
        if (packet is not null && length <= MaxRetainedOutputCapacity)
        {
            _outputPacket = null;
            IByteBuffer buffer = packet.Buffer;
            if (buffer.Capacity >= length)
            {
                buffer.Clear().MarkReaderIndex().MarkWriterIndex();
                return packet;
            }
            packet.SafeRelease();
        }
        return new NettyBufferPacket(context.Allocator.Buffer(length));
    }

    public override void ChannelInactive(IChannelHandlerContext context)
    {
        ReleaseOutputPacket();
        base.ChannelInactive(context);
    }

    public override void HandlerRemoved(IChannelHandlerContext context)
    {
        ReleaseOutputPacket();
        base.HandlerRemoved(context);
    }

    private void ReleaseOutputPacket()
    {
        _session.InboundReceipts.Close();
        _stopped = true;
        NettyBufferPacket? packet = _outputPacket;
        _outputPacket = null;
        packet?.SafeRelease();
    }

    public override void ExceptionCaught(IChannelHandlerContext context, Exception exception)
    {
        if (!RlpxErrorHandler.TryHandle(_session, exception, _logger, ref _privilegedRlpViolations))
        {
            base.ExceptionCaught(context, exception);
        }
    }

    public void EnableSnappy() => SnappyEnabled = true;

    private sealed class SnappyOutputWriter : IBufferWriter<byte>
    {
        public IByteBuffer? Buffer { get; set; }

        public void Advance(int count) => Buffer!.SetWriterIndex(Buffer.WriterIndex + count);

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            IByteBuffer buffer = Buffer!;
            buffer.EnsureWritable(Math.Max(1, sizeHint));
            return buffer.Array.AsMemory(buffer.ArrayOffset + buffer.WriterIndex, buffer.WritableBytes);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
    }
}
