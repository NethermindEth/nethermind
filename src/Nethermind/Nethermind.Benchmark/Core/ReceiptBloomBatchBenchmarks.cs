// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using BenchmarkDotNet.Attributes;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test.Builders;

namespace Nethermind.Benchmarks.Core;

[MemoryDiagnoser]
public class ReceiptBloomBatchBenchmarks
{
    private readonly TxReceipt[] _receipts = new TxReceipt[64];

    [Params(0, 1, 3, 8)]
    public int LogsPerReceipt { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        for (int i = 0; i < _receipts.Length; i++)
        {
            LogEntry[] logs = new LogEntry[i % 4 == 0 ? 0 : LogsPerReceipt];
            for (int j = 0; j < logs.Length; j++)
            {
                Hash256[] topics = i % 2 == 0 ? [TestItem.KeccakA] : [TestItem.KeccakA, TestItem.GetRandomKeccak(), TestItem.GetRandomKeccak()];
                logs[j] = new LogEntry(TestItem.AddressA, [], topics);
            }
            _receipts[i] = new TxReceipt { Logs = logs };
        }
    }

    [Benchmark]
    public void Calculate() => TxReceipt.CalculateBlooms(_receipts);
}
