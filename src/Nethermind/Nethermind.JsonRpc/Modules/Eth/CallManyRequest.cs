// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;
using Nethermind.Blockchain.Find;
using Nethermind.Evm;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Modules.Eth;

/// <summary>A bundle of <c>eth_callMany</c>.</summary>
public class CallManyBundle
{
    public TransactionForRpc[]? Transactions { get; set; }
    public BlockOverride? BlockOverride { get; set; }
}

/// <summary>The point of the chain <c>eth_callMany</c> runs at.</summary>
public class CallManyStateContext
{
    public const long AllTransactions = -1;

    public BlockParameter? BlockNumber { get; set; }

    /// <summary>The number of the block's transactions that precede the calls; all of them when omitted or <see cref="AllTransactions"/>.</summary>
    /// <remarks>Clients send it as a number, which the converter the RPC options register for quantities rejects.</remarks>
    [JsonConverter(typeof(LongConverter))]
    public long? TransactionIndex { get; set; }
}

/// <summary>The outcome of one call of <c>eth_callMany</c>: its output, or the error it failed with.</summary>
public class CallManyResult
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Value { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }
}
