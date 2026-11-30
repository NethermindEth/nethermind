// SPDX-FileCopyrightText: 2024 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Trie;
using Nethermind.Trie.Pruning;

namespace Nethermind.Core.Test.Pruning;

public static class IFullTrieStoreExtensions
{
    // Small utility to not having to double wrap
    public static ICommitter BeginStateBlockCommit(this ITrieStore trieStore, ulong blockNumber, TrieNode? root, WriteFlags writeFlags = WriteFlags.None)
    {
        IBlockCommitter blockCommitter = trieStore.BeginBlockCommit(blockNumber);
        ICommitter stateTreeCommitter = trieStore.GetTrieStore(null).BeginCommit(root, writeFlags: writeFlags);
        return new CommitterWithBlockCommitter(blockCommitter, stateTreeCommitter);
    }

    public static ICommitter BeginStateBlockCommit(this ITrieStore trieStore, int blockNumber, TrieNode? root, WriteFlags writeFlags = WriteFlags.None)
        => BeginStateBlockCommit(trieStore, (ulong)blockNumber, root, writeFlags);

    public static IBlockCommitter BeginBlockCommit(this ITrieStore trieStore, int blockNumber)
        => trieStore.BeginBlockCommit((ulong)blockNumber);

    public static void CommitPatriciaTrie(this ITrieStore trieStore, ulong blockNumber, PatriciaTree patriciaTree)
    {
        using (trieStore.BeginBlockCommit(blockNumber)) { patriciaTree.Commit(); }
    }

    private class CommitterWithBlockCommitter(IBlockCommitter blockCommitter, ICommitter baseCommitter) : ICommitter
    {
        public void Dispose()
        {
            baseCommitter.Dispose();
            blockCommitter.Dispose();
        }

        public TrieNode CommitNode(ref TreePath path, TrieNode node) => baseCommitter.CommitNode(ref path, node);
    }
}
