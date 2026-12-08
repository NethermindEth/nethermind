// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Consensus.Processing;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Synchronization.Peers;
using Nethermind.TxPool;

namespace Nethermind.Runner.Monitoring;

public static class DataFeedExtensions
{
    public static IEndpointConventionBuilder MapDataFeeds(this IEndpointRouteBuilder endpoints, ApplicationLifetime lifetime)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(lifetime);
        IServiceProvider services = endpoints.ServiceProvider;

        DataFeed dataFeed = services.GetRequiredService<DataFeedFactory>().GetOrCreate();

        return endpoints.MapGet("data/events", dataFeed.ProcessingFeedAsync);
    }
}

internal sealed class DataFeedFactory(
    ITxPool txPool,
    ISpecProvider specProvider,
    IReceiptFinder receiptFinder,
    IBlockTree blockTree,
    ISyncPeerPool syncPeerPool,
    IMainProcessingContext mainProcessingContext,
    ILogManager logManager) : IDisposable
{
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _lifetime = new();
    private DataFeed? _dataFeed;
    private bool _stopped;

    public DataFeed GetOrCreate()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            return _dataFeed ??= new DataFeed(
                txPool,
                specProvider,
                receiptFinder,
                blockTree,
                syncPeerPool,
                mainProcessingContext,
                logManager,
                _lifetime.Token);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_stopped) return;
            _stopped = true;
            _lifetime.Cancel();
            _dataFeed?.Dispose();
            _lifetime.Dispose();
        }
    }

    public void Dispose() => Stop();
}
