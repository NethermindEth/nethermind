// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using CkzgLib;
using Nethermind.Consensus.Processing;
using Nethermind.Core;
using Nethermind.Serialization.Json;
using System;
using System.Text.Json.Serialization;
using System.Threading;

namespace Nethermind.Merge.Plugin.Data;

/// <summary>
/// Holds blobs of a block.
///
/// See <a href="https://github.com/ethereum/execution-apis/blob/main/src/engine/experimental/blob-extension.md#blobsbundlev1">BlobsBundleV1</a>
/// </summary>
public class BlobsBundleV2
{
    private byte[][]? _proofsByBlob;
    private byte[][]? _proofs;

    public BlobsBundleV2(Block block)
    {
        int blobsCount = 0;
        foreach (Transaction? tx in block.Transactions)
        {
            blobsCount += tx?.GetBlobCount() ?? 0;
        }

        Commitments = blobsCount == 0 ? [] : new byte[blobsCount][];
        Blobs = blobsCount == 0 ? [] : new byte[blobsCount][];
        _proofsByBlob = blobsCount == 0 ? [] : new byte[blobsCount][];
        int blockIndex = 0;

        foreach (MempoolTransaction tx in block.GetMempoolTransactions())
        {
            // Must match the type-agnostic GetBlobCount sizing above, or the bundle silently keeps nulls.
            if (!tx.CarriesBlobs)
            {
                continue;
            }

            if (tx is not { NetworkWrapper: ShardBlobNetworkWrapper { Version: ProofVersion.V1 } wrapper })
            {
                throw new ArgumentException("Shard blob transaction should contain network wrapper data");
            }

            for (int txIndex = 0;
                 txIndex < wrapper.Blobs.Length;
                 blockIndex++, txIndex++)
            {
                Commitments[blockIndex] = wrapper.Commitments[txIndex];
                Blobs[blockIndex] = wrapper.Blobs[txIndex];
                _proofsByBlob[blockIndex] = wrapper.GetProofs(txIndex * Ckzg.CellsPerExtBlob, Ckzg.CellsPerExtBlob).ToArray();
            }
        }

        if (blockIndex != blobsCount || blobsCount == 0)
        {
            _proofs = MaterializeProofs(_proofsByBlob);
            _proofsByBlob = null;
        }
    }

    [JsonConstructor]
    public BlobsBundleV2(byte[][] commitments, byte[][] blobs, byte[][] proofs)
    {
        Commitments = commitments;
        Blobs = blobs;
        _proofs = proofs;
    }

    [JsonConverter(typeof(BlobsBundleByteArrayArrayConverter))] public byte[][] Commitments { get; }
    [JsonConverter(typeof(BlobsBundleByteArrayArrayConverter))] public byte[][] Blobs { get; }
    [JsonConverter(typeof(BlobsBundleByteArrayArrayConverter))]
    public byte[][] Proofs
    {
        get
        {
            byte[][]? groups = Volatile.Read(ref _proofsByBlob);
            if (groups is null) return _proofs!;

            lock (groups)
            {
                if (_proofs is null)
                {
                    _proofs = MaterializeProofs(groups);
                    Volatile.Write(ref _proofsByBlob, null);
                }
                return _proofs;
            }
        }
    }

    // Once exposed, the mutable public arrays are the source for subsequent responses.
    internal byte[][]? PackedProofs => Volatile.Read(ref _proofsByBlob);

    private static byte[][] MaterializeProofs(byte[][] groups)
    {
        if (groups.Length == 0) return [];
        byte[][] result = new byte[groups.Length * Ckzg.CellsPerExtBlob][];
        for (int i = 0; i < groups.Length; i++)
        {
            if (groups[i] is not { } group) continue;
            for (int cell = 0; cell < Ckzg.CellsPerExtBlob; cell++)
                result[i * Ckzg.CellsPerExtBlob + cell] = group.AsSpan(cell * ShardBlobNetworkWrapper.BytesPerProof, ShardBlobNetworkWrapper.BytesPerProof).ToArray();
        }

        return result;
    }
}

