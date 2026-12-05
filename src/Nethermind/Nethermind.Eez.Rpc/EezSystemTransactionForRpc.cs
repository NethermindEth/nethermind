// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Text.Json.Serialization;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Eez.Execution;
using Nethermind.Eez.Execution.Settlement.RollupX;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Eth.RpcTransaction;
using Nethermind.Int256;
using Nethermind.Serialization.Json;

namespace Nethermind.Eez.Rpc;

/// <summary>
/// RPC view of an EEZ system transaction, with the fixed gas, zero price and zero signature fields that
/// Ethereum RPC consumers expect. Output only: system transactions are derived by the protocol, never submitted.
/// </summary>
public class EezSystemTransactionForRpc : TransactionForRpc, IFromTransaction<EezSystemTransactionForRpc>
{
    public static TxType TxType => EezConstants.SystemTxType;

    public override TxType? Type => TxType;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public ulong? ChainId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public ulong? Nonce { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Address? From { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Address? To { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public UInt256? Value { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonConverter(typeof(StrictHexByteArrayConverter))]
    public byte[]? Input { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public UInt256? GasPrice { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public UInt256? V { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonConverter(typeof(NullableUInt256Converter))]
    public UInt256? R { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    [JsonConverter(typeof(NullableUInt256Converter))]
    public UInt256? S { get; set; }

    [JsonConstructor]
    public EezSystemTransactionForRpc() { }

    public EezSystemTransactionForRpc(Transaction transaction, in TransactionForRpcContext extraData)
        : base(transaction, extraData)
    {
        ChainId = transaction.ChainId;
        Nonce = transaction.Nonce;
        From = transaction.SenderAddress;
        To = transaction.To;
        Value = transaction.Value;
        Input = transaction.Data.AsArray();
        Gas = transaction.GasLimit;
        GasPrice = UInt256.Zero;
        V = UInt256.Zero;
        R = UInt256.Zero;
        S = UInt256.Zero;
    }

    public override Result<Transaction> ToTransaction(bool validateUserInput = false, ulong? gasCap = null, IReleaseSpec? spec = null) =>
        Result<Transaction>.Fail("EEZ system transactions are derived by the protocol and cannot be submitted or simulated.");

    public override bool ShouldSetBaseFee() => false;

    public static EezSystemTransactionForRpc FromTransaction(Transaction tx, in TransactionForRpcContext extraData) =>
        new(tx, extraData);
}

/// <summary>Output-only native transaction fields and fixed Ethereum RPC placeholders.</summary>
public sealed class EezNativeSystemTransactionForRpc : EezSystemTransactionForRpc, IFromTransaction<EezNativeSystemTransactionForRpc>
{
    private static readonly AuthorizationListForRpc EmptyAuthorizations = new();

    public new static TxType TxType => EezConstants.NativeSystemTxType;
    public override TxType? Type => TxType;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Hash256? SourceHash { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public UInt256 YParity => UInt256.Zero;

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public AccessListForRpc AccessList => AccessListForRpc.FromAccessList(null);

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Hash256[] BlobVersionedHashes => [];

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public AuthorizationListForRpc AuthorizationList => EmptyAuthorizations;

    [JsonConstructor]
    public EezNativeSystemTransactionForRpc() { }

    public EezNativeSystemTransactionForRpc(Transaction transaction, in TransactionForRpcContext extraData)
        : base(transaction, in extraData) => SourceHash = transaction.GetEezSourceHash();

    public new static EezNativeSystemTransactionForRpc FromTransaction(Transaction tx, in TransactionForRpcContext extraData) =>
        new(tx, in extraData);
}

public sealed class EezNativeHistoryTransactionForRpc : EezSystemTransactionForRpc, IFromTransaction<EezNativeHistoryTransactionForRpc>
{
    public new static TxType TxType => (TxType)NativeHistoryEnvelope.Type;
    public override TxType? Type => TxType;
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public UInt256 YParity => UInt256.Zero;

    public ulong Version => NativeHistoryEnvelope.Version;
    public HistoryBlock[]? Blocks { get; set; }

    public readonly record struct HistoryBlock(ulong Number, ValueHash256 BlockHash);

    [JsonConstructor]
    public EezNativeHistoryTransactionForRpc() { }

    public EezNativeHistoryTransactionForRpc(Transaction transaction, in TransactionForRpcContext context) : base(transaction, in context)
    {
        ReadOnlySpan<NativeHistoryBlock> blocks = ((NativeHistoryTransaction)transaction).Envelope.Blocks;
        Blocks = new HistoryBlock[blocks.Length];
        for (int index = 0; index < blocks.Length; index++)
            Blocks[index] = new HistoryBlock(blocks[index].Number, blocks[index].Hash);
    }

    public new static EezNativeHistoryTransactionForRpc FromTransaction(Transaction transaction, in TransactionForRpcContext context) =>
        new(transaction, in context);
}
