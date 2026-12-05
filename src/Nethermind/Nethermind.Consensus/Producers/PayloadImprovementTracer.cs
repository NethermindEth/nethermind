// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Threading;
using Nethermind.Evm.Tracing;
using Nethermind.Int256;

namespace Nethermind.Consensus.Producers;

internal sealed class PayloadImprovementTracer(BlockProductionSnapshot best, SharedCancellationTokenSource round) : FeesTracer
{
    public override bool IsTracingOutput => false;
    internal SharedCancellationTokenSource Round => round;
    internal BlockMarginalWatermark? DiscardedWatermark { get; set; }
    private readonly ulong? _bestGasUsed = best.CurrentBestBlock?.GasUsed;
    private readonly UInt256 _bestFees = best.BlockFees;

    internal bool Improves(ulong gasUsed) => !_bestGasUsed.HasValue ||
        Fees > _bestFees || (Fees == _bestFees && gasUsed > _bestGasUsed.GetValueOrDefault());

    internal bool Discarded { get; set; }
}
