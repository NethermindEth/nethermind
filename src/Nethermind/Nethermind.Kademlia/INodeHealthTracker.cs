// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Kademlia;

public interface INodeHealthTracker<TNode>
{
    void OnIncomingMessageFrom(TNode sender);

    /// <summary>
    /// Records a node at an endpoint that the node itself or the operator vouched for, such as a signed record.
    /// </summary>
    /// <remarks>Unlike <see cref="OnIncomingMessageFrom"/>, this replaces a stored endpoint without checking it first.</remarks>
    void OnEndpointConfirmed(TNode node) => OnIncomingMessageFrom(node);
    void OnRequestFailed(TNode node);
}
