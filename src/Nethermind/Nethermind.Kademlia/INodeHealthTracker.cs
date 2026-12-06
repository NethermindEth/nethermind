// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

namespace Nethermind.Kademlia;

public interface INodeHealthTracker<TNode>
{
    /// <returns>The routing-table verdict for <paramref name="sender"/>.</returns>
    BucketAddResult OnIncomingMessageFrom(TNode sender);
    void OnRequestFailed(TNode node);
}
