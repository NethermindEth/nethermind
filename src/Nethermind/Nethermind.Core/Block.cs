// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;
using Nethermind.Core.Collections;
using System.Text.Unicode;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Int256;
using Nethermind.Core.BlockAccessLists;

namespace Nethermind.Core;

[DebuggerDisplay("{Hash} ({Number})")]
public class Block
{
    public Block(BlockHeader header, BlockBody body, ReadOnlyBlockAccessList? bal = null)
    {
        Header = header ?? throw new ArgumentNullException(nameof(header));
        Body = body ?? throw new ArgumentNullException(nameof(body));
        BlockAccessList = bal;
    }

    public Block(BlockHeader header,
        IEnumerable<Transaction> transactions,
        IEnumerable<BlockHeader> uncles,
        IEnumerable<Withdrawal>? withdrawals = null,
        ReadOnlyBlockAccessList? blockAccessList = null,
        IEnumerable<Transaction>? inclusionListTransactions = null)
    {
        Header = header ?? throw new ArgumentNullException(nameof(header));
        Body = new(transactions.ToArray(), uncles.ToArray(), withdrawals?.ToArray());
        BlockAccessList = blockAccessList;
        InclusionListTransactions = inclusionListTransactions?.ToArray();
    }

    public Block(BlockHeader header) : this(
        header,
        new(
            null,
            null,
            header.WithdrawalsRoot is null ? null : [])
    )
    { }

    public virtual Block WithReplacedHeader(BlockHeader newHeader) => new(newHeader, Body, BlockAccessList);

    public Block WithReplacedBody(BlockBody newBody) => new(Header, newBody, BlockAccessList);

    public Block WithReplacedBodyCloned(BlockBody newBody) => new(Header.Clone(), newBody, BlockAccessList);

    public BlockHeader Header { get; }

    public BlockBody Body { get; }

    public bool IsGenesis => Header.IsGenesis;

    public Transaction[] Transactions
    {
        get => Body.Transactions;
        protected set => Body.Transactions = value; // needed to produce blocks with unknown transaction count on start
    }

    public BlockHeader[] Uncles => Body.Uncles; // do not add setter here

    public Withdrawal[]? Withdrawals => Body.Withdrawals; // do not add setter here

    public Hash256? Hash => Header.Hash; // do not add setter here

    public Hash256? ParentHash => Header.ParentHash; // do not add setter here

    public ulong Nonce => Header.Nonce; // do not add setter here

    public Hash256? MixHash => Header.MixHash; // do not add setter here

    public byte[]? ExtraData => Header.ExtraData; // do not add setter here

    public Bloom? Bloom => Header.Bloom; // do not add setter here

    public Hash256? UnclesHash => Header.UnclesHash; // do not add setter here

    public Address? Beneficiary => Header.Beneficiary; // do not add setter here

    public Address? Author => Header.Author; // do not add setter here

    public Hash256? StateRoot => Header.StateRoot; // do not add setter here

    public Hash256? TxRoot => Header.TxRoot; // do not add setter here

    public Hash256? ReceiptsRoot => Header.ReceiptsRoot; // do not add setter here

    public ulong GasLimit => Header.GasLimit; // do not add setter here

    public ulong GasUsed => Header.GasUsed; // do not add setter here

    public ulong Timestamp => Header.Timestamp; // do not add setter here

    public DateTime TimestampDate => Header.TimestampDate; // do not add setter here

    public ulong Number => Header.Number; // do not add setter here

    public UInt256 Difficulty => Header.Difficulty; // do not add setter here

    public UInt256? TotalDifficulty => Header.TotalDifficulty; // do not add setter here

    public UInt256 BaseFeePerGas => Header.BaseFeePerGas; // do not add setter here

    public ulong? BlobGasUsed => Header.BlobGasUsed; // do not add setter here

    public ulong? ExcessBlobGas => Header.ExcessBlobGas; // do not add setter here

    public ulong? SlotNumber => Header.SlotNumber; // do not add setter here

    public bool IsPostMerge => Header.IsPostMerge; // do not add setter here

    public bool IsBodyMissing => Header.HasBody && Body.IsEmpty;

    public Hash256? WithdrawalsRoot => Header.WithdrawalsRoot; // do not add setter here
    public Hash256? ParentBeaconBlockRoot => Header.ParentBeaconBlockRoot; // do not add setter here

    public Hash256? RequestsHash => Header.RequestsHash; // do not add setter here
    public Hash256? BlockAccessListHash => Header.BlockAccessListHash; // do not add setter here

    // suggested BAL from network
    [JsonIgnore]
    public ReadOnlyBlockAccessList? BlockAccessList { get; set; }

    [JsonIgnore]
    public GeneratedBlockAccessList? GeneratedBlockAccessList { get; set; }

    [JsonIgnore]
    public byte[][]? ExecutionRequests { get; set; }

    [JsonIgnore]
    public Transaction[]? InclusionListTransactions
    {
        get;
        set
        {
            field = value;
            EncodedInclusionListTransactions = null;
        }
    }

    /// <summary>Original wire encodings aligned with the decoded inclusion list after malformed entries are dropped.</summary>
    internal byte[][]? EncodedInclusionListTransactions { get; set; }

    /// <summary>Counts inclusion-list entries that match the start of the block in order.</summary>
    internal int MatchingInclusionListPrefix(ReadOnlySpan<Transaction> entries)
    {
        int count = Math.Min(entries.Length, Transactions.Length);
        int i = 0;
        while (i < count && entries[i].Hash is { } hash && hash == Transactions[i].Hash) i++;
        return i;
    }

    // Set after the post-execution check: false means the block is valid and executable but did not
    // honour its inclusion list (EIP-7805).
    [JsonIgnore]
    public bool IsInclusionListSatisfied { get; set; } = true;

    /// <summary>The EIP-7805 omission claims a build committed to for the inclusion-list entries it omitted.</summary>
    [JsonIgnore]
    public OmissionClaim[]? OmissionClaims { get; set; }

    /// <summary>The EIP-8037 execution and state gas the block used before each of its transactions, as its execution
    /// recorded them, so a later inclusion check can fit an omission claim exactly; <c>null</c> when not recorded.</summary>
    [JsonIgnore]
    public (ulong Execution, ulong State)[]? GasUsedBeforeTransactions { get; set; }

    [JsonIgnore]
    public ArrayPoolList<AddressAsKey>? AccountChanges { get; set; }

    // Kept in an int so that readers on other threads never see a torn value; -1 means unknown.
    private int _encodedSize = -1;

    [JsonIgnore]
    public int? EncodedSize
    {
        get => _encodedSize < 0 ? null : _encodedSize;
        set => _encodedSize = value ?? -1;
    }

    [JsonIgnore]
    public byte[]? EncodedBlockAccessList { get; set; }

    /// <summary>RLP of the block access list generated by processing, kept for bad blocks.</summary>
    [JsonIgnore]
    public byte[]? EncodedGeneratedBlockAccessList { get; set; }

    /// <summary>
    /// Pre-encoded transaction bytes in SkipTypedWrapping format (as received from CL).
    /// Used to avoid re-encoding transactions when storing blocks.
    /// </summary>
    [JsonIgnore]
    public byte[][]? EncodedTransactions { get; set; }

    public override string ToString() => ToString(Format.Short);

    public string ToString(Format format) => format switch
    {
        Format.Full => ToFullString(),
        Format.FullHashAndNumber => ToFullHashAndNumber(),
        Format.FullHashNumberAndExtraData => $"{ToFullHashAndNumber()},  ExtraData: {ExtraDataToString()}",
        Format.HashNumberAndTx => Hash is null
            ? $"{Number} null, tx count: {Body.Transactions.Length}"
            : $"{Number} {TimestampDate:HH:mm:ss} ({Hash?.ToShortString()}), tx count: {Body.Transactions.Length}",
        Format.HashNumberDiffAndTx => $"{ToShortHashAndNumber()}  diff {Difficulty} | txs {Body.Transactions.Length,7:N0}",
        // decimal, not double: software integer math, keeping the zkEVM guest off the FPU.
        Format.HashNumberMGasAndTx => $"{ToShortHashAndNumber()}  {GasUsed / 1_000_000m,9:N2} MGas | {Body.Transactions.Length,7:N0} txs",
        _ => ToShortHashAndNumber()
    };

    private string ExtraDataToString()
    {
        if (ExtraData is null)
            return "null";

        return Utf8.IsValid(ExtraData) ? Encoding.UTF8.GetString(ExtraData) : ExtraData.ToHexString();
    }
    private string ToFullHashAndNumber() => Hash is null ? $"{Number} null" : $"{Number} ({Hash})";
    private string ToShortHashAndNumber() => Hash is null ? $"{Number} null" : $"{Number} ({Hash?.ToShortString()})";
    private string ToFullString()
    {
        StringBuilder builder = new();
        builder.AppendLine($"Block {Number}");
        builder.AppendLine("  Header:");
        builder.Append(Header.ToString("    "));

        builder.AppendLine("  Uncles:");
        foreach (BlockHeader uncle in Body.Uncles ?? [])
        {
            builder.Append(uncle.ToString("    "));
        }

        builder.AppendLine("  Transactions:");
        foreach (Transaction tx in Body?.Transactions ?? [])
        {
            builder.Append(tx.ToString("    "));
        }

        builder.AppendLine("  Withdrawals:");

        foreach (Withdrawal w in Body?.Withdrawals ?? [])
        {
            builder.Append(w.ToString("    "));
        }

        return builder.ToString();
    }

    public enum Format
    {
        Full,
        FullHashAndNumber,
        FullHashNumberAndExtraData,
        HashNumberAndTx,
        HashNumberDiffAndTx,
        HashNumberMGasAndTx,
        Short
    }
}
