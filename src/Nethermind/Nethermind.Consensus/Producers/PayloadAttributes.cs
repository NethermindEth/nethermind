// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Serialization.Rlp;
using Nethermind.State.Proofs;

namespace Nethermind.Consensus.Producers;

public class PayloadAttributes
{
    public ulong Timestamp { get; set; }

    public Hash256? PrevRandao { get; set; }

    public Address? SuggestedFeeRecipient { get; set; }

    public Withdrawal[]? Withdrawals { get; set; }

    public Hash256? ParentBeaconBlockRoot { get; set; }

    public byte[][]? InclusionListTransactions { get; set; }

    /// <summary>EIP-8369 separate inclusion lists for the build, one per committee position (<see cref="Core.InclusionLists"/>).</summary>
    public byte[][][]? InclusionLists { get; set; }

    public ulong? SlotNumber { get; set; }

    public ulong? TargetGasLimit { get; set; }

    public virtual ulong GetGasLimit(BlockHeader parent, IGasLimitCalculator gasLimitCalculator)
        => gasLimitCalculator.GetGasLimit(parent, TargetGasLimit);

    public override string ToString() => ToString(string.Empty);

    public string ToString(string indentation)
    {
        StringBuilder sb = new StringBuilder($"{indentation}{nameof(PayloadAttributes)} {{")
            .Append($"{nameof(Timestamp)}: {Timestamp}, ")
            .Append($"{nameof(PrevRandao)}: {PrevRandao}, ")
            .Append($"{nameof(SuggestedFeeRecipient)}: {SuggestedFeeRecipient}");

        if (Withdrawals is not null)
        {
            sb.Append($", {nameof(Withdrawals)} count: {Withdrawals.Length}");
        }

        if (ParentBeaconBlockRoot is not null)
        {
            sb.Append($", {nameof(ParentBeaconBlockRoot)} : {ParentBeaconBlockRoot}");
        }

        if (SlotNumber is not null)
        {
            sb.Append($", {nameof(SlotNumber)}: {SlotNumber}");
        }

        if (TargetGasLimit is not null)
        {
            sb.Append($", {nameof(TargetGasLimit)}: {TargetGasLimit}");
        }

        sb.Append('}');

        return sb.ToString();
    }


    private string? _payloadId;
    internal WithdrawalCommitment? PreparedWithdrawalsRoot { get; private set; }

    // A producer can replace withdrawals or change a withdrawal in place after computing the payload id.
    internal sealed class WithdrawalCommitment
    {
        private readonly Withdrawal[] _snapshot;
        internal ValueHash256 Root { get; }

        internal WithdrawalCommitment(Withdrawal[] withdrawals)
        {
            _snapshot = Array.ConvertAll(withdrawals, static w => w is null ? null! : new Withdrawal
            {
                Index = w.Index,
                ValidatorIndex = w.ValidatorIndex,
                Address = w.Address,
                AmountInGwei = w.AmountInGwei
            });
            Root = WithdrawalTrie.CalculateRoot(_snapshot);
        }

        internal bool Matches(Withdrawal[] current)
        {
            if (current.Length != _snapshot.Length) return false;
            for (int i = 0; i < current.Length; i++)
            {
                Withdrawal? saved = _snapshot[i], returned = current[i];
                if (saved is null || returned is null)
                {
                    if (saved != returned) return false;
                }
                else if (saved.Index != returned.Index || saved.ValidatorIndex != returned.ValidatorIndex
                    || saved.AmountInGwei != returned.AmountInGwei || saved.Address != returned.Address) return false;
            }
            return true;
        }
    }

    /// <remarks>
    /// Should not be called with different <paramref name="parentHeader"/> parameter
    /// on a single <see cref="PayloadAttributes"/> instance - result is cached once.
    /// </remarks>
    public virtual string GetPayloadId(BlockHeader parentHeader) => _payloadId ??= ComputePayloadId(parentHeader);

    private string ComputePayloadId(BlockHeader parentHeader)
    {
        int size = ComputePayloadIdMembersSize();
        Span<byte> inputSpan = stackalloc byte[size];
        WritePayloadIdMembers(parentHeader, inputSpan);
        return ComputePayloadId(inputSpan);
    }

    protected virtual int ComputePayloadIdMembersSize() =>
        Keccak.Size // parent hash
        + sizeof(ulong) // timestamp
        + Keccak.Size // prev randao
        + Address.Size // suggested fee recipient
        + (Withdrawals is null ? 0 : Keccak.Size) // withdrawals root hash
        + (ParentBeaconBlockRoot is null ? 0 : Keccak.Size) // parent beacon block root
        + (SlotNumber is null ? 0 : sizeof(ulong)) // slot number
        + (TargetGasLimit is null ? 0 : sizeof(ulong)) // target gas limit
        + (InclusionListTransactions is null ? 0 : Keccak.Size) // inclusion list digest
        + (InclusionLists is null ? 0 : Keccak.Size); // inclusion lists digest

    protected static string ComputePayloadId(Span<byte> inputSpan)
    {
        ValueHash256 inputHash = ValueKeccak.Compute(inputSpan);
        return inputHash.BytesAsSpan[..8].ToHexString(true);
    }

    protected virtual int WritePayloadIdMembers(BlockHeader parentHeader, Span<byte> inputSpan)
    {
        int position = 0;

        parentHeader.Hash!.Bytes.CopyTo(inputSpan.Slice(position, Keccak.Size));
        position += Keccak.Size;

        BinaryPrimitives.WriteUInt64BigEndian(inputSpan.Slice(position, sizeof(ulong)), Timestamp);
        position += sizeof(ulong);

        (PrevRandao ?? Keccak.Zero).Bytes.CopyTo(inputSpan.Slice(position, Keccak.Size));
        position += Keccak.Size;

        (SuggestedFeeRecipient ?? Address.Zero).Bytes.CopyTo(inputSpan.Slice(position, Address.Size));
        position += Address.Size;

        if (Withdrawals is not null)
        {
            PreparedWithdrawalsRoot = new(Withdrawals);
            PreparedWithdrawalsRoot.Root.Bytes.CopyTo(inputSpan.Slice(position, Keccak.Size));
            position += Keccak.Size;
        }

        if (ParentBeaconBlockRoot is not null)
        {
            ParentBeaconBlockRoot.Bytes.CopyTo(inputSpan.Slice(position, Keccak.Size));
            position += Keccak.Size;
        }

        if (SlotNumber is not null)
        {
            BinaryPrimitives.WriteUInt64BigEndian(inputSpan.Slice(position, sizeof(ulong)), SlotNumber.Value);
            position += sizeof(ulong);
        }

        if (TargetGasLimit is not null)
        {
            BinaryPrimitives.WriteUInt64BigEndian(inputSpan.Slice(position, sizeof(ulong)), TargetGasLimit.Value);
            position += sizeof(ulong);
        }

        if (InclusionListTransactions is not null)
        {
            ComputeInclusionListDigest(InclusionListTransactions).BytesAsSpan.CopyTo(inputSpan.Slice(position, Keccak.Size));
            position += Keccak.Size;
        }

        // The lists decide what the build must include and, through each position's VERIFY budget fill, what it may
        // claim, so builds of the same block under different lists must not share a payload.
        if (InclusionLists is not null)
        {
            ComputeInclusionListsDigest(InclusionLists).BytesAsSpan.CopyTo(inputSpan.Slice(position, Keccak.Size));
            position += Keccak.Size;
        }

        return position;
    }

    /// <summary>A digest of <paramref name="inclusionLists"/> that keeps list boundaries, positions and entry order.</summary>
    /// <remarks>Every list and entry is length-prefixed, so <c>[[a], []]</c> and <c>[[], [a]]</c> cannot collide.
    /// Streamed: forkchoiceUpdated validates the lists' structure, not their total size.</remarks>
    internal static ValueHash256 ComputeInclusionListsDigest(byte[][][] inclusionLists)
    {
        Span<byte> lengthPrefix = stackalloc byte[sizeof(uint)];
        KeccakHash hash = KeccakHash.Create();
        BinaryPrimitives.WriteUInt32BigEndian(lengthPrefix, (uint)inclusionLists.Length);
        hash.Update(lengthPrefix);
        foreach (byte[][]? inclusionList in inclusionLists)
        {
            byte[][] entries = inclusionList ?? [];
            BinaryPrimitives.WriteUInt32BigEndian(lengthPrefix, (uint)entries.Length);
            hash.Update(lengthPrefix);
            foreach (byte[]? entry in entries)
            {
                byte[] bytes = entry ?? [];
                BinaryPrimitives.WriteUInt32BigEndian(lengthPrefix, (uint)bytes.Length);
                hash.Update(lengthPrefix);
                if (bytes.Length > 0) hash.Update(bytes);
            }
        }

        return hash.GenerateValueHash();
    }

    /// <summary>Largest buffer any inclusion list within the EIP-7805 aggregate bounds can need.</summary>
    private const long MaxPooledInclusionListDigestBuffer =
        Eip7805Constants.MaxAggregateInclusionListBytes
        + (long)Eip7805Constants.MaxAggregateInclusionListTransactions * sizeof(uint);

    internal static ValueHash256 ComputeInclusionListDigest(byte[][] inclusionListTransactions)
    {
        // Length-prefix each entry so [empty, tx1] and [tx1] don't collide on the same payload-id.
        long totalLength = 0;
        for (int i = 0; i < inclusionListTransactions.Length; i++)
            totalLength += sizeof(uint) + (long)(inclusionListTransactions[i]?.Length ?? 0);

        // forkchoiceUpdated keeps an oversized list rather than rejecting it, so stream anything past
        // the aggregate bounds instead of renting a buffer sized by the engine body cap.
        if (totalLength > MaxPooledInclusionListDigestBuffer)
            return ComputeInclusionListDigestStreaming(inclusionListTransactions);

        using ArrayPoolDisposableReturn _ = ArrayPoolDisposableReturn.Rent((int)totalLength, out byte[] buffer);
        Span<byte> span = buffer.AsSpan(0, (int)totalLength);
        int position = 0;
        for (int i = 0; i < inclusionListTransactions.Length; i++)
        {
            byte[] entry = inclusionListTransactions[i] ?? [];
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(position, sizeof(uint)), (uint)entry.Length);
            position += sizeof(uint);
            entry.CopyTo(span[position..]);
            position += entry.Length;
        }

        return ValueKeccak.Compute(span);
    }

    /// <summary>Same byte sequence and digest as the pooled path, assembled incrementally.</summary>
    internal static ValueHash256 ComputeInclusionListDigestStreaming(byte[][] inclusionListTransactions)
    {
        Span<byte> lengthPrefix = stackalloc byte[sizeof(uint)];
        KeccakHash hash = KeccakHash.Create();
        for (int i = 0; i < inclusionListTransactions.Length; i++)
        {
            byte[] entry = inclusionListTransactions[i] ?? [];
            BinaryPrimitives.WriteUInt32BigEndian(lengthPrefix, (uint)entry.Length);
            hash.Update(lengthPrefix);
            if (entry.Length > 0) hash.Update(entry);
        }

        return hash.GenerateValueHash();
    }

    /// <summary>
    /// Whether this FCU version supports the given fork (identified by its payload attributes version).
    /// General rule: FCU version must match the payload attributes version.
    /// </summary>
    private static bool IsSupportedFcuForkCombination(int fcuVersion, int payloadVersion) =>
        (fcuVersion, payloadVersion) switch
        {
            // Exception: FCUv2 also accepts Paris (V1) attributes for backward compatibility.
            (EngineApiVersions.Fcu.V2, PayloadAttributesVersions.V1) => true,
            _ => fcuVersion == payloadVersion
        };

    /// <summary>
    /// Validates that the payload attributes version is consistent with the FCU version and the fork indicated by the timestamp.
    /// </summary>
    /// <returns>
    /// <see cref="PayloadAttributesValidationResult.UnsupportedFork"/> — FCU version doesn't support this fork (post-Paris only);
    /// <see cref="PayloadAttributesValidationResult.InvalidPayloadAttributes"/> — attributes structure doesn't match the fork;
    /// <see cref="PayloadAttributesValidationResult.Success"/> — valid combination.
    /// </returns>
    private static PayloadAttributesValidationResult ValidateVersion(
        int fcuVersion,
        int actualVersion,
        int timestampVersion,
        string methodName,
        [NotNullWhen(false)] out string? error)
    {
        // Attributes structure doesn't match what the fork expects (e.g. V3 attrs sent when FCUv3 not yet activated in spec).
        if (actualVersion != timestampVersion)
        {
            error = $"{methodName}{timestampVersion} expected";
            bool unsupportedFork = timestampVersion >= PayloadAttributesVersions.V2
                && !IsSupportedFcuForkCombination(fcuVersion, timestampVersion);
            return unsupportedFork
                ? PayloadAttributesValidationResult.UnsupportedFork
                : PayloadAttributesValidationResult.InvalidPayloadAttributes;
        }

        // This FCU version doesn't support this fork at all (e.g. V3 attrs sent to FCUv2).
        if (!IsSupportedFcuForkCombination(fcuVersion, actualVersion))
        {
            error = $"{methodName}{fcuVersion} expected";
            return PayloadAttributesValidationResult.InvalidPayloadAttributes;
        }

        error = null;
        return PayloadAttributesValidationResult.Success;
    }

    public virtual PayloadAttributesValidationResult Validate(
        ISpecProvider specProvider,
        int fcuVersion,
        [NotNullWhen(false)] out string? error)
    {
        int actualVersion = this.GetVersion();
        IReleaseSpec spec = specProvider.GetSpec(ForkActivation.TimestampOnly(Timestamp));
        int timestampVersion = spec.ExpectedPayloadAttributesVersion();

        // When attrs are below the timestamp-implied version and the FCU doesn't accept this
        // combination (i.e. it's not the V2-accepts-V1 backward-compat case), report the
        // specific missing field rather than a generic version-mismatch.
        if (actualVersion < timestampVersion && !IsSupportedFcuForkCombination(fcuVersion, actualVersion))
        {
            string? fieldError = ValidateFields(timestampVersion, spec.IsEip8369Enabled);
            if (fieldError is not null)
            {
                error = fieldError;
                return PayloadAttributesValidationResult.InvalidPayloadAttributes;
            }
        }

        PayloadAttributesValidationResult result = ValidateVersion(
            fcuVersion,
            actualVersion,
            timestampVersion,
            "PayloadAttributesV",
            out error);

        if (result == PayloadAttributesValidationResult.Success)
        {
            error = ValidateFields(actualVersion, spec.IsEip8369Enabled);
            result = error is null
                ? PayloadAttributesValidationResult.Success
                : PayloadAttributesValidationResult.InvalidPayloadAttributes;
        }

        return result;
    }

    private string? ValidateFields(int actualVersion, bool separateInclusionLists)
    {
        if (Timestamp == 0) return $"{nameof(Timestamp)} must be provided";
        if (PrevRandao is null) return $"{nameof(PrevRandao)} must be provided";
        if (SuggestedFeeRecipient is null) return $"{nameof(SuggestedFeeRecipient)} must be provided";

        return actualVersion switch
        {
            >= PayloadAttributesVersions.V2 when Withdrawals is null => $"{nameof(Withdrawals)} must be provided",
            >= PayloadAttributesVersions.V2 when Array.Exists(Withdrawals, static w => w is null) => $"{nameof(Withdrawals)} must not contain null entries",
            >= PayloadAttributesVersions.V2 when GetWithdrawalsCountError(Withdrawals) is { } withdrawalsCountError => withdrawalsCountError,
            >= PayloadAttributesVersions.V3 when ParentBeaconBlockRoot is null => $"{nameof(ParentBeaconBlockRoot)} must be provided",
            >= PayloadAttributesVersions.V4 when SlotNumber is null => $"{nameof(SlotNumber)} must be provided",
            >= PayloadAttributesVersions.V4 when TargetGasLimit is null => $"{nameof(TargetGasLimit)} must be provided",
            >= PayloadAttributesVersions.V5 when separateInclusionLists => Core.InclusionLists.Validate(InclusionLists),
            // bogota.md PayloadAttributesV5 appends this field unconditionally; an empty array is valid,
            // an absent one is not.
            >= PayloadAttributesVersions.V5 when InclusionListTransactions is null => $"{nameof(InclusionListTransactions)} must be provided",
            _ => null
        };
    }

    /// <summary>Returns an error when <paramref name="withdrawals"/> exceed <see cref="BlockBodyDecoder.WithdrawalsCountLimit"/>, otherwise <see langword="null"/>.</summary>
    public static string? GetWithdrawalsCountError(Withdrawal[]? withdrawals) =>
        withdrawals?.Length > BlockBodyDecoder.WithdrawalsCountLimit.Limit
            ? $"Withdrawals count {withdrawals.Length} is over limit {BlockBodyDecoder.WithdrawalsCountLimit.Limit}"
            : null;
}

public enum PayloadAttributesValidationResult : byte { Success, InvalidPayloadAttributes, UnsupportedFork };

public static class PayloadAttributesExtensions
{
    public static int GetVersion(this PayloadAttributes executionPayload) =>
        executionPayload switch
        {
            { InclusionListTransactions: not null } or { InclusionLists: not null } => PayloadAttributesVersions.V5,
            { SlotNumber: not null } or { TargetGasLimit: not null } => PayloadAttributesVersions.V4,
            { ParentBeaconBlockRoot: not null } => PayloadAttributesVersions.V3,
            { Withdrawals: not null } => PayloadAttributesVersions.V2,
            _ => PayloadAttributesVersions.V1
        };

    public static int ExpectedPayloadAttributesVersion(this IReleaseSpec spec) =>
        spec switch
        {
            { IsEip7805Enabled: true } => PayloadAttributesVersions.V5,
            { IsEip7843Enabled: true } => PayloadAttributesVersions.V4,
            { IsEip4844Enabled: true } => PayloadAttributesVersions.V3,
            { WithdrawalsEnabled: true } => PayloadAttributesVersions.V2,
            _ => PayloadAttributesVersions.V1
        };
}

public static class PayloadAttributesVersions
{
    public const int V1 = 1; // Paris
    public const int V2 = 2; // Shanghai
    public const int V3 = 3; // Cancun/Prague/Osaka
    public const int V4 = 4; // Amsterdam
    public const int V5 = 5; // Bogota
}
