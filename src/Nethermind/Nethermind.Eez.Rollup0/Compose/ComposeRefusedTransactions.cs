// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Google.Protobuf;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Core.Caching;
using Nethermind.Core.Crypto;
using Nethermind.TxPool;
using Nethermind.TxPool.Filters;

namespace Nethermind.Eez.Compose;

internal sealed class ComposeRefusedTransactions(IBlockTree blockTree) : IIncomingTxFilter
{
    internal const ulong RefusedBlocks = 64;

    private static readonly AcceptTxResult TemporarilyRefused = new("The Rollup0 sequencer temporarily refused this transaction.");
    private readonly LruCache<ValueHash256, ulong> _refused = new(65_536, nameof(ComposeRefusedTransactions));
    private ulong Head => blockTree.Head?.Number ?? 0;

    public bool CanInclude(MempoolTransaction transaction) =>
        transaction.Hash is not { } hash || !_refused.TryGet(hash.ValueHash256, out ulong until) || Head >= until;

    public AcceptTxResult Accept(MempoolTransaction transaction, ref TxFilteringState state, TxHandlingOptions txHandlingOptions) =>
        CanInclude(transaction) ? AcceptTxResult.Accepted : TemporarilyRefused;

    public void Apply(SubmitReply reply, Block block, ITxPool pool)
    {
        if (reply is not { OutcomeCase: SubmitReply.OutcomeOneofCase.Refused, Refused: SubmitRefusal.RefusedTxs }
            || reply.RefusedTxs.Count == 0) return;

        HashSet<ValueHash256> carried = [with(block.Transactions.Length)];
        foreach (Transaction transaction in block.Transactions)
            if (transaction.Hash is { } hash) carried.Add(hash.ValueHash256);

        ulong head = Head;
        ulong until = head > ulong.MaxValue - RefusedBlocks ? ulong.MaxValue : head + RefusedBlocks;
        foreach (ByteString reported in reply.RefusedTxs)
        {
            if (reported.Length != Hash256.Size) continue;
            ValueHash256 hash = new(reported.Span);
            if (!carried.Remove(hash)) continue;
            if (!_refused.TryGet(hash, out ulong previous) || until > previous) _refused.Set(hash, until);
            if (pool.TryGetPendingTransaction(hash, out MempoolTransaction? pending)) pool.EvictTransaction(pending);
        }
    }
}
