// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Network.Discovery.Discv4.Messages;

namespace Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;

/// <summary>Completes a pending ping with the pong that echoes it from the pinged endpoint.</summary>
/// <remarks>A pong from any other endpoint proves nothing about the pinged one and is left unmatched,
/// so it can neither bond that endpoint nor preempt the genuine reply.</remarks>
public sealed class PongMsgHandler(PingMsg ping) : ITaskCompleter<PongMsg>
{
    public TaskCompletionSource<DiscoveryResponse<PongMsg>> TaskCompletionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Handle(DiscoveryMsg msg) =>
        Matches(msg)
        && TaskCompletionSource.TrySetResult(DiscoveryResponse<PongMsg>.From((PongMsg)msg));

    /// <summary>Checks whether a message is the awaited pong without completing the pending bond.</summary>
    /// <param name="msg">The incoming message to check.</param>
    /// <returns>Whether the message echoes this ping from the pinged endpoint.</returns>
    public bool Matches(DiscoveryMsg msg) =>
        !TaskCompletionSource.Task.IsCompleted
        && msg is PongMsg pong
        && ping.Mdc is { } expected
        && pong.PingMdc == expected
        && ping.FarAddress is { } pinged
        && pinged.Equals(pong.FarAddress);
}
