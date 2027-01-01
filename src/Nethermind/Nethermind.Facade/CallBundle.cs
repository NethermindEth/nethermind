// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Evm;
using Nethermind.Facade.Eth.RpcTransaction;

namespace Nethermind.Facade;

/// <summary>Calls that run one after another in the same, optionally overridden, block context.</summary>
public sealed record CallBundle(IReadOnlyList<BundledCall> Calls, BlockOverride? BlockOverride);

/// <param name="NoBaseFee">Whether the call names no gas price, so it runs with a zero base fee.</param>
/// <param name="FrameRequest">The request <paramref name="Transaction"/> was built from when it is a frame transaction.</param>
public sealed record BundledCall(Transaction Transaction, bool NoBaseFee, FrameTransactionForRpc? FrameRequest);
