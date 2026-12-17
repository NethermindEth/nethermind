// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Kademlia;

namespace Nethermind.Network.Discovery.Discv4;

/// <summary>
/// The result of a discovery request: either the peer's response, or nothing when the request timed out.
/// </summary>
/// <remarks>
/// Replaces exception-based timeout signalling on the request hot path. A timed-out request yields
/// <see cref="None"/> instead of throwing; genuine cancellation still surfaces as an exception.
/// Carries the admission verdict recorded when a bonding pong was received, so the outbound
/// publish gate can consume the decision of the ping that produced this response rather than a
/// session-wide value that a later bond may have overwritten.
/// </remarks>
/// <typeparam name="T">The response message type.</typeparam>
public readonly struct DiscoveryResponse<T>
{
    private DiscoveryResponse(T value, BucketAddResult? admissionVerdict)
    {
        HasResponse = true;
        Value = value;
        AdmissionVerdict = admissionVerdict;
    }

    /// <summary>Whether a response was received. When <see langword="false"/> the request timed out.</summary>
    public bool HasResponse { get; }

    /// <summary>
    /// The response message. Only meaningful when <see cref="HasResponse"/> is <see langword="true"/>;
    /// otherwise it is <see cref="default"/>.
    /// </summary>
    public T Value { get; }

    /// <summary>
    /// The admission verdict recorded when a bonding pong was received, when this response is the
    /// result of a bonded ping; otherwise <see langword="null"/>.
    /// </summary>
    public BucketAddResult? AdmissionVerdict { get; }

    /// <summary>Whether the request was not sent, for example because the outbound queue did not free a slot before the timeout.</summary>
    /// <remarks>A request that was not sent says nothing about the peer, so it does not count as a failed request.</remarks>
    public bool NotSent { get; private init; }

    /// <summary>A no-response result, representing a timed-out request.</summary>
    public static DiscoveryResponse<T> None => default;

    /// <summary>A no-response result, representing a request that was not sent.</summary>
    public static DiscoveryResponse<T> Unsent => new() { NotSent = true };

    /// <summary>Creates a result carrying a received response, with no carried admission verdict.</summary>
    public static DiscoveryResponse<T> From(T value) => new(value, null);

    /// <summary>Creates a result carrying a received response and its admission verdict.</summary>
    public static DiscoveryResponse<T> From(T value, BucketAddResult? admissionVerdict) => new(value, admissionVerdict);
}
