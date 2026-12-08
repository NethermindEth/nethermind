// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Discv4.Messages;

namespace Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;

/// <summary>Completes a pending ping with the pong that echoes it from the pinged endpoint.</summary>
/// <remarks>A pong from any other endpoint proves nothing about the pinged one and is left unmatched,
/// so it can neither bond that endpoint nor preempt the genuine reply. The admission verdict recorded
/// when the matched pong arrives travels on the response, keeping the decision with the ping that
/// produced the waiter even if a later bond overwrites any peer-wide record.</remarks>
public sealed class PongMsgHandler(PingMsg ping) : ITaskCompleter<PongMsg>
{
    public TaskCompletionSource<DiscoveryResponse<PongMsg>> TaskCompletionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The admission verdict recorded for this pong, carried onto the matched response before the waiter wakes.</summary>
    public BucketAddResult? AdmissionVerdict { get; set; }

    public bool Handle(DiscoveryMsg msg) =>
        Matches(msg)
        && TaskCompletionSource.TrySetResult(DiscoveryResponse<PongMsg>.From((PongMsg)msg, AdmissionVerdict));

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
