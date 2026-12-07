// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Facade.Filters;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Specs;
using Nethermind.Facade.Eth;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.Logging;
using Nethermind.Network;
using Nethermind.Network.Rlpx;
using Nethermind.TxPool;

namespace Nethermind.JsonRpc.Modules.Subscribe;

public static class SubscriptionFactoryExtensions
{
    public static void RegisterNewHeadSubscription(
        this ISubscriptionFactory subscriptionFactory,
        IBlockTree? blockTree,
        ILogManager? logManager,
        ISpecProvider specProvider,
        IBlockForRpcFactory blockForRpcFactory)
    {
        NewHeadPayloadCache payloads = new(specProvider, blockForRpcFactory);
        BroadcastHub<NewHeadSubscription, BlockReplacementEventArgs> hub = NewHeadSubscription.CreateHub(blockTree);
        subscriptionFactory.RegisterSubscriptionType<TransactionsOption?>(
            SubscriptionType.EthSubscription.NewHeads,
            (jsonRpcDuplexClient, args) => new NewHeadSubscription(jsonRpcDuplexClient, blockTree, logManager, payloads, args, hub));
    }

    public static void RegisterLogsSubscription(
        this ISubscriptionFactory subscriptionFactory,
        IReceiptMonitor receiptMonitor,
        FilterStore? filterStore,
        IBlockTree? blockTree,
        ILogManager? logManager,
        IBlockTimestampMsProvider? blockTimestampMsProvider = null)
    {
        LogsSubscription.Hub hub = new(receiptMonitor, blockTimestampMsProvider);
        ReceiptsEventPayloadCache<Filter> payloads = LogsSubscription.CreatePayloadCache();
        subscriptionFactory.RegisterSubscriptionType<Filter?>(
            SubscriptionType.EthSubscription.Logs,
            (jsonRpcDuplexClient, filter) =>
            new LogsSubscription(jsonRpcDuplexClient, receiptMonitor, filterStore, blockTree, logManager, payloads, filter, hub)
            );
    }

    public static void RegisterTransactionReceiptsSubscription(
        this ISubscriptionFactory subscriptionFactory,
        IReceiptMonitor receiptMonitor,
        IBlockTree? blockTree,
        ISpecProvider specProvider,
        ILogManager? logManager,
        IBlockTimestampMsProvider? blockTimestampMsProvider = null)
    {
        TransactionReceiptsSubscription.Hub hub = new(receiptMonitor, specProvider, blockTimestampMsProvider);
        ReceiptsEventPayloadCache<HashSet<ValueHash256>> payloads = TransactionReceiptsSubscription.CreatePayloadCache();
        subscriptionFactory.RegisterSubscriptionType<TransactionHashesFilter?>(
            SubscriptionType.EthSubscription.TransactionReceipts,
            (jsonRpcDuplexClient, filter) =>
            new TransactionReceiptsSubscription(jsonRpcDuplexClient, receiptMonitor, blockTree, specProvider, logManager, payloads, filter, hub)
            );
    }

    public static void RegisterNewPendingTransactionsSubscription(
        this ISubscriptionFactory subscriptionFactory,
        ITxPool? txPool,
        ISpecProvider? specProvider,
        IBlockFinder? blockFinder,
        ulong secondsPerSlot,
        ILogManager? logManager)
    {
        PendingTransactionPayloadCache payloads = new(
            specProvider ?? throw new ArgumentNullException(nameof(specProvider)),
            blockFinder ?? throw new ArgumentNullException(nameof(blockFinder)),
            secondsPerSlot);
        BroadcastHub<NewPendingTransactionsSubscription, TxEventArgs> hub = NewPendingTransactionsSubscription.CreateHub(txPool);
        subscriptionFactory.RegisterSubscriptionType<TransactionsOption?>(
            SubscriptionType.EthSubscription.NewPendingTransactions,
            (jsonRpcDuplexClient, args) => new NewPendingTransactionsSubscription(jsonRpcDuplexClient, txPool, payloads, logManager, args, hub));
    }

    public static void RegisterDroppedPendingTransactionsSubscription(
        this ISubscriptionFactory subscriptionFactory,
        ITxPool? txPool,
        ILogManager? logManager)
    {
        BroadcastHub<DroppedPendingTransactionsSubscription, TxEventArgs> hub = DroppedPendingTransactionsSubscription.CreateHub(txPool);
        subscriptionFactory.RegisterSubscriptionType(
            SubscriptionType.EthSubscription.DroppedPendingTransactions,
            client => new DroppedPendingTransactionsSubscription(client, txPool, logManager, hub));
    }

    public static void RegisterSyncingSubscription(
        this ISubscriptionFactory subscriptionFactory,
        IBlockTree? blockTree,
        IEthSyncingInfo ethSyncingInfo,
        ILogManager? logManager)
    {
        SyncingSubscription.Hub hub = new(blockTree, ethSyncingInfo);
        subscriptionFactory.RegisterSubscriptionType(
            SubscriptionType.EthSubscription.Syncing,
            client => new SyncingSubscription(client, blockTree, ethSyncingInfo, logManager, hub));
    }

    public static void RegisterPeerEventsSubscription(
        this ISubscriptionFactory subscriptionFactory,
        ILogManager? logManager,
        IPeerPool? peerPool,
        IRlpxHost? rlpxHost
        ) => subscriptionFactory.RegisterSubscriptionType(
            SubscriptionType.AdminSubscription.PeerEvents,
            (jsonRpcDuplexClient) =>
            new PeerEventsSubscription(jsonRpcDuplexClient, logManager, peerPool, rlpxHost)
            );

    public static void RegisterStandardSubscriptions(
        this ISubscriptionFactory subscriptionFactory,
        IBlockTree? blockTree,
        ILogManager? logManager,
        ISpecProvider specProvider,
        IReceiptMonitor receiptMonitor,
        FilterStore? filterStore,
        ITxPool? txPool,
        IEthSyncingInfo ethSyncingInfo,
        IPeerPool? peerPool,
        IRlpxHost? rlpxHost,
        IBlockForRpcFactory blockForRpcFactory,
        ulong secondsPerSlot,
        IBlockTimestampMsProvider? blockTimestampMsProvider = null
        )
    {
        subscriptionFactory.RegisterNewHeadSubscription(blockTree, logManager, specProvider, blockForRpcFactory);
        subscriptionFactory.RegisterLogsSubscription(receiptMonitor, filterStore, blockTree, logManager, blockTimestampMsProvider);
        subscriptionFactory.RegisterTransactionReceiptsSubscription(receiptMonitor, blockTree, specProvider, logManager, blockTimestampMsProvider);
        subscriptionFactory.RegisterNewPendingTransactionsSubscription(txPool, specProvider, blockTree, secondsPerSlot, logManager);
        subscriptionFactory.RegisterDroppedPendingTransactionsSubscription(txPool, logManager);
        subscriptionFactory.RegisterSyncingSubscription(blockTree, ethSyncingInfo, logManager);
        subscriptionFactory.RegisterPeerEventsSubscription(logManager, peerPool, rlpxHost);
    }

    public static void RegisterStandardEthSubscriptions(
        this ISubscriptionFactory subscriptionFactory,
        IBlockTree? blockTree,
        ILogManager? logManager,
        ISpecProvider specProvider,
        IReceiptMonitor receiptMonitor,
        FilterStore? filterStore,
        ITxPool? txPool,
        IEthSyncingInfo ethSyncingInfo,
        IBlockForRpcFactory blockForRpcFactory,
        ulong secondsPerSlot,
        IBlockTimestampMsProvider? blockTimestampMsProvider = null
        )
    {
        subscriptionFactory.RegisterNewHeadSubscription(blockTree, logManager, specProvider, blockForRpcFactory);
        subscriptionFactory.RegisterLogsSubscription(receiptMonitor, filterStore, blockTree, logManager, blockTimestampMsProvider);
        subscriptionFactory.RegisterTransactionReceiptsSubscription(receiptMonitor, blockTree, specProvider, logManager, blockTimestampMsProvider);
        subscriptionFactory.RegisterNewPendingTransactionsSubscription(txPool, specProvider, blockTree, secondsPerSlot, logManager);
        subscriptionFactory.RegisterDroppedPendingTransactionsSubscription(txPool, logManager);
        subscriptionFactory.RegisterSyncingSubscription(blockTree, ethSyncingInfo, logManager);
    }
}
