// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.JsonRpc.Modules.Subscribe;

/// <summary>Registers preconstructed subscriptions with the node's subscription lifecycle.</summary>
public interface ISubscriptionRegistration
{
    /// <summary>Registers a subscription, enforcing the node and connection limits, and returns its identifier.</summary>
    string AddSubscription(Subscription subscription);

    /// <summary>Removes a subscription owned by the client and returns whether it was found.</summary>
    bool RemoveSubscription(IJsonRpcDuplexClient client, string subscriptionId);
}
