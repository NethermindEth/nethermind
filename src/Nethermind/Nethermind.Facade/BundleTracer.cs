// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Blockchain.Tracing;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Evm.TransactionProcessing;
using Nethermind.Int256;

namespace Nethermind.Facade;

/// <summary>Holds the output and fees of one bundled transaction, and the block gas of all of them.</summary>
/// <remarks>The block gas comes from the receipts because a frame transaction does not add its gas to the block header.</remarks>
internal sealed class BundleTracer : CallOutputTracer
{
    public override bool IsTracingFees => true;

    /// <summary>What the fee recipient earned from the gas of the last transaction.</summary>
    public UInt256 Fees { get; private set; }

    public ulong BlockExecutionGas { get; private set; }
    public ulong BlockStateGas { get; private set; }

    public override void ReportFees(UInt256 fees, UInt256 burntFees) => Fees = fees;

    public override void MarkAsSuccess(Address recipient, in GasConsumed gasSpent, byte[] output, LogEntry[] logs, Hash256? stateRoot = null)
    {
        base.MarkAsSuccess(recipient, in gasSpent, output, logs, stateRoot);
        AddBlockGas(in gasSpent);
    }

    public override void MarkAsFailed(Address recipient, in GasConsumed gasSpent, byte[] output, string? error, Hash256? stateRoot = null)
    {
        base.MarkAsFailed(recipient, in gasSpent, output, error, stateRoot);
        AddBlockGas(in gasSpent);
    }

    /// <summary>Clears what belongs to the last transaction and keeps the block gas.</summary>
    public void StartTransaction()
    {
        Reset();
        Fees = UInt256.Zero;
    }

    private void AddBlockGas(in GasConsumed gasSpent)
    {
        BlockExecutionGas += gasSpent.EffectiveBlockGas;
        BlockStateGas += gasSpent.BlockStateGas;
    }
}
