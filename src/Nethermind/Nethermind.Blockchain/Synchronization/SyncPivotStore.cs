// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Autofac.Features.AttributeFilters;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Serialization.FluentRlp;
using Nethermind.Serialization.Rlp;

namespace Nethermind.Blockchain.Synchronization;

/// <inheritdoc/>
/// <remarks>The pivot is read from the metadata database, or from the sync config when none is stored there.</remarks>
public class SyncPivotStore : ISyncPivotStore
{
    private readonly IDb _metadataDb;
    private readonly ILogger _logger;

    // A reference, so that a reader on another thread never sees the number of one pivot with the hash of another.
    private volatile Pivot _syncPivot;

    public event EventHandler<SyncPivotChangedEventArgs>? SyncPivotChanged;

    public SyncPivotStore([KeyFilter(DbNames.Metadata)] IDb metadataDb, ISyncConfig syncConfig, ILogManager logManager)
    {
        _metadataDb = metadataDb;
        _logger = logManager.GetClassLogger<SyncPivotStore>();
        _syncPivot = Load(syncConfig);
    }

    public (ulong BlockNumber, Hash256? BlockHash) SyncPivot
    {
        get
        {
            Pivot pivot = _syncPivot;
            return (pivot.BlockNumber, pivot.BlockHash);
        }
        set
        {
            Pivot previous = _syncPivot;
            if (_logger.IsTrace) _logger.Trace($"Sync pivot updated from {SyncPivot} to {value}");

            Span<byte> pivotData = stackalloc byte[38]; //1 byte (prefix) + 4 bytes (long) + 1 byte (prefix) + 32 bytes (Keccak)
            RlpWriter writer = RlpWriter.ContentWriter(pivotData);
            writer.Encode(value.BlockNumber);
            writer.Encode(value.BlockHash);
            _metadataDb.PutSpan(((long)MetadataDbKeys.UpdatedPivotData).ToBigEndianSpanWithoutLeadingZeros(out _), pivotData);

            Pivot updated = new(value.BlockNumber, value.BlockHash);
            _syncPivot = updated;
            if (updated != previous) SyncPivotChanged?.Invoke(this, new SyncPivotChangedEventArgs((previous.BlockNumber, previous.BlockHash), value));
        }
    }

    private Pivot Load(ISyncConfig syncConfig)
    {
        byte[]? pivotFromDb = _metadataDb.Get(MetadataDbKeys.UpdatedPivotData);
        if (pivotFromDb is null) return FromConfig(syncConfig);

        RlpReader pivotReader = new(pivotFromDb);
        ulong updatedPivotBlockNumber = pivotReader.DecodeULong();
        Hash256 updatedPivotBlockHash = pivotReader.DecodeKeccak();
        if (updatedPivotBlockHash.IsZero) return FromConfig(syncConfig);

        syncConfig.MaxAttemptsToUpdatePivot = 0; // Disable pivot updater

        if (_logger.IsInfo) _logger.Info($"Pivot block has been set based on data from db. Pivot block number: {updatedPivotBlockNumber}, hash: {updatedPivotBlockHash}");
        return new Pivot(updatedPivotBlockNumber, updatedPivotBlockHash);
    }

    private static Pivot FromConfig(ISyncConfig syncConfig) =>
        new(syncConfig.PivotNumber, syncConfig.PivotHash is null ? null : new Hash256(Bytes.FromHexString(syncConfig.PivotHash)));

    private sealed record Pivot(ulong BlockNumber, Hash256? BlockHash);
}
