// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core.Threading;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Consensus.Producers;

internal sealed class PayloadImprovementTracer(BlockProductionSnapshot best, SharedCancellationTokenSource round) : FeesTracer
{
    internal SharedCancellationTokenSource Round => round;
    private readonly ulong? _bestGasUsed = best.CurrentBestBlock?.GasUsed;
    private readonly UInt256 _bestFees = best.BlockFees;

    internal bool Improves(ulong gasUsed) => !_bestGasUsed.HasValue ||
        Fees > _bestFees || (Fees == _bestFees && gasUsed > _bestGasUsed.GetValueOrDefault());

    // Unwinds the isolated production attempt before computing any commitments.
    internal sealed class CandidateDiscardedException : OperationCanceledException;
}
