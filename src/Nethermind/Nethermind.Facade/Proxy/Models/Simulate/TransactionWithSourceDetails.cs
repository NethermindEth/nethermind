// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;

namespace Nethermind.Facade.Proxy.Models.Simulate;

public class TransactionWithSourceDetails
{
    public bool HadGasLimitInRequest;
    public bool HadNonceInRequest;
    public FrameTransactionForRpc? FrameRequest;

    /// <summary>The gas limit the block must still be able to include, or <c>null</c> to skip that check.</summary>
    public ulong? GasLimitToFitBlock;

    /// <summary>The requested fees of a call whose priority fee is above its fee cap, which fails it when it runs, or <c>null</c>.</summary>
    public RequestedFees? TipAboveFeeCap;
    public required Transaction Transaction { get; set; }
}

/// <summary>A call's fee cap and priority fee as requested.</summary>
/// <remarks>A frame transaction derives its converted fee cap from its <c>max_fee</c>, so that cap can differ from the requested one.</remarks>
public sealed record RequestedFees(UInt256 FeeCap, UInt256 PriorityFee);
