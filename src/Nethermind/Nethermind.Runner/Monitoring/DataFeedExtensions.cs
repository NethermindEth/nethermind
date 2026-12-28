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
    /// <summary>Maps the data feed endpoint using the shared runner factory or legacy service registrations.</summary>
    /// <param name="localLogFeedEnabled">Whether loopback subscribers may receive console output.</param>
    public static IEndpointConventionBuilder MapDataFeeds(this IEndpointRouteBuilder endpoints, ApplicationLifetime lifetime, bool localLogFeedEnabled)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        ArgumentNullException.ThrowIfNull(lifetime);
        IServiceProvider services = endpoints.ServiceProvider;

        DataFeedFactory? standaloneFactory = null;
        try
        {
            DataFeedFactory factory = services.GetService<DataFeedFactory>() ?? (standaloneFactory = DataFeedFactory.Create(services));
            IEndpointConventionBuilder mapping = endpoints.MapGet("data/events", factory.GetOrCreate(localLogFeedEnabled).ProcessingFeedAsync);
            if (standaloneFactory is not null)
            {
                lifetime.ApplicationStopping.Register(static state => ((DataFeedFactory)state!).Dispose(), standaloneFactory);
            }

            return mapping;
        }
        catch
        {
            standaloneFactory?.Dispose();
            throw;
        }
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

    /// <summary>Creates a factory from the services registered in a JSON-RPC host.</summary>
    public static DataFeedFactory Create(IServiceProvider services) => new(
        services.GetRequiredService<ITxPool>(),
        services.GetRequiredService<ISpecProvider>(),
        services.GetRequiredService<IReceiptFinder>(),
        services.GetRequiredService<IBlockTree>(),
        services.GetRequiredService<ISyncPeerPool>(),
        services.GetRequiredService<IMainProcessingContext>(),
        services.GetService<ILogManager>() ?? NullLogManager.Instance);

    /// <summary>Returns the shared feed, creating it on the first call.</summary>
    /// <param name="localLogFeedEnabled">Whether the feed captures console output; only the first call decides.</param>
    public DataFeed GetOrCreate(bool localLogFeedEnabled)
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
                _lifetime.Token,
                localLogFeedEnabled);
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_stopped) return;
            _stopped = true;
            // Not disposed: late requests still link to its token, and only an undisposed source cancels the link reliably.
            _lifetime.Cancel();
            _dataFeed?.Dispose();
        }
    }

    public void Dispose() => Stop();
}
