// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Autofac;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Db;
using Nethermind.Evm.State;
using Nethermind.Evm.Tracing.State;
using Nethermind.Int256;
using Nethermind.Logging;
using Nethermind.Specs.Forks;
using Nethermind.State;
using NUnit.Framework;

namespace Nethermind.Store.Test;

/// <summary>
/// Seeded random walk over the storage journals: slot reads, writes and originals the way SLOAD and SSTORE take them,
/// transient reads and writes, nested snapshots and restores, storage clears and destroyed accounts, bursts that
/// write more cells than a small transaction does, commits with and without a storage tracer, state roots, resets
/// and several blocks. Every result, exception, traced change and root goes to a log, so two builds of the journal can
/// be compared byte for byte: run it against both and diff the logs (or compare the printed digests).
/// </summary>
/// <remarks>
/// Explicit: it records behaviour rather than asserting it. STORAGE_FUZZ_SEEDS sets the seed count (default 200),
/// STORAGE_FUZZ_OUT the log directory (default the test work directory).
/// </remarks>
[TestFixture(false)]
[TestFixture(true)]
[Explicit("Differential fuzz: compare its logs across builds")]
public class StorageJournalDifferentialFuzzTests(bool useFlat)
{
    private static readonly IReleaseSpec[] Specs = [Istanbul.Instance, Berlin.Instance, Cancun.Instance, Prague.Instance];

    private static readonly Address[] Addresses =
    [
        TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, Address.FromNumber(0x100), Address.FromNumber(0x101),
    ];

    [Test]
    public void Record()
    {
        int seeds = int.Parse(Environment.GetEnvironmentVariable("STORAGE_FUZZ_SEEDS") ?? "200");
        string outDir = Environment.GetEnvironmentVariable("STORAGE_FUZZ_OUT") ?? TestContext.CurrentContext.WorkDirectory;
        Directory.CreateDirectory(outDir);
        string file = Path.Combine(outDir, $"storage-fuzz-{(useFlat ? "flat" : "trie")}.log");
        using (StreamWriter log = new(file))
        {
            for (int seed = 0; seed < seeds; seed++)
            {
                log.WriteLine($"== seed {seed}");
                RunSeed(seed, log);
            }
        }

        using FileStream stream = File.OpenRead(file);
        TestContext.Out.WriteLine($"{file}: {seeds} seeds, sha256 {Convert.ToHexString(SHA256.HashData(stream))}");
    }

    private void RunSeed(int seed, StreamWriter log)
    {
        Random rnd = new(seed);
        IContainer? container = null;
        IWorldStateScopeProvider scopeProvider;
        if (useFlat)
        {
            (scopeProvider, container) = TestWorldStateFactory.CreateFlatScopeProvider(UnavailableStateHeaderProvider.Instance);
        }
        else
        {
            scopeProvider = new TrieStoreScopeProvider(TestTrieStoreFactory.Build(new MemDb(), LimboLogs.Instance), new MemDb(),
                UnavailableStateHeaderProvider.Instance, LimboLogs.Instance);
        }

        try
        {
            WorldState ws = new(scopeProvider, LimboLogs.Instance);
            BlockHeader baseBlock;
            using (ws.BeginScope(IWorldState.PreGenesis))
            {
                foreach (Address address in Addresses)
                {
                    if (rnd.Next(5) == 0) continue;
                    ws.CreateAccount(address, (UInt256)rnd.Next(1, 50), 1);
                    for (int slot = 0; slot < 6; slot++)
                    {
                        if (rnd.Next(2) == 0) ws.Set(new StorageCell(address, Slot(slot)), (UInt256)rnd.Next(1, 9));
                    }
                }

                ws.Commit(Cancun.Instance);
                ws.CommitTree(0);
                log.WriteLine($"G {ws.StateRoot}");
                baseBlock = Build.A.BlockHeader.WithStateRoot(ws.StateRoot).TestObject;
            }

            for (int block = 1; block <= 3; block++)
            {
                using (ws.BeginScope(baseBlock))
                {
                    RunBlock(ws, rnd, log);
                    try
                    {
                        ws.Commit(Cancun.Instance);
                        ws.CommitTree((ulong)block);
                        log.WriteLine($"BLOCK {block} {ws.StateRoot}");
                        baseBlock = Build.A.BlockHeader.WithNumber((ulong)block).WithStateRoot(ws.StateRoot).TestObject;
                    }
                    catch (Exception e)
                    {
                        log.WriteLine($"EB {e.GetType().Name}: {e.Message}");
                        return;
                    }
                }
            }
        }
        finally
        {
            container?.Dispose();
        }
    }

    // Low slots, as a contract's own variables use, and a few hashed ones, as mappings use; two of those share low bits.
    private static UInt256 Slot(int i) => i switch
    {
        < 6 => (UInt256)i,
        6 => new UInt256(Keccak.Compute("a").Bytes, isBigEndian: true),
        7 => new UInt256(Keccak.Compute("b").Bytes, isBigEndian: true),
        _ => (UInt256)i << 7,
    };

    private const int SlotCount = 10;

    private static void RunBlock(WorldState ws, Random rnd, StreamWriter log)
    {
        List<Snapshot> snapshots = [];
        Address recent = Addresses[0];
        for (int op = 0; op < 400; op++)
        {
            // Most operations stay on the last contract, as a call frame does.
            Address a = rnd.Next(4) != 0 ? recent : Addresses[rnd.Next(Addresses.Length)];
            recent = a;
            string n = a.Bytes[19].ToString("x2");
            StorageCell cell = new(a, Slot(rnd.Next(SlotCount)));
            string c = $"{n}/{cell.Index.u0 & 0xffff}";
            IReleaseSpec spec = Specs[rnd.Next(Specs.Length)];
            UInt256 value = rnd.Next(3) == 0 ? UInt256.Zero : (UInt256)rnd.Next(1, 6);
            int kind = rnd.Next(100);
            try
            {
                switch (kind)
                {
                    case < 20:
                        ws.Get(in cell, out UInt256 current);
                        log.WriteLine($"g {c} {current}");
                        break;
                    case < 40:
                        {
                            // SSTORE: the current value, then the original, then the write.
                            ws.Get(in cell, out UInt256 before);
                            ws.GetOriginal(in cell, out UInt256 original);
                            ws.Set(in cell, value);
                            log.WriteLine($"s {c} {before} {original} {value}");
                            break;
                        }
                    case < 43:
                        ws.GetOriginal(in cell, out UInt256 bare);
                        log.WriteLine($"o {c} {bare}");
                        break;
                    case < 50:
                        ws.GetTransientState(in cell, out UInt256 transient);
                        log.WriteLine($"tg {c} {transient}");
                        break;
                    case < 57:
                        ws.SetTransientState(in cell, value);
                        log.WriteLine($"ts {c} {value}");
                        break;
                    case < 68:
                        {
                            bool newTransaction = rnd.Next(3) == 0;
                            Snapshot snapshot = ws.TakeSnapshot(newTransaction);
                            snapshots.Add(snapshot);
                            log.WriteLine($"T {newTransaction} {snapshot.StorageSnapshot.PersistentStorageSnapshot} {snapshot.StorageSnapshot.TransientStorageSnapshot}");
                            break;
                        }
                    case < 77:
                        if (snapshots.Count > 0)
                        {
                            int i = rnd.Next(snapshots.Count);
                            ws.Restore(snapshots[i]);
                            log.WriteLine($"R {i}");
                            snapshots.RemoveRange(i + 1, snapshots.Count - i - 1);
                        }
                        break;
                    case < 79:
                        ws.ClearStorage(a);
                        log.WriteLine($"CL {n}");
                        break;
                    case < 80:
                        ws.MarkStorageDestroyed(a);
                        log.WriteLine($"MD {n}");
                        break;
                    case < 84:
                        {
                            // A transaction writing more cells than most do, over the contract's slots and beyond.
                            int count = rnd.Next(10, 40);
                            int start = rnd.Next(64);
                            StringBuilder burst = new("w");
                            for (int k = 0; k < count; k++)
                            {
                                StorageCell w = new(Addresses[rnd.Next(2)], (UInt256)(start + k));
                                if (rnd.Next(2) == 0)
                                {
                                    ws.SetTransientState(in w, value + (UInt256)k);
                                    burst.Append($" t{k}");
                                }
                                else
                                {
                                    ws.Get(in w, out UInt256 wBefore);
                                    ws.GetOriginal(in w, out UInt256 wOriginal);
                                    ws.Set(in w, rnd.Next(4) == 0 ? UInt256.Zero : value + (UInt256)k);
                                    burst.Append($" {k}:{wBefore}:{wOriginal}");
                                }
                            }
                            log.WriteLine(burst.ToString());
                            break;
                        }
                    case < 94:
                        Commit(ws, rnd, spec, log);
                        snapshots.Clear();
                        break;
                    case < 96:
                        ws.ResetTransient();
                        log.WriteLine("RT");
                        break;
                    case < 98:
                        ws.RecalculateStateRoot();
                        log.WriteLine($"H {ws.StateRoot}");
                        break;
                    case < 99:
                        ws.Reset(resetBlockChanges: false);
                        snapshots.Clear();
                        log.WriteLine("X");
                        break;
                    default:
                        ws.Commit(spec, NullStateTracer.Instance, commitRoots: true);
                        ws.RecalculateStateRoot();
                        snapshots.Clear();
                        log.WriteLine($"K! {ws.StateRoot}");
                        break;
                }
            }
            catch (Exception e)
            {
                log.WriteLine($"E{kind} {c} {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private static void Commit(WorldState ws, Random rnd, IReleaseSpec spec, StreamWriter log)
    {
        LoggingTracer? tracer = rnd.Next(2) == 0 ? new LoggingTracer() : null;
        bool commitRoots = rnd.Next(2) == 0;
        try
        {
            ws.Commit(spec, tracer ?? (IWorldStateTracer)NullStateTracer.Instance, commitRoots: commitRoots);
            log.WriteLine($"K {tracer is not null} {commitRoots}{tracer?.Log}");
        }
        catch
        {
            log.WriteLine($"K {tracer is not null} {commitRoots}{tracer?.Log} (threw)");
            throw;
        }
    }

    private sealed class LoggingTracer : IWorldStateTracer
    {
        public readonly StringBuilder Log = new();
        public bool IsTracingState => false;
        public bool IsTracingStorage => true;

        public void ReportBalanceChange(Address address, UInt256? before, UInt256? after) { }
        public void ReportCodeChange(Address address, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after) { }
        public void ReportNonceChange(Address address, UInt256? before, UInt256? after) { }
        public void ReportAccountRead(Address address) { }

        public void ReportStorageChange(in StorageCell storageCell, byte[] before, byte[] after)
            => Log.Append($" {Cell(storageCell)}:{before.ToHexString()}>{after.ToHexString()}");

        public void ReportStorageRead(in StorageCell storageCell) => Log.Append($" r{Cell(storageCell)}");
        public void ReportStorageClear(Address address) => Log.Append($" cl{address.Bytes[19]:x2}");
        public void ReportStorageRestore(in StorageCell storageCell, byte[] value) => Log.Append($" rs{Cell(storageCell)}:{value.ToHexString()}");

        private static string Cell(in StorageCell cell) => $"{cell.Address.Bytes[19]:x2}/{cell.Index.u0 & 0xffff}";
    }
}
