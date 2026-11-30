// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using Nethermind.Core;
using Nethermind.Db;
using Nethermind.State.Flat;
using Nethermind.State.Flat.Persistence;

namespace Nethermind.Core.Test.Db;

/// <summary>A flat columns DB that reports a configurable repair flag and records the write batch, flush and acknowledge calls in order.</summary>
public sealed class SpyFlatColumnsDb : SnapshotableMemColumnsDb<FlatDbColumns>, IColumnsDb<FlatDbColumns>, IDbMeta
{
    public const string WriteEvent = "write";
    public const string FlushEvent = "flush";
    public const string AcknowledgeEvent = "acknowledge";

    public List<string> Events { get; } = [];

    public bool WasRepairedOnOpen { get; init; }

    IColumnsWriteBatch<FlatDbColumns> IColumnsDb<FlatDbColumns>.StartWriteBatch()
    {
        Events.Add(WriteEvent);
        return StartWriteBatch();
    }

    void IDbMeta.Flush(bool onlyWal)
    {
        Events.Add(FlushEvent);
        Flush(onlyWal);
    }

    void IDbMeta.AcknowledgeRepair() => Events.Add(AcknowledgeEvent);

    /// <summary>Copies the wipe marker from a wiped scratch DB, so it lands without the wipe dropping the state pointer.</summary>
    public static void MarkWipedForSync(IColumnsDb<FlatDbColumns> flatDb)
    {
        MemColumnsDb<FlatDbColumns> scratch = new();
        BasePersistence.ClearAllColumns(scratch);
        IDb metadata = flatDb.GetColumnDb(FlatDbColumns.Metadata);
        foreach (KeyValuePair<byte[], byte[]> entry in scratch.GetColumnDb(FlatDbColumns.Metadata).GetAll())
            metadata.Set(entry.Key, entry.Value);
    }
}
