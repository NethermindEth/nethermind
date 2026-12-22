// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Crypto;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Merge.Plugin.Data;

public interface IExecutionPayloadParams
{
    ExecutionPayload ExecutionPayload { get; }
    byte[][]? ExecutionRequests { get; set; }
    byte[][]? InclusionListTransactions { get; set; }
    ValidationResult ValidateParams(IReleaseSpec spec, int version, out string? error);

    /// <summary>Validates request parameters and bounds the transaction count before decoding when supported.</summary>
    /// <remarks>The default preserves validation behavior for existing plugin implementations.</remarks>
    /// <param name="latestValidHash">The latest valid ancestor known when the guard rejects a payload with a correct block hash and decodable transactions; otherwise <c>null</c>.</param>
    internal ValidationResult ValidateParams(IReleaseSpec spec, int version, PayloadTransactionCountGuard? transactionCountGuard, out string? error, out Hash256? latestValidHash, Action? startTransactionWork = null)
    {
        latestValidHash = null;
        ValidationResult result = ValidateParams(spec, version, out error);
        if (result != ValidationResult.Success || transactionCountGuard is null ||
            transactionCountGuard.IsWithinParentGasLimit(ExecutionPayload, spec, out error, out latestValidHash))
        {
            return result;
        }

        latestValidHash = NameIfWellFormed(ExecutionPayload, latestValidHash);
        return ValidationResult.Invalid;
    }

    /// <summary>Keeps <paramref name="latestValidHash"/> only when the payload's block hash is correct and its transactions decode.</summary>
    /// <remarks>
    /// execution-apis paris.md and shanghai.md: a payload with invalid transaction entries or a wrong block hash gets a <c>null</c> latest valid hash.
    /// The transactions are checked only after the hash matches, and the payload keeps no decoded transactions.
    /// </remarks>
    internal static Hash256? NameIfWellFormed(ExecutionPayload payload, Hash256? latestValidHash) =>
        latestValidHash is not null && payload.CalculateHashWithoutDecoding() == payload.BlockHash && TxsDecoder.AreDecodable(payload.Transactions) ? latestValidHash : null;
}

public enum ValidationResult : byte { Success, Fail, Invalid };

public class ExecutionPayloadParams(
    byte[][]? executionRequests = null,
    byte[][]? inclusionListTransactions = null)
{
    /// <summary>
    /// Gets or sets <see cref="ExecutionRequests"/> as defined in
    /// <see href="https://eips.ethereum.org/EIPS/eip-7685">EIP-7685</see>.
    /// </summary>
    public byte[][]? ExecutionRequests { get; set; } = executionRequests;

    /// <summary>Inclusion-list entries as defined in <see href="https://eips.ethereum.org/EIPS/eip-7805">EIP-7805</see>.</summary>
    public byte[][]? InclusionListTransactions { get; set; } = inclusionListTransactions;

    protected ValidationResult ValidateInitialParams(IReleaseSpec spec, out string? error)
    {
        error = null;
        if (spec.RequestsEnabled)
        {
            if (ExecutionRequests is null)
            {
                error = "Execution requests must be set";
                return ValidationResult.Fail;
            }

            // verification of the requests
            byte[][]? requests = ExecutionRequests;
            int previousTypeId = -1;
            for (int i = 0; i < requests.Length; i++)
            {
                byte[]? request = requests[i];
                if (request is null || request.Length <= 1)
                {
                    error = "Execution request data must be longer than 1 byte";
                    return ValidationResult.Fail;
                }

                int requestTypeId = request[0];
                if (requestTypeId <= previousTypeId)
                {
                    error = "Execution requests must not contain duplicates and be ordered by request_type in ascending order";
                    return ValidationResult.Fail;
                }

                previousTypeId = requestTypeId;
            }
        }

        if (spec.InclusionListsEnabled)
        {
            if (InclusionListTransactions is null)
            {
                error = "Inclusion list must be set";
                return ValidationResult.Fail;
            }

            // Count is bounded separately from bytes: an empty entry costs no bytes but still allocates a slot.
            if (InclusionListTransactions.Length > Eip7805Constants.MaxAggregateInclusionListTransactions)
            {
                error = "Inclusion list exceeds the maximum number of transactions";
                return ValidationResult.Fail;
            }

            long totalBytes = 0;
            for (int i = 0; i < InclusionListTransactions.Length; i++)
                totalBytes += InclusionListTransactions[i]?.Length ?? 0;
            if (totalBytes > Eip7805Constants.MaxAggregateInclusionListBytes)
            {
                error = "Inclusion list exceeds the maximum aggregate size";
                return ValidationResult.Fail;
            }
        }

        return ValidationResult.Success;
    }
}

public class ExecutionPayloadParams<TVersionedExecutionPayload>(
    TVersionedExecutionPayload executionPayload,
    Hash256?[]? blobVersionedHashes,
    Hash256? parentBeaconBlockRoot,
    byte[][]? executionRequests = null,
    byte[][]? inclusionListTransactions = null)
    : ExecutionPayloadParams(executionRequests, inclusionListTransactions), IExecutionPayloadParams where TVersionedExecutionPayload : ExecutionPayload
{
    public TVersionedExecutionPayload ExecutionPayload => executionPayload;

    ExecutionPayload IExecutionPayloadParams.ExecutionPayload => ExecutionPayload;

    public Hash256?[]? BlobVersionedHashes => blobVersionedHashes;

    public Hash256? ParentBeaconBlockRoot => parentBeaconBlockRoot;

    public ValidationResult ValidateParams(IReleaseSpec spec, int version, out string? error) =>
        ((IExecutionPayloadParams)this).ValidateParams(spec, version, null, out error, out _);

    /// <inheritdoc/>
    ValidationResult IExecutionPayloadParams.ValidateParams(IReleaseSpec spec, int version, PayloadTransactionCountGuard? transactionCountGuard, out string? error, out Hash256? latestValidHash, Action? startTransactionWork)
    {
        latestValidHash = null;
        ValidationResult result = ValidateInitialParams(spec, out error);
        if (result != ValidationResult.Success)
        {
            return result;
        }

        result = ValidateEngineApiVersionParams(spec, version, out error);
        if (result != ValidationResult.Success)
        {
            return result;
        }

        if (parentBeaconBlockRoot is null)
        {
            error = "Parent beacon block root must be set";
            return ValidationResult.Fail;
        }

        bool isParentUnknown = false;
        ulong boundedGasLimit = executionPayload.GasLimit;
        if (transactionCountGuard is not null && !transactionCountGuard.IsWithinParentGasLimit(executionPayload, spec, out error, out latestValidHash, out isParentUnknown, out boundedGasLimit))
        {
            // execution-apis amsterdam.md: a malformed access list gets a null latest valid hash.
            if (latestValidHash is not null && spec.BlockLevelAccessListsEnabled &&
                executionPayload.BlockAccessList is { } encodedAccessList &&
                !ExecutionPayloadV4.IsWellFormed(encodedAccessList, out _, out string? accessListError))
            {
                error = accessListError;
                latestValidHash = null;
                return ValidationResult.Invalid;
            }

            executionPayload.ParentBeaconBlockRoot = parentBeaconBlockRoot;
            latestValidHash = IExecutionPayloadParams.NameIfWellFormed(executionPayload, latestValidHash);
            return ValidationResult.Invalid;
        }

        bool isEmptyPreForkV4 = version == EngineApiVersions.NewPayload.V4 &&
            !spec.BlockLevelAccessListsEnabled &&
            executionPayload.BlockAccessList is { Length: 0 };
        if (executionPayload.BlockAccessList is { } encodedBlockAccessList)
        {
            // A pre-fork V4 payload can use empty bytes while its header still carries the
            // forbidden BAL hash. Block reconstruction must classify that as INVALID.
            if (!isEmptyPreForkV4)
            {
                if (!ExecutionPayloadV4.HasCompleteRlpListEnvelope(encodedBlockAccessList))
                {
                    error = "Error decoding block access list: Must be a complete RLP list";
                    return ValidationResult.Invalid;
                }

                bool isOverItemLimit = false;
                bool decoded = executionPayload is ExecutionPayloadV4 executionPayloadV4
                    ? isParentUnknown
                        ? executionPayloadV4.TryDeferBlockAccessListDecode(Eip7928Constants.MaxItems(executionPayload.GasLimit, spec), out error)
                        : executionPayloadV4.TryDecodeBlockAccessList(Eip7928Constants.MaxItems(boundedGasLimit, spec), out _, out error, out isOverItemLimit, startTransactionWork)
                    : ExecutionPayloadV4.TryDecodeBlockAccessList(encodedBlockAccessList, Eip7928Constants.MaxItems(boundedGasLimit, spec), out _, out error, out isOverItemLimit);
                if (!decoded)
                {
                    if (isOverItemLimit)
                    {
                        executionPayload.ParentBeaconBlockRoot = parentBeaconBlockRoot;
                        latestValidHash = IExecutionPayloadParams.NameIfWellFormed(executionPayload, transactionCountGuard?.GetLatestValidHashOfInvalidChild(executionPayload.ParentHash));
                    }

                    return ValidationResult.Invalid;
                }
            }
        }
        else if (version == EngineApiVersions.NewPayload.V4)
        {
            startTransactionWork?.Invoke();
        }

        Result<Transaction[]> transactionDecodingResult = executionPayload.TryGetTransactions();
        if (transactionDecodingResult.IsError)
        {
            error = transactionDecodingResult.Error;
            return ValidationResult.Invalid;
        }

        if (!FlattenedHashesEqual(transactionDecodingResult.Data, blobVersionedHashes))
        {
            error = "Blob versioned hashes do not match";
            return ValidationResult.Invalid;
        }

        executionPayload.ParentBeaconBlockRoot = parentBeaconBlockRoot;

        if (isEmptyPreForkV4)
        {
            Result<Block> reconstructedBlock = executionPayload.TryGetBlock();
            if (reconstructedBlock.IsError)
            {
                error = reconstructedBlock.Error;
                return ValidationResult.Invalid;
            }

            if (reconstructedBlock.Data.Header.CalculateValueHash() == executionPayload.BlockHash)
            {
                error = "Block access list must not be set before engine_newPayloadV5";
                return ValidationResult.Fail;
            }
        }

        error = null;
        return ValidationResult.Success;
    }

    private ValidationResult ValidateEngineApiVersionParams(IReleaseSpec spec, int version, out string? error)
    {
        if (spec.WithdrawalsEnabled && executionPayload.Withdrawals is null)
        {
            error = "Withdrawals must be set";
            return ValidationResult.Fail;
        }

        if (executionPayload.GetWithdrawalEntryError() is { } withdrawalEntryError)
        {
            error = withdrawalEntryError;
            return ValidationResult.Fail;
        }

        if (spec.IsEip4844Enabled && executionPayload.BlobGasUsed is null)
        {
            error = "Blob gas used must be set";
            return ValidationResult.Fail;
        }

        if (spec.IsEip4844Enabled && executionPayload.ExcessBlobGas is null)
        {
            error = "Excess blob gas must be set";
            return ValidationResult.Fail;
        }

        if (version < EngineApiVersions.NewPayload.V4 && executionPayload.BlockAccessList is not null)
        {
            error = "Block access list must not be set before engine_newPayloadV4";
            return ValidationResult.Fail;
        }

        if (version == EngineApiVersions.NewPayload.V4 &&
            executionPayload.BlockAccessList is { Length: > 0 })
        {
            error = "Block access list must not be set before engine_newPayloadV5";
            return ValidationResult.Fail;
        }

        if (version < EngineApiVersions.NewPayload.V5)
        {
            if (executionPayload.SlotNumber is not null)
            {
                error = "Slot number must not be set before engine_newPayloadV5";
                return ValidationResult.Fail;
            }
        }

        if (spec.BlockLevelAccessListsEnabled && executionPayload.BlockAccessList is null)
        {
            error = "Block access list must be set";
            return ValidationResult.Fail;
        }

        if (spec.IsEip7843Enabled && executionPayload.SlotNumber is null)
        {
            error = "Slot number must be set";
            return ValidationResult.Fail;
        }

        // Runs after the fork checks above, which also guard payloads not bound from JSON and keep their messages.
        if (executionPayload.HasUnboundField)
        {
            error = executionPayload.UnboundFieldError;
            return ValidationResult.Fail;
        }

        if (spec.IsEip4844Enabled && blobVersionedHashes is null)
        {
            error = "Blob versioned hashes must not be null";
            return ValidationResult.Fail;
        }

        error = null;
        return ValidationResult.Success;
    }

    private static bool FlattenedHashesEqual(Transaction[] transactions, ReadOnlySpan<Hash256?> expected)
    {
        int expectedIndex = 0;
        for (int txIndex = 0; txIndex < transactions.Length; txIndex++)
        {
            byte[]?[]? hashes = transactions[txIndex].BlobVersionedHashes;
            if (hashes is null || hashes.Length == 0) continue;

            for (int hashIndex = 0; hashIndex < hashes.Length; hashIndex++)
            {
                if (expectedIndex >= expected.Length) return false;
                ReadOnlySpan<byte> expectedBytes = expected[expectedIndex] is { } expectedHash ? expectedHash.Bytes : default;
                if (!hashes[hashIndex].AsSpan().SequenceEqual(expectedBytes))
                {
                    return false;
                }
                expectedIndex++;
            }
        }

        return expectedIndex == expected.Length;
    }
}

/// <summary>An EIP-7805 newPayload request, distinguished by type because <see cref="ExecutionPayloadV4"/>
/// spans two forks and shared handlers have nothing else to tell them apart by.</summary>
public sealed class InclusionListExecutionPayloadParams(
    ExecutionPayloadV4 executionPayload,
    Hash256?[]? blobVersionedHashes,
    Hash256? parentBeaconBlockRoot,
    byte[][]? executionRequests,
    byte[][]? inclusionListTransactions)
    : ExecutionPayloadParams<ExecutionPayloadV4>(
        executionPayload, blobVersionedHashes, parentBeaconBlockRoot, executionRequests, inclusionListTransactions);
