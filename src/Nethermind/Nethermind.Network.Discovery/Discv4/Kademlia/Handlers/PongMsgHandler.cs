// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Kademlia;
using Nethermind.Network.Discovery.Discv4.Messages;

namespace Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;

/// <summary>Completes a pending ping with the pong that echoes it from the pinged endpoint.</summary>
/// <remarks>A pong from any other endpoint proves nothing about the pinged one and is left unmatched,
/// so it can neither bond that endpoint nor preempt the genuine reply. The admission verdict travels
/// on the response of the bond whose ping the pong echoes, keeping the decision with the ping that
/// produced the waiter even if a later bond overwrites any peer-wide record.</remarks>
public sealed class PongMsgHandler(PingMsg ping) : ITaskCompleter<PongMsg>
{
    public TaskCompletionSource<DiscoveryResponse<PongMsg>> TaskCompletionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes this bond with the given message, carrying the admission verdict when it is this ping's pong.</summary>
    /// <param name="msg">The incoming message matched against this ping.</param>
    /// <param name="admissionVerdict">The routing-table verdict to carry on the completed response.</param>
    /// <returns>
    /// Whether this handler completed. <see langword="false"/> when the message is not this bond's pong or the bond
    /// already ended, in which case no other pending bond is touched.
    /// </returns>
    public bool Complete(DiscoveryMsg msg, BucketAddResult? admissionVerdict) =>
        Matches(msg)
        && TaskCompletionSource.TrySetResult(DiscoveryResponse<PongMsg>.From((PongMsg)msg, admissionVerdict));

    /// <inheritdoc/>
    /// <remarks>
    /// Generic dispatch carries no admission verdict, so a bond completed this way fails the publish gate closed.
    /// The adapter completes pongs through <see cref="Complete"/> instead, with the verdict it recorded.
    /// </remarks>
    public bool Handle(DiscoveryMsg msg) => Complete(msg, admissionVerdict: null);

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
