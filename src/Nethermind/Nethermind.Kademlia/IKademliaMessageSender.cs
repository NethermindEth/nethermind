// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Kademlia;

/// <summary>
/// Sends protocol-specific Kademlia requests for the core table.
/// </summary>
/// <typeparam name="TKey">The protocol-specific lookup key type.</typeparam>
/// <typeparam name="TNode">The protocol-specific node/contact type.</typeparam>
public interface IKademliaMessageSender<TKey, TNode>
{
    /// <summary>
    /// Sends a liveness probe to <paramref name="receiver"/>.
    /// </summary>
    /// <returns><see langword="true"/> when the receiver answered; <see langword="false"/> when it did not.</returns>
    /// <remarks>
    /// Throw <see cref="TimeoutException"/> when the probe cannot complete, for example when the request is not sent.
    /// Callers treat it and <see cref="OperationCanceledException"/> as no result, and any other exception as a missed answer.
    /// </remarks>
    Task<bool> Ping(TNode receiver, CancellationToken token);

    /// <summary>
    /// Sends a refresh liveness probe to <paramref name="receiver"/>.
    /// </summary>
    /// <remarks>
    /// The refresh tracker accounts for this probe's timeout against its own registration, so the
    /// probe must not produce the generic by-hash failure charge: the charging registration may have
    /// been superseded while the probe was in flight. Senders whose <see cref="Ping"/> charges timed-out
    /// probes must override this to suppress that charge; the default delegates to <see cref="Ping"/>.
    /// </remarks>
    Task<bool> PingForRefresh(TNode receiver, CancellationToken token) => Ping(receiver, token);

    /// <summary>
    /// Requests neighbours closest to <paramref name="target"/> from <paramref name="receiver"/>.
    /// </summary>
    Task<TNode[]?> FindNeighbours(TNode receiver, TKey target, CancellationToken token);
}
