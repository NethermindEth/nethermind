// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using DotNetty.Transport.Channels;
using Nethermind.Logging;
using Nethermind.Network.P2P.ProtocolHandlers;

namespace Nethermind.Network.Rlpx;

/// <summary>
/// A connection over a DotNetty channel.
/// </summary>
internal sealed class NettyRlpxConnection : IRlpxConnection
{
    private readonly IChannel _channel;
    private readonly ILogManager _logManager;
    private long _writableTransitions;

    public NettyRlpxConnection(IChannel channel, ILogManager logManager)
    {
        _channel = channel;
        _logManager = logManager;
        // First in the pipeline, so it sees every writability change whatever the handlers added after it forward.
        channel.Pipeline.AddFirst(new WritabilityCounter(this));
    }

    public bool IsWritable => _channel.IsWritable;

    public long WritableTransitions => Volatile.Read(ref _writableTransitions);

    public void EnableSnappy()
    {
        // since groups were used, we are on a different thread
        _channel.Pipeline.Get<ZeroNettyP2PHandler>()?.EnableSnappy();
        ZeroPacketSplitter splitter = _channel.Pipeline.Get<ZeroPacketSplitter>()
            ?? throw new InvalidOperationException("Cannot enable Snappy without the outbound ZeroPacketSplitter.");
        splitter.EnableSnappy(_logManager);
    }

    public Task DisconnectAsync() => _channel.DisconnectAsync();

    private sealed class WritabilityCounter(NettyRlpxConnection connection) : ChannelHandlerAdapter
    {
        public override void ChannelWritabilityChanged(IChannelHandlerContext context)
        {
            if (context.Channel.IsWritable) Interlocked.Increment(ref connection._writableTransitions);
            context.FireChannelWritabilityChanged();
        }
    }
}
