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
    private const int Pending = 0;
    private const int Settled = 1;

    private int _state;

    public TaskCompletionSource<DiscoveryResponse<PongMsg>> TaskCompletionSource { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Atomically reserves this pending bond for the matching pong before liveness is recorded.</summary>
    /// <param name="pong">The pong to match against this ping.</param>
    /// <returns>Whether this handler was pending, matched the pong, and is now reserved for completion.</returns>
    /// <remarks>
    /// First claim wins: timeout, cancellation, generic completion, and any other pong fail once this
    /// succeeds, so the caller must complete the bond with <see cref="CompleteClaimed"/>. A pong that
    /// fails to claim leaves the bond untouched for another matching waiter.
    /// </remarks>
    public bool TryClaim(PongMsg pong) =>
        Matches(pong)
        && Interlocked.CompareExchange(ref _state, Settled, Pending) == Pending;

    /// <summary>Completes a bond reserved by <see cref="TryClaim"/>, carrying its admission verdict.</summary>
    /// <param name="pong">The pong that claimed the bond.</param>
    /// <param name="admissionVerdict">The routing-table verdict to carry on the completed response.</param>
    public void CompleteClaimed(PongMsg pong, BucketAddResult? admissionVerdict) =>
        TaskCompletionSource.TrySetResult(DiscoveryResponse<PongMsg>.From(pong, admissionVerdict));

    /// <summary>Completes this bond with the given message, carrying the admission verdict when it is this ping's pong.</summary>
    /// <param name="msg">The incoming message matched against this ping.</param>
    /// <param name="admissionVerdict">The routing-table verdict to carry on the completed response.</param>
    /// <returns>
    /// Whether this handler completed. <see langword="false"/> when the message is not this bond's pong or the bond
    /// already ended, in which case no other pending bond is touched.
    /// </returns>
    public bool Complete(DiscoveryMsg msg, BucketAddResult? admissionVerdict)
    {
        if (msg is not PongMsg pong || !TryClaim(pong)) return false;

        CompleteClaimed(pong, admissionVerdict);
        return true;
    }

    /// <inheritdoc/>
    /// <remarks>Coordinates with <see cref="TryClaim"/> so exactly one of a matching pong, timeout, or cancellation settles the bond.</remarks>
    public bool TryComplete(DiscoveryResponse<PongMsg> response)
    {
        if (Interlocked.CompareExchange(ref _state, Settled, Pending) != Pending) return false;

        return TaskCompletionSource.TrySetResult(response);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Generic dispatch carries no admission verdict, so a bond completed this way fails the publish gate closed.
    /// The adapter completes pongs through <see cref="TryClaim"/> and <see cref="CompleteClaimed"/> instead, with the verdict it recorded.
    /// </remarks>
    public bool Handle(DiscoveryMsg msg) => Complete(msg, admissionVerdict: null);

    /// <summary>Checks whether a message is the awaited pong without claiming the pending bond.</summary>
    /// <param name="msg">The incoming message to check.</param>
    /// <returns>Whether the bond is pending and the message echoes this ping from the pinged endpoint.</returns>
    public bool Matches(DiscoveryMsg msg) =>
        Volatile.Read(ref _state) == Pending
        && msg is PongMsg pong
        && ping.Mdc is { } expected
        && pong.PingMdc == expected
        && ping.FarAddress is { } pinged
        && pinged.Equals(pong.FarAddress);
}
