// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Network.Discovery.Discv4.Kademlia.Handlers;

internal interface ITaskCompleter<T> : IMessageHandler
{
    TaskCompletionSource<DiscoveryResponse<T>> TaskCompletionSource { get; }

    /// <summary>Completes the request when its response timeout expires.</summary>
    void CompleteOnTimeout() => TaskCompletionSource.TrySetResult(DiscoveryResponse<T>.None);
}
