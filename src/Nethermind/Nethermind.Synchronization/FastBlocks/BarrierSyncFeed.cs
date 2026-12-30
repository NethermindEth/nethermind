// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Core;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Synchronization.ParallelSync;
using Nethermind.Synchronization.Peers;

namespace Nethermind.Synchronization.FastBlocks;

public abstract class BarrierSyncFeed<T>(ISyncConfig syncConfig, IDb metadataDb, ISpecProvider specProvider, ILogger logger) : IBarrierSyncFeed<T> where T : class
{
    private readonly TimeSpan _emptyRequestDelay = TimeSpan.FromMilliseconds(syncConfig.SyncDispatcherEmptyRequestDelayMs);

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

    public abstract bool IsFinished { get; }
    protected abstract bool ShouldFinish { get; }

    public abstract void InitializeFeed();
    public abstract SyncResponseHandlingResult HandleResponse(T response, PeerInfo? peer = null);

    /// <summary>Builds the next batch, or returns <c>null</c> when every remaining block is already requested.</summary>
    protected abstract Task<T?> TryPrepareBatch(CancellationToken token);
    protected abstract void OnFinished();

    public async Task<T?> PrepareRequest(CancellationToken token = default)
    {
        while (!ShouldFinish)
        {
            T? batch = await TryPrepareBatch(token);
            if (batch is not null) return batch;

            await Task.Delay(_emptyRequestDelay, token);
        }

        OnFinished();
        return null;
    }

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
