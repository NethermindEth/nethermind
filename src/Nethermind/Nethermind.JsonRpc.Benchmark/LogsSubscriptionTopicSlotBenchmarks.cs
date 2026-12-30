// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Linq;
using BenchmarkDotNet.Attributes;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Receipts;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Timers;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Filters;
using Nethermind.JsonRpc.Modules.Subscribe;
using Nethermind.Logging;
using NSubstitute;

namespace Nethermind.JsonRpc.Benchmark;

/// <summary>Measures receipt-event dispatch and membership changes for indexed log topics.</summary>
public class LogsSubscriptionTopicSlotBenchmarks
{
    public enum TopicLayout { SlotZero, RemovedLastHighSlot, AllFourSlots }

    [ParamsAllValues]
    public TopicLayout Layout { get; set; }

    private readonly SubscriptionFactory _factory = new();
    private readonly IJsonRpcDuplexClient _client = Substitute.For<IJsonRpcDuplexClient>();
    private readonly ReceiptMonitor _monitor = new();
    private readonly FilterStore _filterStore = new(new TimerFactory());
    private readonly Subscription[] _subscriptions = new Subscription[1_024];
    private string _highSlotFilter = null!;
    private ReceiptsEventArgs _block = null!;

    [GlobalSetup]
    public void Setup()
    {
        _factory.RegisterLogsSubscription(_monitor, _filterStore, Substitute.For<IBlockTree>(), NullLogManager.Instance, NullBlockTimestampMsProvider.Instance);
        for (int i = 0; i < _subscriptions.Length; i++)
            _subscriptions[i] = Subscribe(Filter(Layout == TopicLayout.AllFourSlots ? i % 4 : 0, i));

        _highSlotFilter = Filter(3, _subscriptions.Length);
        if (Layout == TopicLayout.RemovedLastHighSlot) Subscribe(_highSlotFilter).Dispose();

        // None of the four topics matches a filter. This isolates lookup work on the receipt-event thread.
        TxReceipt[] receipts = new TxReceipt[50];
        for (int i = 0; i < receipts.Length; i++)
        {
            LogEntry[] logs = new LogEntry[4];
            for (int j = 0; j < logs.Length; j++)
            {
                int first = _subscriptions.Length + 1 + (i * logs.Length + j) * 4;
                logs[j] = Build.A.LogEntry.WithTopics(Topic(first), Topic(first + 1), Topic(first + 2), Topic(first + 3)).TestObject;
            }
            receipts[i] = Build.A.Receipt.WithLogs(logs).TestObject;
        }
        BlockHeader header = Build.A.BlockHeader.WithBloom(new Bloom(receipts.SelectMany(r => r.Logs!).ToArray())).TestObject;
        _block = new(header, receipts);
        DeliverBlock();
    }

    [Benchmark]
    public void DeliverBlock() => _monitor.Raise(_block);

    [Benchmark]
    public void AddAndRemoveHighSlot() => Subscribe(_highSlotFilter).Dispose();

    [GlobalCleanup]
    public void Cleanup()
    {
        foreach (Subscription sub in _subscriptions) sub.Dispose();
        _filterStore.Dispose();
    }

    private Subscription Subscribe(string filter) => _factory.CreateSubscription(_client, SubscriptionType.EthSubscription.Logs, filter);

    private static Hash256 Topic(int number) => Keccak.Compute(BitConverter.GetBytes(number));

    private static string Filter(int slot, int number) =>
        $"{{\"topics\":[{string.Concat(Enumerable.Repeat("null,", slot))}\"{Topic(number)}\"]}}";

    private sealed class ReceiptMonitor : IReceiptMonitor
    {
        public event EventHandler<ReceiptsEventArgs>? ReceiptsInserted;
        public void Raise(ReceiptsEventArgs e) => ReceiptsInserted?.Invoke(this, e);
        public void Dispose() { }
    }
}
