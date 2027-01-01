// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using CkzgLib;
using Nethermind.BeaconChain.Spec;
using Nethermind.BeaconChain.Types;
using Nethermind.Core.Crypto;
using Nethermind.Core.ExecutionRequest;
using Nethermind.Core.Extensions;
using Nethermind.Crypto;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Ssz;

namespace Nethermind.BeaconChain.Engine;

/// <summary>
/// Converts beacon-chain payload containers into the <c>engine_newPayloadV4</c> (Fulu block body)
/// and <c>engine_newPayloadV5</c> (Gloas execution payload envelope) parameter shapes.
/// </summary>
public static class PayloadConverter
{
    /// <summary>Maps the beacon <see cref="Types.ExecutionPayload"/> field-by-field onto the engine API <see cref="ExecutionPayloadV3"/>.</summary>
    public static ExecutionPayloadV3 ToExecutionPayloadV3(Types.ExecutionPayload payload)
    {
        SszTransaction[] transactions = payload.Transactions ?? [];
        byte[][] encodedTransactions = new byte[transactions.Length][];
        for (int i = 0; i < transactions.Length; i++)
        {
            encodedTransactions[i] = transactions[i].Bytes.AsArray();
        }

        return new ExecutionPayloadV3
        {
            ParentHash = payload.ParentHash!,
            FeeRecipient = payload.FeeRecipient!,
            StateRoot = payload.StateRoot!,
            ReceiptsRoot = payload.ReceiptsRoot!,
            LogsBloom = payload.LogsBloom!,
            PrevRandao = payload.PrevRandao!,
            BlockNumber = payload.BlockNumber,
            GasLimit = payload.GasLimit,
            GasUsed = payload.GasUsed,
            Timestamp = payload.Timestamp,
            ExtraData = payload.ExtraData ?? [],
            BaseFeePerGas = payload.BaseFeePerGas,
            BlockHash = payload.BlockHash!,
            Transactions = encodedTransactions,
            Withdrawals = ToCoreWithdrawals(payload.Withdrawals),
            BlobGasUsed = payload.BlobGasUsed,
            ExcessBlobGas = payload.ExcessBlobGas,
        };
    }

    /// <summary>
    /// Maps the Gloas <see cref="ExecutionPayloadGloas"/> (an envelope's payload) onto the engine API
    /// <see cref="ExecutionPayloadV4"/>: the V3 fields plus the EIP-7928 block access list, passed
    /// through as the RLP bytes the envelope carries, and the EIP-7843 slot number.
    /// </summary>
    public static ExecutionPayloadV4 ToExecutionPayloadV4(ExecutionPayloadGloas payload)
    {
        TransactionGloas[] transactions = payload.Transactions ?? [];
        byte[][] encodedTransactions = new byte[transactions.Length][];
        for (int i = 0; i < transactions.Length; i++)
        {
            encodedTransactions[i] = transactions[i].Bytes ?? [];
        }

        return new ExecutionPayloadV4
        {
            ParentHash = payload.ParentHash!,
            FeeRecipient = payload.FeeRecipient!,
            StateRoot = payload.StateRoot!,
            ReceiptsRoot = payload.ReceiptsRoot!,
            LogsBloom = payload.LogsBloom!,
            PrevRandao = payload.PrevRandao!,
            BlockNumber = payload.BlockNumber,
            GasLimit = payload.GasLimit,
            GasUsed = payload.GasUsed,
            Timestamp = payload.Timestamp,
            ExtraData = payload.ExtraData ?? [],
            BaseFeePerGas = payload.BaseFeePerGas,
            BlockHash = payload.BlockHash!,
            Transactions = encodedTransactions,
            Withdrawals = ToCoreWithdrawals(payload.Withdrawals),
            BlobGasUsed = payload.BlobGasUsed,
            ExcessBlobGas = payload.ExcessBlobGas,
            BlockAccessList = payload.BlockAccessList ?? [],
            SlotNumber = payload.SlotNumber,
        };
    }

    /// <summary>Maps an engine API <see cref="ExecutionPayloadV3"/>, as <c>engine_getPayloadV5</c> returns it, field-by-field onto the beacon <see cref="Types.ExecutionPayload"/>.</summary>
    /// <exception cref="InvalidDataException">The payload lacks the Deneb blob gas fields.</exception>
    public static Types.ExecutionPayload ToExecutionPayload(ExecutionPayloadV3 payload)
    {
        byte[][] transactions = payload.Transactions;
        SszTransaction[] sszTransactions = new SszTransaction[transactions.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            sszTransactions[i] = new SszTransaction { Bytes = transactions[i] };
        }

        return new Types.ExecutionPayload
        {
            ParentHash = payload.ParentHash,
            FeeRecipient = payload.FeeRecipient,
            StateRoot = payload.StateRoot,
            ReceiptsRoot = payload.ReceiptsRoot,
            LogsBloom = payload.LogsBloom,
            PrevRandao = payload.PrevRandao,
            BlockNumber = payload.BlockNumber,
            GasLimit = payload.GasLimit,
            GasUsed = payload.GasUsed,
            Timestamp = payload.Timestamp,
            ExtraData = payload.ExtraData,
            BaseFeePerGas = payload.BaseFeePerGas,
            BlockHash = payload.BlockHash,
            Transactions = sszTransactions,
            Withdrawals = ToSszWithdrawals(payload.Withdrawals ?? []),
            BlobGasUsed = payload.BlobGasUsed ?? throw new InvalidDataException("The payload has no blob_gas_used."),
            ExcessBlobGas = payload.ExcessBlobGas ?? throw new InvalidDataException("The payload has no excess_blob_gas."),
        };
    }

    /// <summary>Maps an engine API <see cref="ExecutionPayloadV4"/>, as <c>engine_getPayloadV6</c> returns it, field-by-field onto the beacon <see cref="ExecutionPayloadGloas"/>.</summary>
    /// <exception cref="InvalidDataException">The payload lacks a field Gloas requires.</exception>
    public static ExecutionPayloadGloas ToExecutionPayloadGloas(ExecutionPayloadV4 payload)
    {
        byte[][] transactions = payload.Transactions;
        TransactionGloas[] gloasTransactions = new TransactionGloas[transactions.Length];
        for (int i = 0; i < transactions.Length; i++)
        {
            gloasTransactions[i] = new TransactionGloas { Bytes = transactions[i] };
        }

        return new ExecutionPayloadGloas
        {
            ParentHash = payload.ParentHash,
            FeeRecipient = payload.FeeRecipient,
            StateRoot = payload.StateRoot,
            ReceiptsRoot = payload.ReceiptsRoot,
            LogsBloom = payload.LogsBloom,
            PrevRandao = payload.PrevRandao,
            BlockNumber = payload.BlockNumber,
            GasLimit = payload.GasLimit,
            GasUsed = payload.GasUsed,
            Timestamp = payload.Timestamp,
            ExtraData = payload.ExtraData,
            BaseFeePerGas = payload.BaseFeePerGas,
            BlockHash = payload.BlockHash,
            Transactions = gloasTransactions,
            Withdrawals = ToSszWithdrawals(payload.Withdrawals ?? []),
            BlobGasUsed = payload.BlobGasUsed ?? throw new InvalidDataException("The payload has no blob_gas_used."),
            ExcessBlobGas = payload.ExcessBlobGas ?? throw new InvalidDataException("The payload has no excess_blob_gas."),
            BlockAccessList = payload.BlockAccessList ?? throw new InvalidDataException("The payload has no block_access_list."),
            SlotNumber = payload.SlotNumber ?? throw new InvalidDataException("The payload has no slot_number."),
        };
    }

    /// <summary>The blob commitments of <paramref name="bundle"/>, checked to match the number of its blobs and cell proofs.</summary>
    /// <exception cref="InvalidDataException">The bundle's counts do not match, or a blob or proof has the wrong length.</exception>
    public static SszKzgCommitment[] ToCommitments(BlobsBundleV2 bundle)
    {
        if (bundle.Blobs.Length != bundle.Commitments.Length || bundle.Proofs.Length != bundle.Blobs.Length * Ckzg.CellsPerExtBlob)
            throw new InvalidDataException($"The blobs bundle has {bundle.Blobs.Length} blobs, {bundle.Commitments.Length} commitments and {bundle.Proofs.Length} cell proofs.");
        foreach (byte[] blob in bundle.Blobs)
        {
            if (blob.Length != Ckzg.BytesPerBlob) throw new InvalidDataException($"A blob is {blob.Length} bytes long.");
        }

        foreach (byte[] proof in bundle.Proofs)
        {
            if (proof.Length != Ckzg.BytesPerProof) throw new InvalidDataException($"A cell proof is {proof.Length} bytes long.");
        }

        SszKzgCommitment[] commitments = new SszKzgCommitment[bundle.Commitments.Length];
        for (int i = 0; i < commitments.Length; i++) commitments[i] = SszKzgCommitment.FromSpan(bundle.Commitments[i]);
        return commitments;
    }

    /// <summary>
    /// <c>compute_execution_block_hash</c> (gloas/p2p-interface.md): the hash of the execution block header that the envelope's payload, parent
    /// beacon block root and execution requests describe, the same header the engine hashes on <c>engine_newPayloadV5</c>.
    /// </summary>
    /// <returns>The block hash, or <c>null</c> when the withdrawals cannot form a block.</returns>
    public static Hash256? ComputeExecutionBlockHash(ExecutionPayloadEnvelope envelope)
    {
        ExecutionPayloadV4 payload = ToExecutionPayloadV4(envelope.Payload!);
        payload.ParentBeaconBlockRoot = envelope.ParentBeaconBlockRoot;
        payload.ExecutionRequests = ToExecutionRequestsList(envelope.ExecutionRequests);
        return payload.CalculateHashWithoutDecoding();
    }

    /// <summary>Maps the beacon withdrawals onto the engine API ones, as <c>PayloadAttributes</c> carries them.</summary>
    public static Core.Withdrawal[] ToCoreWithdrawals(ReadOnlySpan<SszWithdrawal> withdrawals)
    {
        Core.Withdrawal[] coreWithdrawals = new Core.Withdrawal[withdrawals.Length];
        for (int i = 0; i < withdrawals.Length; i++)
        {
            SszWithdrawal withdrawal = withdrawals[i];
            coreWithdrawals[i] = new Core.Withdrawal
            {
                Index = withdrawal.Index,
                ValidatorIndex = withdrawal.ValidatorIndex,
                Address = withdrawal.Address!,
                AmountInGwei = withdrawal.Amount,
            };
        }
        return coreWithdrawals;
    }

    private static SszWithdrawal[] ToSszWithdrawals(ReadOnlySpan<Core.Withdrawal> withdrawals)
    {
        SszWithdrawal[] sszWithdrawals = new SszWithdrawal[withdrawals.Length];
        for (int i = 0; i < withdrawals.Length; i++)
        {
            Core.Withdrawal withdrawal = withdrawals[i];
            sszWithdrawals[i] = new SszWithdrawal { Index = withdrawal.Index, ValidatorIndex = withdrawal.ValidatorIndex, Address = withdrawal.Address, Amount = withdrawal.AmountInGwei };
        }

        return sszWithdrawals;
    }

    /// <summary>The EIP-4844 <c>kzg_to_versioned_hash</c> over each commitment: SHA-256 with the first byte replaced by the version <c>0x01</c>.</summary>
    public static Hash256?[] ToBlobVersionedHashes(SszKzgCommitment[]? commitments)
    {
        if (commitments is null || commitments.Length == 0)
        {
            return [];
        }

        Hash256?[] hashes = new Hash256?[commitments.Length];
        for (int i = 0; i < commitments.Length; i++)
        {
            byte[] hash = new byte[Hash256.Size];
            KzgPolynomialCommitments.TryComputeCommitmentHashV1(commitments[i].AsSpan(), hash);
            hashes[i] = new Hash256(hash);
        }

        return hashes;
    }

    /// <summary>
    /// The Electra <c>get_execution_requests_list</c>: flat EIP-7685 encoding of the requests for
    /// <c>engine_newPayloadV4</c> — one <c>request_type || ssz_serialize(request_data)</c> element
    /// per non-empty list, in ascending request-type order.
    /// </summary>
    public static byte[][] ToExecutionRequestsList(ExecutionRequests? requests)
    {
        if (requests is null)
        {
            return [];
        }

        List<byte[]> list = [with(3)];
        AppendRequests(list, ExecutionRequestType.Deposit, requests.Deposits);
        AppendRequests(list, ExecutionRequestType.WithdrawalRequest, requests.Withdrawals);
        AppendRequests(list, ExecutionRequestType.ConsolidationRequest, requests.Consolidations);
        return list.ToArray();
    }

    /// <summary>
    /// The Electra <c>get_execution_requests</c>: the requests of a flat EIP-7685 list, as <c>engine_getPayloadV5</c> returns it.
    /// </summary>
    /// <exception cref="InvalidDataException">
    /// An element names an unknown type, has no data, breaks the strictly ascending type order, or holds more requests than its list allows
    /// or data that does not decode.
    /// </exception>
    public static ExecutionRequests ToExecutionRequests(ReadOnlySpan<byte[]> requests)
    {
        ExecutionRequests decoded = new() { Deposits = [], Withdrawals = [], Consolidations = [] };
        int previousType = -1;
        foreach (byte[] request in requests)
        {
            if (request.Length < 2 || request[0] <= previousType)
                throw new InvalidDataException($"Execution request list element of type {(request.Length == 0 ? "none" : request[0])} is empty or out of ascending type order.");
            previousType = request[0];
            ReadOnlySpan<byte> data = request.AsSpan(1);
            switch ((ExecutionRequestType)request[0])
            {
                case ExecutionRequestType.Deposit:
                    decoded.Deposits = DecodeRequests<DepositRequest>(data, MaxDepositRequestsPerPayload);
                    break;
                case ExecutionRequestType.WithdrawalRequest:
                    decoded.Withdrawals = DecodeRequests<WithdrawalRequest>(data, MaxWithdrawalRequestsPerPayload);
                    break;
                case ExecutionRequestType.ConsolidationRequest:
                    decoded.Consolidations = DecodeRequests<ConsolidationRequest>(data, MaxConsolidationRequestsPerPayload);
                    break;
                default:
                    throw new InvalidDataException($"Execution request type {request[0]} is not an Electra request type.");
            }
        }

        return decoded;
    }

    /// <summary>The Gloas <c>get_execution_requests</c>: <see cref="ToExecutionRequests"/> with the EIP-8282 builder requests, as <c>engine_getPayloadV6</c> returns them.</summary>
    /// <exception cref="InvalidDataException">As for <see cref="ToExecutionRequests"/>.</exception>
    public static ExecutionRequestsGloas ToExecutionRequestsGloas(ReadOnlySpan<byte[]> requests)
    {
        // The list is in ascending type order, so the builder requests come last.
        int electraCount = 0;
        while (electraCount < requests.Length && requests[electraCount] is [<= (byte)ExecutionRequestType.ConsolidationRequest, ..]) electraCount++;
        ExecutionRequests electra = ToExecutionRequests(requests[..electraCount]);
        ExecutionRequestsGloas decoded = new()
        {
            Deposits = electra.Deposits,
            Withdrawals = electra.Withdrawals,
            Consolidations = electra.Consolidations,
            BuilderDeposits = [],
            BuilderExits = [],
        };
        int previousType = (int)ExecutionRequestType.ConsolidationRequest;
        foreach (byte[] request in requests[electraCount..])
        {
            if (request.Length < 2 || request[0] <= previousType)
                throw new InvalidDataException($"Execution request list element of type {(request.Length == 0 ? "none" : request[0])} is empty or out of ascending type order.");
            previousType = request[0];
            ReadOnlySpan<byte> data = request.AsSpan(1);
            switch ((ExecutionRequestType)request[0])
            {
                case ExecutionRequestType.BuilderDepositRequest:
                    decoded.BuilderDeposits = DecodeRequests<BuilderDepositRequest>(data, Presets.MaxBuilderDepositRequestsPerPayload);
                    break;
                case ExecutionRequestType.BuilderExitRequest:
                    decoded.BuilderExits = DecodeRequests<BuilderExitRequest>(data, Presets.MaxBuilderExitRequestsPerPayload);
                    break;
                default:
                    throw new InvalidDataException($"Execution request type {request[0]} is not a Gloas request type.");
            }
        }

        return decoded;
    }

    // The list limits of the Electra ExecutionRequests container.
    private const int MaxDepositRequestsPerPayload = 8192;
    private const int MaxWithdrawalRequestsPerPayload = 16;
    private const int MaxConsolidationRequestsPerPayload = 2;

    private static T[] DecodeRequests<T>(ReadOnlySpan<byte> data, int limit) where T : ISszCodec<T>
    {
        T.Decode(data, out T[] items);
        return items.Length <= limit ? items : throw new InvalidDataException($"{items.Length} {typeof(T).Name}s exceed the limit of {limit}.");
    }

    /// <summary>
    /// The Gloas <c>get_execution_requests_list</c> for <c>engine_newPayloadV5</c>: the Electra three
    /// plus the EIP-8282 builder deposit (<c>0x03</c>) and builder exit (<c>0x04</c>) requests, still
    /// one element per non-empty list in ascending request-type order.
    /// </summary>
    public static byte[][] ToExecutionRequestsList(ExecutionRequestsGloas? requests)
    {
        if (requests is null)
        {
            return [];
        }

        List<byte[]> list = [with(5)];
        AppendRequests(list, ExecutionRequestType.Deposit, requests.Deposits);
        AppendRequests(list, ExecutionRequestType.WithdrawalRequest, requests.Withdrawals);
        AppendRequests(list, ExecutionRequestType.ConsolidationRequest, requests.Consolidations);
        AppendRequests(list, ExecutionRequestType.BuilderDepositRequest, requests.BuilderDeposits);
        AppendRequests(list, ExecutionRequestType.BuilderExitRequest, requests.BuilderExits);
        return list.ToArray();
    }

    private static void AppendRequests<T>(List<byte[]> list, ExecutionRequestType type, T[]? items) where T : ISszCodec<T>
    {
        if (items is null || items.Length == 0)
        {
            return;
        }

        // The request items are fixed-size containers, so the SSZ list serialization is their concatenation.
        byte[] encoded = new byte[1 + T.GetLength(items)];
        encoded[0] = (byte)type;
        T.Encode(encoded.AsSpan(1), items);
        list.Add(encoded);
    }
}
