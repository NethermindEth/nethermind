// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers.Binary;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Int256;
using Nethermind.Serialization.Ssz;

namespace Nethermind.Stateless.Execution.IO;

internal static partial class InputDecoder
{
    /// <summary>The schema revision selecting the SSZ <c>StatelessInput</c> payload encoding.</summary>
    internal const byte Revision1 = 0x01;

    /// <summary>The schema id of a block on the chain's currently deployed fork.</summary>
    internal const ushort CurrentForkSchemaId = ((ushort)ProtocolFork.Current << 8) | Revision1;

    /// <summary>The schema id of an Amsterdam block.</summary>
    internal const ushort AmsterdamSchemaId = ((ushort)ProtocolFork.Amsterdam << 8) | Revision1;

    /// <summary>Where an encoded <c>StatelessInput</c> holds the offset of its witness: past that of its new payload request.</summary>
    internal const int WitnessOffsetPosition = sizeof(uint);

    /// <summary>Decodes a stateless input into the payload the run executes.</summary>
    /// <remarks>
    /// Also installs the run's hash seed, as soon as the payload's own commitment is available and
    /// before anything downstream is keyed by a hash - see <see cref="SpanExtensions.SeedHashes(in UInt256)"/>.
    /// </remarks>
    internal static StatelessPayload Decode(ReadOnlySpan<byte> data)
    {
        ushort schemaId = BinaryPrimitives.ReadUInt16BigEndian(data);
        ReadOnlySpan<byte> payload = data[sizeof(ushort)..];

        return schemaId switch
        {
            AmsterdamSchemaId => DecodeRevision1<SszExecutionPayloadAmsterdam>(payload, schemaId, ProtocolFork.Amsterdam),
            CurrentForkSchemaId => DecodeRevision1<SszExecutionPayload>(payload, schemaId, ProtocolFork.Current),
            _ => throw new ArgumentException($"Unsupported schema id: 0x{schemaId:x4}", nameof(data))
        };
    }

    private static StatelessPayload DecodeRevision1<TExecutionPayload>(
        ReadOnlySpan<byte> data, ushort schemaId, ProtocolFork protocolFork)
        where TExecutionPayload : SszExecutionPayload, ISszCodec<TExecutionPayload>, new()
    {
        PlaceWitnessNodesInInput(data);
        StatelessInput<TExecutionPayload>? input = null;
        DecodeAttachingStateNodes(data, ref input);
        if (input is null)
            StatelessInput<TExecutionPayload>.Decode(data, out input);
        NewPayloadRequest<TExecutionPayload>.Merkleize(input.NewPayloadRequest, out UInt256 root);

        // The earliest point the root exists, and everything below it - the spec provider, the block, the
        // witness, execution itself - reaches a hash-keyed container. SSZ decoding above keys nothing.
        SpanExtensions.SeedHashes(in root);

        TExecutionPayload executionPayload = input.NewPayloadRequest.ExecutionPayload;
        ForkActivation activation = new(executionPayload.BlockNumber, executionPayload.Timestamp);
        ISpecProvider specProvider = StatelessSpecProvider.Create(input.ChainId, protocolFork, activation);
        NewPayloadRequest<TExecutionPayload> newPayloadRequest = input.NewPayloadRequest;
        IReleaseSpec spec = specProvider.GetSpec(activation);
        bool requestsEnabled = spec.RequestsEnabled;
        bool systemItemAllowance = spec.IsEip8483Enabled;

        return new(
            GetBlock: () => newPayloadRequest.ToBlock(requestsEnabled, systemItemAllowance)!,
            Witness: input.Witness,
            EncodedTransactions: executionPayload.AsExecutionPayload().Transactions,
            ChainId: input.ChainId,
            SchemaId: schemaId,
            VersionedHashes: input.NewPayloadRequest.VersionedHashes,
            NewPayloadRequestRoot: new Hash256(root.ToLittleEndian()),
            SpecProvider: specProvider
        );
    }

    /// <summary>Lets the witness state nodes the decoding of <paramref name="data"/> holds stay in it.</summary>
    /// <remarks>See <c>InputDecoder.zkevm.cs</c>.</remarks>
    static partial void PlaceWitnessNodesInInput(ReadOnlySpan<byte> data);

    /// <summary>Decodes <paramref name="data"/> into <paramref name="input"/> where the guest's native tries take the
    /// witness state nodes as it decodes them, rather than after; leaves <paramref name="input"/> null elsewhere.</summary>
    /// <remarks>See <c>InputDecoder.zkevm.cs</c>.</remarks>
    static partial void DecodeAttachingStateNodes<TExecutionPayload>(ReadOnlySpan<byte> data, ref StatelessInput<TExecutionPayload>? input)
        where TExecutionPayload : SszExecutionPayload, ISszCodec<TExecutionPayload>, new();
}
