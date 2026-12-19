// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;

internal interface ITaskCompleter<T> : IMessageHandler
{
    TaskCompletionSource<DiscoveryResponse<T>> TaskCompletionSource { get; }

    /// <summary>Attempts to complete the pending request with the given response unless another path already settled it.</summary>
    /// <param name="response">The response to complete with.</param>
    /// <returns>Whether this call settled the pending request.</returns>
    bool TryComplete(DiscoveryResponse<T> response) => TaskCompletionSource.TrySetResult(response);
}
