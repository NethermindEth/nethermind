// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.State.Proofs;

namespace Nethermind.Consensus.Withdrawals;

public class BlockProductionWithdrawalProcessor(IWithdrawalProcessor processor) : IWithdrawalProcessor
{
    private readonly IWithdrawalProcessor _processor = processor ?? throw new ArgumentNullException(nameof(processor));

    public void ProcessWithdrawals(Block block, IReleaseSpec spec)
    {
        // Set before the wrapped processor runs so a processor that derives the root itself
        // (OP Isthmus uses the L2ToL1MessagePasser storage root) is not overwritten.
        if (spec.WithdrawalsEnabled)
        {
            block.Header.WithdrawalsRoot = block.Withdrawals is not { Length: > 0 } withdrawals ? Keccak.EmptyTreeHash :
                block is BlockToProduce { PreparedWithdrawalsRoot: { } prepared } && prepared.Matches(withdrawals)
                    ? new Hash256(prepared.Root) : WithdrawalTrie.CalculateRoot(withdrawals);
        }

        _processor.ProcessWithdrawals(block, spec);
    }
}
