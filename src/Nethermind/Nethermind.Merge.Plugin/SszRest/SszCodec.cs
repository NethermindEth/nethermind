// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using Nethermind.Consensus.Stateless;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Consensus.Producers;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Merge.Plugin.Handlers;
using Nethermind.Merge.Plugin.SszRest.Handlers;
using Nethermind.Serialization.Ssz;

namespace Nethermind.Merge.Plugin.SszRest;

public static class SszCodec
{
    private const int ValidationErrorMaxBytes = 1024;

    /// <summary>Encode directly into the writer's buffer (no intermediate alloc); returns bytes written.</summary>
    private static int EncodeToWriter<T>(T value, IBufferWriter<byte> writer) where T : ISszCodec<T>
    {
        int length = T.GetLength(value);
        Span<byte> dst = writer.GetSpan(length)[..length];
        T.Encode(dst, value);
        writer.Advance(length);
        return length;
    }

    public static int EncodePayloadStatus(PayloadStatusV1 ps, IBufferWriter<byte> writer)
        => EncodeToWriter(BuildPayloadStatusWire(ps), writer);

    public static int EncodePayloadStatusV2(PayloadStatusV2 ps, IBufferWriter<byte> writer)
        => EncodeToWriter(BuildPayloadStatusV2Wire(ps), writer);

    private static PayloadStatusV2Wire BuildPayloadStatusV2Wire(PayloadStatusV2 ps)
    {
        PayloadStatusWire baseWire = BuildPayloadStatusWire(ps);
        return new PayloadStatusV2Wire
        {
            Status = baseWire.Status,
            LatestValidHash = baseWire.LatestValidHash,
            ValidationError = baseWire.ValidationError,
            // Optional[bool] = List[byte, 1]: empty for null, else a single 0/1 byte.
            InclusionListSatisfied = ps.InclusionListSatisfied is { } satisfied ? [satisfied ? (byte)1 : (byte)0] : []
        };
    }

    public static int EncodeForkchoiceUpdatedResponseV2(ForkchoiceUpdatedV2Result resp, IBufferWriter<byte> writer)
        => EncodeToWriter(new ForkchoiceUpdatedResponseWireV2
        {
            PayloadStatus = BuildPayloadStatusV2Wire(resp.PayloadStatus),
            PayloadId = BuildPayloadIdList(resp.PayloadId)
        }, writer);

    public static int EncodeInclusionListResponse(InclusionListBytes inclusionList, IBufferWriter<byte> writer)
    {
        int count = inclusionList.Count;
        SszTransaction[] txs = new SszTransaction[count];
        for (int i = 0; i < count; i++)
            txs[i] = new SszTransaction { Bytes = inclusionList[i].AsReadOnlyMemory() };
        return EncodeToWriter(new InclusionListResponseWire { Transactions = txs }, writer);
    }

    public static int EncodeNewPayloadWithWitnessResponse(PayloadStatusV1 ps, Witness? witness, IBufferWriter<byte> writer)
    {
        bool hasWitness = witness is not null && ps.Status == PayloadStatus.Valid;
        return EncodeToWriter(new PayloadStatusWithWitnessWire
        {
            PayloadStatus = BuildPayloadStatusWire(ps),
            Witness = hasWitness ? [BuildExecutionWitnessV1Wire(witness!)] : []
        }, writer);
    }

    /// <summary>Test helper: round-trip decode of PayloadStatusWithWitness SSZ output.</summary>
    public static (byte Status, Hash256? LatestValidHash, bool WitnessPresent)
        DecodeNewPayloadWithWitnessResponse(ReadOnlySpan<byte> data)
    {
        PayloadStatusWithWitnessWire.Decode(data, out PayloadStatusWithWitnessWire wire);
        Hash256? latestValidHash = wire.PayloadStatus.LatestValidHash is { Length: > 0 } lvh ? lvh[0] : null;
        bool witnessPresent = wire.Witness is { Length: > 0 };
        return (wire.PayloadStatus.Status, latestValidHash, witnessPresent);
    }

    private static ExecutionWitnessV1Wire BuildExecutionWitnessV1Wire(Witness witness)
    {
        return new ExecutionWitnessV1Wire
        {
            State = ToWitnessItems(witness.State, SszRestLimits.MaxWitnessItems, SszRestLimits.MaxBytesPerWitnessNode, static bytes => new SszWitnessNode { Bytes = bytes }),
            Codes = ToWitnessItems(witness.Codes, SszRestLimits.MaxWitnessItems, SszRestLimits.MaxBytesPerCode, static bytes => new SszWitnessCode { Bytes = bytes }),
            Headers = ToWitnessItems(witness.Headers, SszRestLimits.MaxWitnessHeaders, SszRestLimits.MaxBytesPerHeader, static bytes => new SszWitnessHeader { Bytes = bytes })
        };

        // Checked before encoding so the overflow surfaces as a server error: the encoder's own
        // InvalidDataException is what the middleware maps to a client-side ssz-decode-error.
        static T[] ToWitnessItems<T>(IOwnedReadOnlyList<byte[]> items, int maxCount, int maxItemBytes, Func<byte[], T> wrap)
        {
            if (items.Count > maxCount)
                throw new InvalidOperationException($"Witness has {items.Count} {typeof(T).Name} items, above the SSZ bound of {maxCount}");

            T[] result = new T[items.Count];
            for (int i = 0; i < items.Count; i++)
            {
                if (items[i].Length > maxItemBytes)
                    throw new InvalidOperationException($"Witness {typeof(T).Name} item of {items[i].Length} bytes is above the SSZ bound of {maxItemBytes}");
                result[i] = wrap(items[i]);
            }
            return result;
        }
    }

    // ByteVector[8] transmitted as-is: the spec treats payload_id as opaque bytes, not a uint64.
    private static SszPayloadId[] BuildPayloadIdList(string? payloadId)
    {
        if (payloadId is null) return [];
        ReadOnlySpan<char> hex = payloadId.AsSpan();
        if (hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = hex[2..];
        if (hex.Length != 16)
            throw new InvalidOperationException($"Invalid payload id '{payloadId}': expected 16 hex chars, got {hex.Length}");
        byte[] idBytes = new byte[8];
        Bytes.FromHexString(hex, idBytes);
        return [new SszPayloadId { Bytes = idBytes }];
    }

    public static int EncodeForkchoiceUpdatedResponse(ForkchoiceUpdatedV1Result resp, IBufferWriter<byte> writer)
        => EncodeToWriter(new ForkchoiceUpdatedResponseWire
        {
            PayloadStatus = BuildPayloadStatusWire(resp.PayloadStatus),
            PayloadId = BuildPayloadIdList(resp.PayloadId)
        }, writer);

    internal static ForkchoiceStateV1 ForkchoiceStateV1FromWire(ForkchoiceStateWire w) => new(
        headBlockHash: w.HeadBlockHash,
        finalizedBlockHash: w.FinalizedBlockHash,
        safeBlockHash: w.SafeBlockHash);


    public static int EncodeBuiltPayloadParis(GetPayloadV2Result? r, IBufferWriter<byte> writer)
        => EncodeToWriter(new BuiltPayloadParisWire
        {
            ExecutionPayload = new SszExecutionPayloadV1(r!.ExecutionPayload),
            BlockValue = r.BlockValue
        }, writer);

    public static int EncodeGetPayloadV2Response(GetPayloadV2Result? r, IBufferWriter<byte> writer)
        => EncodeToWriter(new GetPayloadResponseV2Wire
        {
            ExecutionPayload = new SszExecutionPayloadV2(r!.ExecutionPayload),
            BlockValue = r.BlockValue
        }, writer);

    public static int EncodeGetPayloadV3Response(GetPayloadV3Result? r, IBufferWriter<byte> writer)
        => EncodeToWriter(new GetPayloadResponseV3Wire
        {
            ExecutionPayload = new SszExecutionPayloadV3(r!.ExecutionPayload),
            BlockValue = r.BlockValue,
            BlobsBundle = r.BlobsBundle.ToWire(),
            ShouldOverrideBuilder = r.ShouldOverrideBuilder
        }, writer);

    public static int EncodeGetPayloadV4Response(GetPayloadV4Result? r, IBufferWriter<byte> writer)
        => EncodeToWriter(new GetPayloadResponseV4Wire
        {
            ExecutionPayload = new SszExecutionPayloadV3(r!.ExecutionPayload),
            BlockValue = r.BlockValue,
            BlobsBundle = r.BlobsBundle.ToWire(),
            ExecutionRequests = r.ExecutionRequests.ToExecutionRequestsWire(),
            ShouldOverrideBuilder = r.ShouldOverrideBuilder
        }, writer);

    public static int EncodeGetPayloadV5Response(GetPayloadV5Result? r, IBufferWriter<byte> writer)
        => EncodeToWriter(new GetPayloadResponseV5Wire
        {
            ExecutionPayload = new SszExecutionPayloadV3(r!.ExecutionPayload),
            BlockValue = r.BlockValue,
            BlobsBundle = r.BlobsBundle.ToWire(),
            ExecutionRequests = r.ExecutionRequests.ToExecutionRequestsWire(),
            ShouldOverrideBuilder = r.ShouldOverrideBuilder
        }, writer);

    public static int EncodeGetPayloadV6Response(GetPayloadV6Result? r, IBufferWriter<byte> writer)
        => EncodeToWriter(BuildGetPayloadResponseV6Wire(r!), writer);

    public static int EncodeGetPayloadWithWitnessV6Response(GetPayloadV6Result r, Witness witness, IBufferWriter<byte> writer)
        => EncodeToWriter(new BuiltPayloadWithWitnessV6Wire
        {
            BuiltPayload = BuildGetPayloadResponseV6Wire(r),
            Witness = BuildExecutionWitnessV1Wire(witness)
        }, writer);

    private static GetPayloadResponseV6Wire BuildGetPayloadResponseV6Wire(GetPayloadV6Result r) => new()
    {
        ExecutionPayload = new SszExecutionPayloadV4(r.ExecutionPayload),
        BlockValue = r.BlockValue,
        BlobsBundle = r.BlobsBundle.ToWire(),
        ExecutionRequests = r.ExecutionRequests.ToExecutionRequestsWire(),
        ShouldOverrideBuilder = r.ShouldOverrideBuilder
    };

    public static int EncodeGetPayloadV7Response(GetPayloadV7Result? r, IBufferWriter<byte> writer)
        => EncodeToWriter(new GetPayloadResponseV7Wire
        {
            ExecutionPayload = new SszExecutionPayloadV4(r!.ExecutionPayload),
            BlockValue = r.BlockValue,
            BlobsBundle = r.BlobsBundle.ToWire(),
            ExecutionRequests = r.ExecutionRequests.ToExecutionRequestsWire(),
            ShouldOverrideBuilder = r.ShouldOverrideBuilder,
            OmissionClaims = r.OmissionClaims.ToWire()
        }, writer);

    public static byte[][] DecodeGetBlobsRequest(ReadOnlySequence<byte> buf)
    {
        GetBlobsRequestWire.Decode(buf, out GetBlobsRequestWire wire);
        if (wire.VersionedHashes is null) return [];
        byte[][] result = new byte[wire.VersionedHashes.Length][];
        for (int i = 0; i < result.Length; i++)
            result[i] = wire.VersionedHashes[i].Bytes.ToArray();
        return result;
    }

    public static int EncodeGetBlobsV1Response(IReadOnlyList<BlobAndProofV1?> blobs, IBufferWriter<byte> writer)
    {
        int count = blobs.Count;
        BlobV1EntryWire[] arr = new BlobV1EntryWire[count];
        for (int i = 0; i < count; i++)
        {
            BlobAndProofV1? b = blobs[i];
            arr[i] = b is null
                ? new BlobV1EntryWire { Available = false, Contents = default }
                : new BlobV1EntryWire { Available = true, Contents = new() { Blob = b.Blob, Proof = b.Proof } };
        }
        return EncodeToWriter(new GetBlobsV1ResponseWire { Entries = arr }, writer);
    }

    public static int EncodeGetBlobsV2Response(IReadOnlyList<BlobAndProofV2?> blobs, IBufferWriter<byte> writer)
    {
        int count = blobs.Count;
        BlobV2EntryWire[] arr = new BlobV2EntryWire[count];
        for (int i = 0; i < count; i++)
        {
            BlobAndProofV2? b = blobs[i];
            arr[i] = b is null
                ? new BlobV2EntryWire { Available = false, Contents = default }
                : new BlobV2EntryWire { Available = true, Contents = new() { Blob = b.Blob, Proofs = b.Proofs.ToKzgWire() } };
        }
        return EncodeToWriter(new GetBlobsV2ResponseWire { Entries = arr }, writer);
    }

    // V3 entry shape is byte-identical to V2; only response-level semantics differ.
    public static int EncodeGetBlobsV3Response(IReadOnlyList<BlobAndProofV2?> blobs, IBufferWriter<byte> writer)
        => EncodeGetBlobsV2Response(blobs, writer);

    public static (byte[][] hashes, System.Collections.BitArray indices) DecodeGetBlobsV4Request(ReadOnlySequence<byte> buf)
    {
        GetBlobsV4RequestWire.Decode(buf, out GetBlobsV4RequestWire wire);
        if (wire.BlobVersionedHashes is null) return ([], new System.Collections.BitArray(128));
        byte[][] hashes = new byte[wire.BlobVersionedHashes.Length][];
        for (int i = 0; i < hashes.Length; i++)
            hashes[i] = wire.BlobVersionedHashes[i].Bytes.ToArray();
        return (hashes, wire.IndicesBitarray ?? new System.Collections.BitArray(128));
    }

    public static int EncodeGetBlobsV4Response(IReadOnlyList<BlobCellsAndProofs?> blobs, IBufferWriter<byte> writer)
    {
        int count = blobs.Count;
        BlobV4EntryWire[] arr = new BlobV4EntryWire[count];
        for (int i = 0; i < count; i++)
        {
            BlobCellsAndProofs? b = blobs[i];
            if (b is null || !b.Available)
            {
                arr[i] = new BlobV4EntryWire { Available = false, Contents = default };
                continue;
            }

            byte[]?[]? srcCells = b.BlobCells;
            byte[]?[]? srcProofs = b.Proofs;
            NullableBlobCellWire[] cells = new NullableBlobCellWire[BlobCellMask.CellCount];
            NullableKzgProofWire[] proofs = new NullableKzgProofWire[BlobCellMask.CellCount];
            for (int j = 0; j < BlobCellMask.CellCount; j++)
            {
                cells[j] = new() { Cell = [] };
                proofs[j] = new() { Proof = [] };
            }

            int sourceIndex = 0;
            int sourceCount = Math.Min(
                BlobCellMask.CellCount,
                Math.Max(srcCells?.Length ?? 0, srcProofs?.Length ?? 0));
            for (int cellIndex = 0; cellIndex < BlobCellMask.CellCount; cellIndex++)
            {
                if (b.RequestedMask.IsEmpty)
                {
                    if (sourceIndex >= sourceCount)
                    {
                        break;
                    }
                }
                else if (!b.RequestedMask.Contains(cellIndex))
                {
                    continue;
                }

                byte[]? cell = sourceIndex < (srcCells?.Length ?? 0) ? srcCells![sourceIndex] : null;
                byte[]? proof = sourceIndex < (srcProofs?.Length ?? 0) ? srcProofs![sourceIndex] : null;
                cells[cellIndex] = cell is null
                    ? new() { Cell = [] }
                    : new() { Cell = [SszBlobCell.FromSpan(cell.AsSpan(0, SszBlobCell.BlobCellLength))] };
                proofs[cellIndex] = proof is null
                    ? new() { Proof = [] }
                    : new() { Proof = [SszKzgCommitment.FromSpan(proof.AsSpan(0, SszKzgCommitment.KzgCommitmentLength))] };
                sourceIndex++;
            }

            arr[i] = new BlobV4EntryWire
            {
                Available = true,
                Contents = new BlobCellsAndProofsWire { BlobCells = cells, Proofs = proofs }
            };
        }
        return EncodeToWriter(new GetBlobsV4ResponseWire { Entries = arr }, writer);
    }

    public static Hash256[] DecodeGetPayloadBodiesByHashRequest(ReadOnlySequence<byte> buf)
    {
        GetPayloadBodiesByHashRequestWire.Decode(buf, out GetPayloadBodiesByHashRequestWire wire);
        return wire.BlockHashes ?? [];
    }

    public static (ulong start, ulong count) DecodeGetPayloadBodiesByRangeRequest(ReadOnlySequence<byte> buf)
    {
        GetPayloadBodiesByRangeRequestWire.Decode(buf, out GetPayloadBodiesByRangeRequestWire wire);
        return (wire.Start, wire.Count);
    }

    public static int EncodePayloadBodiesV1Response(IReadOnlyList<ExecutionPayloadBodyV1Result?> bodies, IBufferWriter<byte> writer)
    {
        int count = bodies.Count;
        BodyEntryV1Wire[] arr = new BodyEntryV1Wire[count];
        for (int i = 0; i < count; i++)
        {
            ExecutionPayloadBodyV1Result? b = bodies[i];
            arr[i] = b is null
                ? new BodyEntryV1Wire { Available = false, Body = default }
                : new BodyEntryV1Wire { Available = true, Body = b.ToBodyWire() };
        }
        return EncodeToWriter(new PayloadBodiesV1ResponseWire { Entries = arr }, writer);
    }

    public static int EncodePayloadBodiesV2Response(IReadOnlyList<ExecutionPayloadBodyV2Result?> bodies, IBufferWriter<byte> writer)
    {
        int count = bodies.Count;
        BodyEntryV2Wire[] arr = new BodyEntryV2Wire[count];
        for (int i = 0; i < count; i++)
        {
            ExecutionPayloadBodyV2Result? b = bodies[i];
            arr[i] = b is null
                ? new BodyEntryV2Wire { Available = false, Body = default }
                : new BodyEntryV2Wire { Available = true, Body = b.ToBodyWire() };
        }
        return EncodeToWriter(new PayloadBodiesV2ResponseWire { Entries = arr }, writer);
    }

    public static int EncodeCapabilitiesResponse(IReadOnlyList<string> caps, IBufferWriter<byte> writer)
    {
        int count = caps.Count;
        SszCapabilityName[] arr = new SszCapabilityName[count];
        for (int i = 0; i < count; i++)
            arr[i] = new() { Name = Encoding.UTF8.GetBytes(caps[i]) };
        return EncodeToWriter(new ExchangeCapabilitiesResponseWire { Capabilities = arr }, writer);
    }

    public static string[] DecodeCapabilitiesRequest(ReadOnlySequence<byte> buf)
    {
        ExchangeCapabilitiesRequestWire.Decode(buf, out ExchangeCapabilitiesRequestWire wire);
        if (wire.Capabilities is null) return [];
        string[] result = new string[wire.Capabilities.Length];
        for (int i = 0; i < result.Length; i++)
            result[i] = Encoding.UTF8.GetString(wire.Capabilities[i].Name ?? []);
        return result;
    }

    public static ClientVersionV1 DecodeClientVersionRequest(ReadOnlySequence<byte> buf)
    {
        GetClientVersionRequestWire.Decode(buf, out GetClientVersionRequestWire wire);
        ClientVersionWire cl = wire.ClientVersion;
        return new ClientVersionV1
        {
            Code = Encoding.UTF8.GetString(cl.Code ?? []),
            Name = Encoding.UTF8.GetString(cl.Name ?? []),
            Version = Encoding.UTF8.GetString(cl.Version ?? []),
            Commit = cl.Commit is { Length: 4 } c ? Convert.ToHexString(c) : new string('0', 8),
        };
    }

    public static int EncodeClientVersionResponse(ClientVersionV1[] versions, IBufferWriter<byte> writer)
    {
        ClientVersionWire[] wireVersions = new ClientVersionWire[versions.Length];
        for (int i = 0; i < versions.Length; i++)
        {
            string commitHex = versions[i].Commit ?? string.Empty;
            byte[] commit = commitHex.Length >= 8
                ? Convert.FromHexString(commitHex[..8])
                : new byte[4];
            wireVersions[i] = new()
            {
                Code = Encoding.UTF8.GetBytes(versions[i].Code ?? string.Empty),
                Name = Encoding.UTF8.GetBytes(versions[i].Name ?? string.Empty),
                Version = Encoding.UTF8.GetBytes(versions[i].Version ?? string.Empty),
                Commit = commit
            };
        }
        return EncodeToWriter(new GetClientVersionResponseWire { Versions = wireVersions }, writer);
    }

    private static byte EngineStatusToSsz(string status) => status switch
    {
        PayloadStatus.Valid => 0,
        PayloadStatus.Invalid => 1,
        PayloadStatus.Syncing => 2,
        PayloadStatus.Accepted => 3,
        _ => throw new InvalidOperationException($"Unknown payload status '{status}': cannot map to SSZ wire byte")
    };

    private static PayloadStatusWire BuildPayloadStatusWire(PayloadStatusV1 ps)
    {
        SszValidationError[] error;
        if (ps.ValidationError is null)
        {
            error = [];
        }
        else
        {
            byte[] errorBytes = Encoding.UTF8.GetBytes(ps.ValidationError);
            if (errorBytes.Length > ValidationErrorMaxBytes) errorBytes = errorBytes[..ValidationErrorMaxBytes];
            error = [new SszValidationError { Bytes = errorBytes }];
        }

        return new()
        {
            Status = EngineStatusToSsz(ps.Status),
            LatestValidHash = ps.LatestValidHash is not null ? [ps.LatestValidHash] : [],
            ValidationError = error
        };
    }

    internal static PayloadAttributes PayloadAttributesFromWire(PayloadAttributesV1Wire pa) =>
        BuildPayloadAttributes(pa.Timestamp, pa.PrevRandao, pa.SuggestedFeeRecipient);

    internal static PayloadAttributes PayloadAttributesFromWire(PayloadAttributesV2Wire pa) =>
        BuildPayloadAttributes(pa.Timestamp, pa.PrevRandao, pa.SuggestedFeeRecipient,
            withdrawals: pa.Withdrawals.ToDomain());

    internal static PayloadAttributes PayloadAttributesFromWire(PayloadAttributesV3Wire pa) =>
        BuildPayloadAttributes(pa.Timestamp, pa.PrevRandao, pa.SuggestedFeeRecipient,
            withdrawals: pa.Withdrawals.ToDomain(),
            parentBeaconBlockRoot: pa.ParentBeaconBlockRoot);

    internal static PayloadAttributes PayloadAttributesFromWire(PayloadAttributesWire pa) =>
        BuildPayloadAttributes(pa.Timestamp, pa.PrevRandao, pa.SuggestedFeeRecipient,
            withdrawals: pa.Withdrawals.ToDomain(),
            parentBeaconBlockRoot: pa.ParentBeaconBlockRoot,
            slotNumber: pa.SlotNumber,
            targetGasLimit: pa.TargetGasLimit);

    internal static PayloadAttributes PayloadAttributesFromWire(PayloadAttributesV5Wire pa)
    {
        PayloadAttributes attributes = BuildPayloadAttributes(pa.Timestamp, pa.PrevRandao, pa.SuggestedFeeRecipient,
            withdrawals: pa.Withdrawals.ToDomain(),
            parentBeaconBlockRoot: pa.ParentBeaconBlockRoot,
            slotNumber: pa.SlotNumber,
            targetGasLimit: pa.TargetGasLimit);
        attributes.InclusionListTransactions = pa.InclusionListTransactions.ToExecutionRequests();
        return attributes;
    }

    internal static PayloadAttributes PayloadAttributesFromWire(PayloadAttributesV5SeparateListsWire pa)
    {
        PayloadAttributes attributes = BuildPayloadAttributes(pa.Timestamp, pa.PrevRandao, pa.SuggestedFeeRecipient,
            withdrawals: pa.Withdrawals.ToDomain(),
            parentBeaconBlockRoot: pa.ParentBeaconBlockRoot,
            slotNumber: pa.SlotNumber,
            targetGasLimit: pa.TargetGasLimit);
        attributes.InclusionLists = pa.InclusionLists.ToInclusionLists();
        return attributes;
    }

    private static PayloadAttributes BuildPayloadAttributes(
        ulong timestamp,
        Hash256 prevRandao,
        Address suggestedFeeRecipient,
        Withdrawal[]? withdrawals = null,
        Hash256? parentBeaconBlockRoot = null,
        ulong? slotNumber = null,
        ulong? targetGasLimit = null) => new()
        {
            Timestamp = timestamp,
            PrevRandao = prevRandao,
            SuggestedFeeRecipient = suggestedFeeRecipient,
            Withdrawals = withdrawals,
            ParentBeaconBlockRoot = parentBeaconBlockRoot,
            SlotNumber = slotNumber,
            TargetGasLimit = targetGasLimit
        };

    public static Hash256[] GetBlobVersionedHashes(ExecutionPayload payload)
    {
        Result<Transaction[]> decoded = payload.TryGetTransactions();
        if (decoded.IsError) return [];
        Transaction[] txs = decoded.Data;
        int totalHashes = 0;
        foreach (Transaction tx in txs)
            if (tx.BlobVersionedHashes is { } h) totalHashes += h.Length;
        List<Hash256> list = [with(totalHashes)];
        foreach (Transaction tx in txs)
        {
            byte[]?[]? hashes = tx.BlobVersionedHashes;
            if (hashes is null) continue;
            foreach (byte[]? h in hashes)
            {
                if (h is not null) list.Add(new Hash256(h));
            }
        }
        return list.ToArray();
    }
}
