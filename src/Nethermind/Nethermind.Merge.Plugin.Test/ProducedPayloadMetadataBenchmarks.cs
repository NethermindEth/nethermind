// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Nethermind.Consensus.Producers;
using Nethermind.Core;
using Nethermind.Core.BlockAccessLists;
using Nethermind.Core.Crypto;
using Nethermind.Merge.Plugin.Data;
using Nethermind.Serialization.Rlp.Eip7928;
using NUnit.Framework;

namespace Nethermind.Merge.Plugin.Test;

[TestFixture, NonParallelizable]
public class ProducedPayloadMetadataBenchmarks
{
    private sealed class WithdrawalPayload : ExecutionPayload
    {
        internal Hash256? GetRoot() => BuildWithdrawalsRoot();
    }

    [Test, Explicit("Measures changed and matching withdrawals from the served payload")]
    public void Measure_withdrawals([Values] bool changed)
    {
        Withdrawal[] served = [.. Enumerable.Range(0, 16).Select(i => new Withdrawal
        {
            Index = (ulong)i, ValidatorIndex = (ulong)i, Address = Address.FromNumber((ulong)(1000 + i)), AmountInGwei = 1
        })];
        Withdrawal[] returned = Array.ConvertAll(served, w => new Withdrawal
        {
            Index = w.Index,
            ValidatorIndex = w.ValidatorIndex,
            Address = new Address(w.Address.Bytes),
            AmountInGwei = w.AmountInGwei
        });
        if (changed) returned[^1].AmountInGwei++;
        PayloadAttributes.WithdrawalCommitment commitment = new(served);
        WithdrawalPayload baseline = new() { Withdrawals = returned };
        WithdrawalPayload candidate = new() { Withdrawals = returned, PreparedWithdrawals = commitment };
        MeasurePair("withdrawal root", () => System.GC.KeepAlive(baseline.GetRoot()), () => System.GC.KeepAlive(candidate.GetRoot()), repetitions: 64);
        if (!changed)
        {
            WithdrawalPayload producer = new() { Withdrawals = served };
            MeasurePair("withdrawal root / frozen capture", () => System.GC.KeepAlive(producer.GetRoot()),
                () => System.GC.KeepAlive(new PayloadAttributes.WithdrawalCommitment(served)), repetitions: 64);
            MeasurePair("withdrawal capture plus import", () =>
            {
                System.GC.KeepAlive(producer.GetRoot());
                System.GC.KeepAlive(baseline.GetRoot());
            }, () =>
            {
                candidate.PreparedWithdrawals = new(served);
                System.GC.KeepAlive(candidate.GetRoot());
            }, repetitions: 64);
        }
    }

    [Test, Explicit("Measures local BAL capture, matching and bounded wire decoding")]
    public void Measure_access_list()
    {
        GeneratedBlockAccessList generated = new();
        Address contract = Address.FromNumber(0xc0de);
        BlockAccessListAtIndex changes = new();
        for (uint i = 1; i <= 128; i++)
        {
            changes.Clear();
            changes.Index = i;
            changes.AddStorageChange(contract, i - 1, 1, 2);
            generated.Merge(changes);
        }
        for (uint i = 1; i <= 16; i++)
        {
            changes.Clear();
            changes.Index = 129;
            changes.AddBalanceChange(Address.FromNumber(1000 + i), 100, 101);
            generated.Merge(changes);
        }
        byte[] produced = BlockAccessListDecoder.EncodeToBytes(generated);
        Hash256 hash = Keccak.Compute(produced);
        byte[] wire = (byte[])produced.Clone();
        MeasurePair("BAL decode / capture and decode", () => Decode(null),
            () => Decode(new PayloadBlockAccessList(produced, hash, generated.ItemCount)), repetitions: 32);

        void Decode(PayloadBlockAccessList? commitment)
        {
            ExecutionPayloadV4 request = new() { BlockAccessList = wire, PreparedAccessList = commitment };
            if (!request.TryDecodeBlockAccessList(Eip7928Constants.MaxItems(60_000_000, systemItemAllowance: false), out ReadOnlyBlockAccessList? decoded, out string? error, out _) || decoded.WireHash != hash)
                throw new InvalidOperationException(error);
        }
    }

    private static void MeasurePair(string name, Action baseline, Action candidate, int repetitions)
    {
        const int warmups = 30, samples = 160;
        double[] before = new double[samples], after = new double[samples], delta = new double[samples];
        for (int i = -warmups; i < samples; i++)
        {
            if (i == 0) Thread.Sleep(TimeSpan.FromSeconds(1));
            double a, b;
            if ((i & 1) == 0)
            {
                a = Measure(baseline);
                b = Measure(candidate);
            }
            else
            {
                b = Measure(candidate);
                a = Measure(baseline);
            }
            if (i < 0) continue;
            before[i] = a;
            after[i] = b;
            delta[i] = b - a;
        }

        Array.Sort(before);
        Array.Sort(after);
        Array.Sort(delta);
        TestContext.Out.WriteLine($"{name} (µs), baseline={Median(before):F3}, candidate={Median(after):F3}, paired delta={Median(delta):F3}");

        double Measure(Action action)
        {
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < repetitions; i++) action();
            return Stopwatch.GetElapsedTime(start).TotalMicroseconds / repetitions;
        }

        static double Median(double[] values) => (values[samples / 2 - 1] + values[samples / 2]) / 2;
    }
}
