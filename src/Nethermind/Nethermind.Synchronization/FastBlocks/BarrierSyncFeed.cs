// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;

namespace Nethermind.Synchronization.FastBlocks;

public abstract class BarrierSyncFeed<T>(IDb metadataDb, ISpecProvider specProvider, ILogger logger) : ActivatedSyncFeed<T>
{
    /// <summary>How many blocks the download may pass before its progress is flushed and saved.</summary>
    protected const ulong DefaultFlushDbInterval = 100000; // About every 10GB of bodies on mainnet

    protected abstract ulong? LowestInsertedNumber { get; }
    protected abstract int BarrierWhenStartedMetadataDbKey { get; }
    protected abstract ulong SyncConfigBarrierCalc { get; }
    protected abstract Func<bool> HasPivot { get; }

    protected readonly ISpecProvider _specProvider = specProvider ?? throw new ArgumentNullException(nameof(specProvider));
    protected readonly ILogger _logger = logger;
    protected ulong _barrier;
    protected ulong _pivotNumber;

    protected readonly IDb _metadataDb = metadataDb ?? throw new ArgumentNullException(nameof(metadataDb));

    /// <summary>Whether the download has passed enough blocks since its progress was last saved to flush and save it again.</summary>
    /// <remarks>Always true at the barrier, because the feed finishes only once the saved progress reaches it.</remarks>
    protected bool ShouldFlush(ulong lowestInsertWithoutGaps, ulong flushDbInterval) =>
        (LowestInsertedNumber ?? ulong.MaxValue) - lowestInsertWithoutGaps > flushDbInterval || lowestInsertWithoutGaps <= _barrier;

    public void InitializeMetadataDb()
    {
        if (!HasPivot())
        {
            _metadataDb.Set(BarrierWhenStartedMetadataDbKey, SyncConfigBarrierCalc.ToBigEndianByteArrayWithoutLeadingZeros());
        }
        else if (!_metadataDb.KeyExists(BarrierWhenStartedMetadataDbKey))
        {
            _metadataDb.Set(BarrierWhenStartedMetadataDbKey, _barrier.ToBigEndianByteArrayWithoutLeadingZeros());
        }
    }
}
