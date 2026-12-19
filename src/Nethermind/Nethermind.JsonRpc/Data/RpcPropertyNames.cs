// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Text.Json;

namespace Nethermind.JsonRpc.Data;

/// <summary>The property names <see cref="BlockJsonWriter"/> and <see cref="ReceiptJsonWriter"/> write, encoded once.</summary>
internal static class RpcPropertyNames
{
    public static readonly JsonEncodedText AccessList = JsonEncodedText.Encode("accessList"u8);
    public static readonly JsonEncodedText Address = JsonEncodedText.Encode("address"u8);
    public static readonly JsonEncodedText Amount = JsonEncodedText.Encode("amount"u8);
    public static readonly JsonEncodedText AuthorizationList = JsonEncodedText.Encode("authorizationList"u8);
    public static readonly JsonEncodedText BaseFeePerGas = JsonEncodedText.Encode("baseFeePerGas"u8);
    public static readonly JsonEncodedText BlobGasPrice = JsonEncodedText.Encode("blobGasPrice"u8);
    public static readonly JsonEncodedText BlobGasUsed = JsonEncodedText.Encode("blobGasUsed"u8);
    public static readonly JsonEncodedText BlobVersionedHashes = JsonEncodedText.Encode("blobVersionedHashes"u8);
    public static readonly JsonEncodedText BlockAccessListHash = JsonEncodedText.Encode("blockAccessListHash"u8);
    public static readonly JsonEncodedText BlockHash = JsonEncodedText.Encode("blockHash"u8);
    public static readonly JsonEncodedText BlockNumber = JsonEncodedText.Encode("blockNumber"u8);
    public static readonly JsonEncodedText BlockTimestamp = JsonEncodedText.Encode("blockTimestamp"u8);
    public static readonly JsonEncodedText BlockTimestampMs = JsonEncodedText.Encode("blockTimestampMs"u8);
    public static readonly JsonEncodedText ChainId = JsonEncodedText.Encode("chainId"u8);
    public static readonly JsonEncodedText ContractAddress = JsonEncodedText.Encode("contractAddress"u8);
    public static readonly JsonEncodedText CumulativeGasUsed = JsonEncodedText.Encode("cumulativeGasUsed"u8);
    public static readonly JsonEncodedText Data = JsonEncodedText.Encode("data"u8);
    public static readonly JsonEncodedText Difficulty = JsonEncodedText.Encode("difficulty"u8);
    public static readonly JsonEncodedText EffectiveGasPrice = JsonEncodedText.Encode("effectiveGasPrice"u8);
    public static readonly JsonEncodedText ExcessBlobGas = JsonEncodedText.Encode("excessBlobGas"u8);
    public static readonly JsonEncodedText ExtraData = JsonEncodedText.Encode("extraData"u8);
    public static readonly JsonEncodedText From = JsonEncodedText.Encode("from"u8);
    public static readonly JsonEncodedText Gas = JsonEncodedText.Encode("gas"u8);
    public static readonly JsonEncodedText GasLimit = JsonEncodedText.Encode("gasLimit"u8);
    public static readonly JsonEncodedText GasPrice = JsonEncodedText.Encode("gasPrice"u8);
    public static readonly JsonEncodedText GasUsed = JsonEncodedText.Encode("gasUsed"u8);
    public static readonly JsonEncodedText Hash = JsonEncodedText.Encode("hash"u8);
    public static readonly JsonEncodedText Index = JsonEncodedText.Encode("index"u8);
    public static readonly JsonEncodedText Input = JsonEncodedText.Encode("input"u8);
    public static readonly JsonEncodedText LogIndex = JsonEncodedText.Encode("logIndex"u8);
    public static readonly JsonEncodedText Logs = JsonEncodedText.Encode("logs"u8);
    public static readonly JsonEncodedText LogsBloom = JsonEncodedText.Encode("logsBloom"u8);
    public static readonly JsonEncodedText MaxFeePerBlobGas = JsonEncodedText.Encode("maxFeePerBlobGas"u8);
    public static readonly JsonEncodedText MaxFeePerGas = JsonEncodedText.Encode("maxFeePerGas"u8);
    public static readonly JsonEncodedText MaxPriorityFeePerGas = JsonEncodedText.Encode("maxPriorityFeePerGas"u8);
    public static readonly JsonEncodedText Miner = JsonEncodedText.Encode("miner"u8);
    public static readonly JsonEncodedText MixHash = JsonEncodedText.Encode("mixHash"u8);
    public static readonly JsonEncodedText Nonce = JsonEncodedText.Encode("nonce"u8);
    public static readonly JsonEncodedText Number = JsonEncodedText.Encode("number"u8);
    public static readonly JsonEncodedText ParentBeaconBlockRoot = JsonEncodedText.Encode("parentBeaconBlockRoot"u8);
    public static readonly JsonEncodedText ParentHash = JsonEncodedText.Encode("parentHash"u8);
    public static readonly JsonEncodedText R = JsonEncodedText.Encode("r"u8);
    public static readonly JsonEncodedText ReceiptsRoot = JsonEncodedText.Encode("receiptsRoot"u8);
    public static readonly JsonEncodedText Removed = JsonEncodedText.Encode("removed"u8);
    public static readonly JsonEncodedText RequestsHash = JsonEncodedText.Encode("requestsHash"u8);
    public static readonly JsonEncodedText Root = JsonEncodedText.Encode("root"u8);
    public static readonly JsonEncodedText S = JsonEncodedText.Encode("s"u8);
    public static readonly JsonEncodedText Sha3Uncles = JsonEncodedText.Encode("sha3Uncles"u8);
    public static readonly JsonEncodedText Size = JsonEncodedText.Encode("size"u8);
    public static readonly JsonEncodedText SlotNumber = JsonEncodedText.Encode("slotNumber"u8);
    public static readonly JsonEncodedText StateRoot = JsonEncodedText.Encode("stateRoot"u8);
    public static readonly JsonEncodedText Status = JsonEncodedText.Encode("status"u8);
    public static readonly JsonEncodedText StorageKeys = JsonEncodedText.Encode("storageKeys"u8);
    public static readonly JsonEncodedText Timestamp = JsonEncodedText.Encode("timestamp"u8);
    public static readonly JsonEncodedText TimestampMs = JsonEncodedText.Encode("timestampMs"u8);
    public static readonly JsonEncodedText To = JsonEncodedText.Encode("to"u8);
    public static readonly JsonEncodedText Topics = JsonEncodedText.Encode("topics"u8);
    public static readonly JsonEncodedText TotalDifficulty = JsonEncodedText.Encode("totalDifficulty"u8);
    public static readonly JsonEncodedText TransactionHash = JsonEncodedText.Encode("transactionHash"u8);
    public static readonly JsonEncodedText TransactionIndex = JsonEncodedText.Encode("transactionIndex"u8);
    public static readonly JsonEncodedText Transactions = JsonEncodedText.Encode("transactions"u8);
    public static readonly JsonEncodedText TransactionsRoot = JsonEncodedText.Encode("transactionsRoot"u8);
    public static readonly JsonEncodedText Type = JsonEncodedText.Encode("type"u8);
    public static readonly JsonEncodedText Uncles = JsonEncodedText.Encode("uncles"u8);
    public static readonly JsonEncodedText V = JsonEncodedText.Encode("v"u8);
    public static readonly JsonEncodedText ValidatorIndex = JsonEncodedText.Encode("validatorIndex"u8);
    public static readonly JsonEncodedText Value = JsonEncodedText.Encode("value"u8);
    public static readonly JsonEncodedText Withdrawals = JsonEncodedText.Encode("withdrawals"u8);
    public static readonly JsonEncodedText WithdrawalsRoot = JsonEncodedText.Encode("withdrawalsRoot"u8);
    public static readonly JsonEncodedText YParity = JsonEncodedText.Encode("yParity"u8);
}
