// SPDX-FileCopyrightText: 2027 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json.Serialization;
using Nethermind.Blockchain.Find;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.JsonRpc.Modules.Eth;

/// <summary>The request of <c>eth_callBundle</c>.</summary>
/// <remarks>Clients send some quantities as numbers, which the converters the RPC options register for quantities reject.</remarks>
public class CallBundleRequest
{
    /// <summary>The signed transactions, as <c>eth_sendRawTransaction</c> takes them.</summary>
    public byte[][]? Txs { get; set; }

    [JsonConverter(typeof(ULongConverter))]
    public ulong? BlockNumber { get; set; }

    /// <summary>The block whose state the bundle runs on; the latest one when omitted.</summary>
    public BlockParameter? StateBlockNumber { get; set; }

    public Address? Coinbase { get; set; }

    [JsonConverter(typeof(ULongConverter))]
    public ulong? Timestamp { get; set; }

    /// <summary>The time the simulation may take, in milliseconds. It cannot extend the timeout of the RPC server.</summary>
    [JsonConverter(typeof(ULongConverter))]
    public ulong? Timeout { get; set; }

    [JsonConverter(typeof(ULongConverter))]
    public ulong? GasLimit { get; set; }

    [JsonConverter(typeof(UInt256Converter))]
    public UInt256? BaseFee { get; set; }
}

/// <summary>The response of <c>eth_callBundle</c>, in the format of the Flashbots relay: amounts are decimal strings and the other quantities numbers.</summary>
public class CallBundleResponse
{
    public required Hash256 BundleHash { get; init; }
    public required string BundleGasPrice { get; init; }
    public required string CoinbaseDiff { get; init; }
    public required string EthSentToCoinbase { get; init; }
    public required string GasFees { get; init; }
    public required CallBundleTransactionResult[] Results { get; init; }

    [JsonConverter(typeof(ULongRawJsonConverter))]
    public required ulong StateBlockNumber { get; init; }

    [JsonConverter(typeof(ULongRawJsonConverter))]
    public required ulong TotalGasUsed { get; init; }
}

public class CallBundleTransactionResult
{
    public required string CoinbaseDiff { get; init; }
    public required string EthSentToCoinbase { get; init; }
    public required Address FromAddress { get; init; }
    public required string GasFees { get; init; }
    public required string GasPrice { get; init; }

    [JsonConverter(typeof(ULongRawJsonConverter))]
    public required ulong GasUsed { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public required Address? ToAddress { get; init; }

    public required Hash256 TxHash { get; init; }

    /// <summary>The return data of a successful transaction.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Value { get; init; }

    /// <summary>The return data of a failed transaction, empty when it failed other than by reverting.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte[]? Revert { get; init; }
}
