// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Crypto;

namespace Nethermind.Eez.Execution.Stateless;

/// <summary>One block of a window: its consensus RLP and the witness of the state it executes on.</summary>
public sealed record EezStatelessBlock(byte[] Rlp, Witness Witness);

public sealed record EezStatelessBlockResult(
    Block Block,
    BlockHeader Parent,
    TxReceipt[] Receipts,
    EezTransactionCheckpoint[] Checkpoints)
{
    public Hash256 Hash => Block.Hash!;

    public Hash256 PreStateRoot => Parent.StateRoot!;

    public Hash256 PostStateRoot => Block.Header.StateRoot!;
}

/// <summary>
/// The state after a transaction prefix of a block, and the hash of the block that would end with that prefix.
/// </summary>
/// <param name="TransactionIndex">The prefix's last transaction, or <see cref="PreExecution"/> for the empty prefix.</param>
public readonly record struct EezTransactionCheckpoint(int TransactionIndex, Hash256 StateRoot, Hash256 BlockHash)
{
    /// <summary>The empty prefix: the block after its pre-execution system calls, before its first transaction.</summary>
    public const int PreExecution = -1;
}
