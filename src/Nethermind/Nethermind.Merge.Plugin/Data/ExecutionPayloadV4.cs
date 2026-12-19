// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Core.Messages;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;
using Nethermind.Serialization.Rlp.Eip7928;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>
/// Represents an object mapping the <c>ExecutionPayloadV4</c> structure of the beacon chain spec.
/// </summary>
public class ExecutionPayloadV4 : ExecutionPayloadV3, IExecutionPayloadFactory<ExecutionPayloadV4>
{
    private byte[]? _decodedBlockAccessListSource;
    private ReadOnlyBlockAccessList? _decodedBlockAccessList;
    private byte[]? _deferredBlockAccessListSource;
    internal PayloadBlockAccessList? PreparedAccessList { private get; set; }

    protected new static TExecutionPayload Create<TExecutionPayload>(Block block) where TExecutionPayload : ExecutionPayloadV4, new()
    {
        TExecutionPayload executionPayload = ExecutionPayloadV3.Create<TExecutionPayload>(block);
        executionPayload.BlockAccessList = block.EncodedBlockAccessList ?? (block.BlockAccessList is null ? null : Rlp.Encode(block.BlockAccessList));
        executionPayload.SlotNumber = block.SlotNumber;
        return executionPayload;
    }

    public new static ExecutionPayloadV4 Create(Block block) => Create<ExecutionPayloadV4>(block);

    /// <inheritdoc/>
    private protected override PayloadFields RequiredFields => PayloadFields.V4;

    public override Result<Block> TryGetBlock(UInt256? totalDifficulty = null)
    {
        Result<Block> baseResult = base.TryGetBlock(totalDifficulty);
        if (baseResult.IsError)
        {
            return baseResult;
        }

        Block block = baseResult.Data;
        byte[]? encodedBlockAccessList = BlockAccessList;
        Hash256? blockAccessListHash = null;
        if (encodedBlockAccessList is not null)
        {
            if (ReferenceEquals(encodedBlockAccessList, _deferredBlockAccessListSource))
            {
                blockAccessListHash = Keccak.Compute(encodedBlockAccessList);
            }
            else
            {
                if (!TryDecodeBlockAccessList(Eip7928Constants.MaxItems(GasLimit, systemItemAllowance: true), out ReadOnlyBlockAccessList? blockAccessList, out string? error, out _))
                {
                    return Result<Block>.Fail(error);
                }

                block.BlockAccessList = blockAccessList;
                blockAccessListHash = blockAccessList.WireHash;
            }
        }

        block.EncodedBlockAccessList = encodedBlockAccessList;
        block.Header.BlockAccessListHash = blockAccessListHash;

        return baseResult;
    }

    private protected override BlockHeader BuildHeader(UInt256? totalDifficulty)
    {
        BlockHeader header = base.BuildHeader(totalDifficulty);
        header.SlotNumber = SlotNumber;
        return header;
    }

    internal bool TryDecodeBlockAccessList(
        ulong maxItems,
        [NotNullWhen(true)] out ReadOnlyBlockAccessList? blockAccessList,
        [NotNullWhen(false)] out string? error,
        out bool isOverItemLimit, Action? startTransactionWork = null)
    {
        isOverItemLimit = false;
        byte[]? encodedBlockAccessList = BlockAccessList;
        if (encodedBlockAccessList is null)
        {
            blockAccessList = null;
            error = "Block access list is missing.";
            return false;
        }

        if (ReferenceEquals(encodedBlockAccessList, _decodedBlockAccessListSource))
        {
            blockAccessList = _decodedBlockAccessList
                ?? throw new InvalidOperationException("Cached block access list is missing.");
            isOverItemLimit = !IsWithinItemLimit(blockAccessList.ItemCount, maxItems, out error);
            return !isOverItemLimit;
        }

        if (PreparedAccessList is { } prepared && prepared.Encoded.SequenceEqual(encodedBlockAccessList)
            && IsWithinItemLimit(prepared.ItemCount, maxItems, out _)
            && Rlp.GetDecoder<ReadOnlyBlockAccessList>()?.GetType() == typeof(BlockAccessListDecoder))
        {
            startTransactionWork?.Invoke();
            try
            {
                blockAccessList = prepared.TakeDecoded() ?? BlockAccessListDecoder.DecodeCommitted(prepared.Encoded, new Hash256(prepared.Hash));
                if (!IsWithinItemLimit(blockAccessList.ItemCount, maxItems, out error))
                {
                    isOverItemLimit = true;
                    return false;
                }
            }
            catch (RlpReaderException e)
            {
                blockAccessList = null;
                error = $"Error decoding block access list: {e.Message}";
                return false;
            }
        }
        else if (!TryDecodeBlockAccessList(encodedBlockAccessList, maxItems, out blockAccessList, out error, out isOverItemLimit, startTransactionWork))
        {
            return false;
        }

        _decodedBlockAccessList = blockAccessList;
        _decodedBlockAccessListSource = encodedBlockAccessList;
        _deferredBlockAccessListSource = null;
        return true;
    }

    internal bool TryDeferBlockAccessListDecode(ulong maxItems, [NotNullWhen(false)] out string? error)
    {
        byte[]? encodedBlockAccessList = BlockAccessList;
        if (encodedBlockAccessList is null)
        {
            error = "Block access list is missing.";
            return false;
        }

        // The guest compares the bytes with the canonical encoding of the list it generates, which a malformed list never equals.
        error = null;
        if (!ZkEvmFlag.IsActive && !IsValidWithinItemLimit(encodedBlockAccessList, maxItems, out error, out _))
        {
            return false;
        }

        _deferredBlockAccessListSource = encodedBlockAccessList;
        return true;
    }

    internal static bool TryDecodeBlockAccessList(
        byte[] encodedBlockAccessList,
        ulong maxItems,
        [NotNullWhen(true)] out ReadOnlyBlockAccessList? blockAccessList,
        [NotNullWhen(false)] out string? error,
        out bool isOverItemLimit, Action? startTransactionWork = null)
    {
        if (!IsWithinItemLimit(encodedBlockAccessList, maxItems, out error, out isOverItemLimit))
        {
            blockAccessList = null;
            return false;
        }

        startTransactionWork?.Invoke();
        return TryDecodeBlockAccessList(encodedBlockAccessList, out blockAccessList, out error);
    }

    private static bool IsValidWithinItemLimit(byte[] encodedBlockAccessList, ulong maxItems, [NotNullWhen(false)] out string? error, out bool isOverItemLimit)
    {
        isOverItemLimit = false;
        if (!IsWellFormed(encodedBlockAccessList, out int itemCount, out error))
        {
            return false;
        }

        isOverItemLimit = !IsWithinItemLimit(itemCount, maxItems, out error);
        return !isOverItemLimit;
    }

    /// <summary>Checks the encoding of a block access list without decoding it.</summary>
    internal static bool IsWellFormed(byte[] encodedBlockAccessList, out int itemCount, [NotNullWhen(false)] out string? error)
    {
        try
        {
            itemCount = BlockAccessListDecoder.Validate(encodedBlockAccessList);
            error = null;
            return true;
        }
        catch (RlpReaderException e)
        {
            itemCount = 0;
            error = $"Error decoding block access list: {e.Message}";
            return false;
        }
    }

    private static bool IsWithinItemLimit(byte[] encodedBlockAccessList, ulong maxItems, [NotNullWhen(false)] out string? error, out bool isOverItemLimit)
    {
        isOverItemLimit = false;
        int itemCount;
        try
        {
            itemCount = BlockAccessListDecoder.CountItems(encodedBlockAccessList);
        }
        catch (RlpReaderException e)
        {
            error = $"Error decoding block access list: {e.Message}";
            return false;
        }

        return IsWithinItemLimit(itemCount, maxItems, out error)
            || IsValidWithinItemLimit(encodedBlockAccessList, maxItems, out error, out isOverItemLimit);
    }

    internal static bool TryDecodeBlockAccessList(
        byte[] encodedBlockAccessList,
        [NotNullWhen(true)] out ReadOnlyBlockAccessList? blockAccessList,
        [NotNullWhen(false)] out string? error)
    {
        try
        {
            blockAccessList = BlockAccessListDecoder.DecodePayload(encodedBlockAccessList);
            error = null;
            return true;
        }
        catch (RlpReaderException e)
        {
            blockAccessList = null;
            error = $"Error decoding block access list: {e.Message}";
            return false;
        }
    }

    private static bool IsWithinItemLimit(int itemCount, ulong maxItems, [NotNullWhen(false)] out string? error)
    {
        error = Eip7928Constants.ExceedsMaxItems(itemCount, maxItems)
            ? BlockErrorMessages.BlockAccessListGasLimitExceeded((ulong)itemCount, maxItems)
            : null;
        return error is null;
    }

    internal static bool HasCompleteRlpListEnvelope(ReadOnlySpan<byte> encodedBlockAccessList)
    {
        if (encodedBlockAccessList.IsEmpty)
        {
            return false;
        }

        RlpReader reader = new(encodedBlockAccessList);
        if (!reader.IsNextSequence)
        {
            return false;
        }

        try
        {
            return reader.PeekNextItem().Length == encodedBlockAccessList.Length;
        }
        catch (RlpReaderException)
        {
            return false;
        }
    }

    public override bool ValidateForkOnNewPayload(ISpecProvider specProvider, int newPayloadVersion)
    {
        IReleaseSpec spec = specProvider.GetSpec(BlockNumber, Timestamp);
        // V5 and V6 share this payload type and differ only by the inclusion list beside it, so the
        // fork decides which version is valid.
        return spec.IsAmsterdamEnabled
            && spec.IsBogotaEnabled == (newPayloadVersion >= EngineApiVersions.NewPayload.V6);
    }


    /// <summary>
    /// Gets or sets <see cref="Block.BlockAccessList"/> as defined in
    /// <see href="https://eips.ethereum.org/EIPS/eip-7928">EIP-7928</see>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public sealed override byte[]? BlockAccessList { get; set => field = Bind(value, PayloadFields.BlockAccessList); }

    /// <summary>
    /// Gets or sets <see cref="Block.SlotNumber"/> as defined in
    /// <see href="https://eips.ethereum.org/EIPS/eip-7843">EIP-7843</see>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public sealed override ulong? SlotNumber { get; set => field = Bind(value, PayloadFields.SlotNumber); }
}
