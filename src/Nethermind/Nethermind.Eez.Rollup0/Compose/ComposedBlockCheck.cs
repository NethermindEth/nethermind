// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Google.Protobuf;
using Nethermind.Blockchain;
using Nethermind.Core;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement;
using Nethermind.Eez.Network;
using Nethermind.Eez.Posting;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Eez.Compose;

/// <summary>The checks a composer's block passes before the sequencer ranks it.</summary>
/// <remarks>
/// The block must decode from canonical consensus RLP with a body that matches its header (<c>MALFORMED</c> otherwise), and be
/// the ticket's child as derivation rebuilds it: parent, number, timestamp and every header field derivation computes, at most
/// <see cref="DaPayloadCodec.MaxExtraData"/> bytes of extra data, no system transaction, and transactions that fit
/// <paramref name="transactionBudget"/> bytes of DA (<c>INVALID</c> otherwise). What execution yields is checked only by the import.
/// </remarks>
/// <param name="transactionBudget">The DA bytes of transactions one block may carry, as <see cref="BudgetFor"/> gives them.</param>
internal sealed class ComposedBlockCheck(SequencerHeadCodec codec, IDerivedHeaderRules headerRules, IBlockTree blockTree, int transactionBudget)
{
    /// <summary>
    /// The most DA one block's beneficiary and extra data may add to a batch: a run of each, as the DA carries them, when the
    /// block's differ from its neighbours'.
    /// </summary>
    private const int RunsBytes = 2 * 5 + Address.Size + 1 + DaPayloadCodec.MaxExtraData;

    /// <summary>The DA bytes of transactions a block may carry when composers build a slot's blocks with beneficiaries and extra data of their own.</summary>
    public static int BudgetFor(int daBytesPerBlock) => daBytesPerBlock > RunsBytes ? daBytesPerBlock - RunsBytes : 0;

    public CheckedBlock Check(ByteString rlp, ComposeTicket ticket)
    {
        if (codec.TryDecodeBlock(rlp.Memory, transactionBudget, out bool overBudget) is not { } block)
            return overBudget ? Invalid($"transactions over the {transactionBudget} bytes of DA one block may take")
                : CheckedBlock.Refused(SubmitRefusal.Malformed, "the block is not canonical consensus RLP with a body that matches its header");

        BlockHeader header = block.Header;
        if (header.ParentHash != ticket.ParentHash) return Invalid($"parent {header.ParentHash}, not the ticket's {ticket.ParentHash}");
        if (header.Number != ticket.ParentNumber + 1) return Invalid($"number {header.Number}, not {ticket.ParentNumber + 1}");
        if (header.Timestamp != ticket.Timestamp) return Invalid($"timestamp {header.Timestamp}, not the ticket's {ticket.Timestamp}");
        if (blockTree.FindHeader(ticket.ParentHash, BlockTreeLookupOptions.None) is not { } parent) return Invalid($"parent {ticket.ParentHash}, which this sequencer does not hold");
        if (headerRules.Mismatch(block, parent) is { } field) return Invalid(field);
        if (header.ExtraData.Length > DaPayloadCodec.MaxExtraData) return Invalid($"{header.ExtraData.Length} bytes of extra data, over {DaPayloadCodec.MaxExtraData}");

        long da = 0;
        for (int i = 0; i < block.Transactions.Length; i++)
        {
            Transaction transaction = block.Transactions[i];
            if (transaction.Type == EezConstants.NativeSystemTxType) return Invalid($"transaction {i}, a system transaction");
            da += TxDecoder.Instance.GetLength(transaction, RlpBehaviors.SkipTypedWrapping) + PostBatchGas.DaTransactionOverhead;
        }

        return da > transactionBudget
            ? Invalid($"{da} bytes of DA in its transactions, over the {transactionBudget} one block may take so a slot settles in one batch")
            : CheckedBlock.Accepted(block, rlp.Length);
    }

    private static CheckedBlock Invalid(string what) => CheckedBlock.Refused(SubmitRefusal.Invalid, $"the block has {what}");
}

/// <summary>A composer's block, checked: the block when it passed, or the refusal and why.</summary>
internal readonly record struct CheckedBlock(Block? Block, int Bytes, SubmitRefusal Refusal, string? Detail)
{
    public static CheckedBlock Accepted(Block block, int bytes) => new(block, bytes, SubmitRefusal.Unspecified, null);

    public static CheckedBlock Refused(SubmitRefusal refusal, string detail) => new(null, 0, refusal, detail);
}
