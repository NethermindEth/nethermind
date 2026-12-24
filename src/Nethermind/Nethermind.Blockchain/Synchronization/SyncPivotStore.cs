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

    public bool StoredPivotDisabledUpdater { get; private set; }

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
            if (_logger.IsTrace) _logger.Trace($"Sync pivot updated from {SyncPivot} to {value}");

            WriteSyncPivot(_metadataDb, value);
            Publish(value);
        }
    }

    public void ReplaceSyncPivot((ulong BlockNumber, Hash256 BlockHash) pivot)
    {
        if (_logger.IsTrace) _logger.Trace($"Sync pivot replaced from {SyncPivot} to {pivot}");

        using (IWriteBatch batch = _metadataDb.StartWriteBatch())
        {
            try
            {
                WriteSyncPivot(batch, pivot);
                Span<byte> hashRlp = stackalloc byte[Rlp.LengthOfKeccakRlp];
                batch.PutSpan(MetadataDbKeys.LowestInsertedFastHeaderHash, Rlp.Encode((Hash256?)null, hashRlp));
                batch.PutSpan(MetadataDbKeys.ReplacedSyncPivotHash, Rlp.Encode(pivot.BlockHash, hashRlp));
            }
            catch
            {
                batch.Clear();
                throw;
            }
        }

        Publish(pivot);
    }

    private void Publish((ulong BlockNumber, Hash256? BlockHash) value)
    {
        Pivot previous = _syncPivot;
        Pivot updated = new(value.BlockNumber, value.BlockHash);
        _syncPivot = updated;
        if (updated != previous) SyncPivotChanged?.Invoke(this, new SyncPivotChangedEventArgs((previous.BlockNumber, previous.BlockHash), value));
    }

    private static void WriteSyncPivot(IWriteOnlyKeyValueStore store, (ulong BlockNumber, Hash256? BlockHash) pivot)
    {
        Span<byte> pivotData = stackalloc byte[Rlp.LengthOf(pivot.BlockNumber) + Rlp.LengthOf(pivot.BlockHash)];
        RlpWriter writer = RlpWriter.ContentWriter(pivotData);
        writer.Encode(pivot.BlockNumber);
        writer.Encode(pivot.BlockHash);
        store.PutSpan(((long)MetadataDbKeys.UpdatedPivotData).ToBigEndianSpanWithoutLeadingZeros(out _), pivotData);
    }

    private Pivot Load(ISyncConfig syncConfig)
    {
        Pivot? stored = null;
        _metadataDb.TryGet(((long)MetadataDbKeys.UpdatedPivotData).ToBigEndianSpanWithoutLeadingZeros(out _), ReadFlags.None,
            static (value, target) => target[0] = Decode(value), new Span<Pivot?>(ref stored));
        if (stored?.BlockHash is not { IsZero: false }) return FromConfig(syncConfig);

        StoredPivotDisabledUpdater = syncConfig.MaxAttemptsToUpdatePivot != 0;
        syncConfig.MaxAttemptsToUpdatePivot = 0; // Disable pivot updater

        if (_logger.IsInfo) _logger.Info($"Pivot block has been set based on data from db. Pivot block number: {stored.BlockNumber}, hash: {stored.BlockHash}");
        return stored;
    }

    private static Pivot Decode(ReadOnlySpan<byte> value)
    {
        RlpReader reader = new(value);
        return new Pivot(reader.DecodeULong(), reader.DecodeKeccak());
    }

    private static Pivot FromConfig(ISyncConfig syncConfig) =>
        new(syncConfig.PivotNumber, syncConfig.PivotHash is null ? null : new Hash256(Bytes.FromHexString(syncConfig.PivotHash)));

    private sealed record Pivot(ulong BlockNumber, Hash256? BlockHash);
}
