// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Evm;
using Nethermind.Evm.GasPolicy;
using Nethermind.Int256;
using Nethermind.TxPool;

namespace Nethermind.Consensus.Producers;

/// <summary>The fee order and remaining capacity of a completed build using the standard pool selector.</summary>
internal sealed class BlockMarginalWatermark(BlockHeader header, IReleaseSpec spec, IBlocksConfig config)
{
    private readonly UInt256 _baseFee = header.BaseFeePerGas;
    private readonly UInt256 _blobBaseFee = BlobGasCalculator.TryCalculateFeePerBlobGas(header, spec.BlobBaseFeeUpdateFraction, out UInt256 fee) ? fee : UInt256.MaxValue;
    private readonly ulong _maxBlobs = spec.MaxProductionBlobCount(config.BlockProductionBlobLimit);
    private readonly long _maxBytes = config.BlockProductionMaxTxKilobytes.KiB;
    private UInt256 _lowestPrice = UInt256.MaxValue;
    private UInt256 _lowestTip;
    private ulong _executionGasLeft;
    private ulong _stateGasLeft;
    private long _bytesLeft;
    private HashSet<Hash256>? _included;
    private HashSet<AddressAsKey>? _accountsInFullAccessList;

    // A skipped sender head can expose another candidate, so include every considered fee in the lower bound.
    internal void Observe(Transaction tx)
    {
        if (_lowestPrice.IsZero) return;
        _lowestPrice = tx.SupportsFrames ? UInt256.Zero : UInt256.Min(_lowestPrice,
            UInt256.Min(tx.MaxFeePerGas, tx.MaxPriorityFeePerGas + _baseFee));
    }

    // The next pool enumeration uses measured block gas for sender chains and paid gas for blob packing.
    // A freshly loaded blob body can have a different estimate from its light pool record.
    internal bool HasStableGasEstimate(Transaction tx, ulong previousBlockGas, bool previouslyMeasured)
    {
        ulong minimumGas = spec.IsEip2780Enabled ? GasCostOf.TransactionEip2780 : GasCostOf.Transaction;
        return !tx.SupportsFrames && previousBlockGas == tx.BlockGasUsed &&
            (previouslyMeasured || !tx.HasBlockGasUsed || previousBlockGas <= minimumGas) &&
            (!tx.CarriesBlobs || tx.GasLimit <= minimumGas);
    }

    internal void Complete(BlockToProduce block, ReadOnlySpan<Transaction> included, bool interrupted)
    {
        (ulong executionGas, ulong stateGas) = block.Header.GasUsedPerDimension ?? (block.GasUsed, 0UL);
        _executionGasLeft = block.GasLimit.SaturatingSub(executionGas);
        _stateGasLeft = block.GasLimit.SaturatingSub(stateGas);
        _bytesLeft = _maxBytes - block.TxByteLength;
        if (interrupted || included.Length == 0 || !spec.IsEip1559Enabled) _lowestPrice = UInt256.Zero;
        _lowestTip = _lowestPrice > _baseFee ? _lowestPrice - _baseFee : UInt256.Zero;
        _included = [with(included.Length)];
        foreach (Transaction tx in included) _included.Add(tx.Hash!);
    }

    internal bool Includes(Transaction tx) => _included is null || tx.Hash is null || _included.Contains(tx.Hash);

    // A regular transaction must record its sender's nonce change. When the EIP-7928 item budget is spent,
    // a sender already in the list may still fit. Copy the addresses before the manager recycles the list.
    internal void RecordFullAccessList(GeneratedBlockAccessList list)
    {
        _accountsInFullAccessList = [with(list.AccountChanges.Count)];
        foreach (GeneratedAccountChanges account in list.AccountChanges) _accountsInFullAccessList.Add(account.Address);
    }

    internal bool MayImprove(Transaction tx, bool extendsSenderQueue)
    {
        if (!extendsSenderQueue || tx.SupportsFrames) return true;
        UInt256 feeCap = tx.MaxFeePerGas;
        if (feeCap < _baseFee) return tx.IsFree();
        int blobCount = tx.GetBlobCount();
        if (blobCount != 0)
        {
            // The blob knapsack can displace a higher-tip transaction when different blob counts pack better.
            return (ulong)blobCount <= _maxBlobs && tx.MaxFeePerBlobGas >= _blobBaseFee;
        }

        if (_included is null || (feeCap >= _lowestPrice && tx.MaxPriorityFeePerGas >= _lowestTip)) return true;
        Eip8037BlockGasInclusionCheck.TryGetBlockGasReservations(tx, spec, out ulong execution, out ulong state);
        return execution <= _executionGasLeft && state <= _stateGasLeft && tx.GetLength() <= _bytesLeft &&
            (_accountsInFullAccessList is null || tx.SenderAddress is null || _accountsInFullAccessList.Contains(tx.SenderAddress));
    }
}
