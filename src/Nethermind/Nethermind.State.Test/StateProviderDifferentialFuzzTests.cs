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
/// Seeded random walk over the account journal: reads, balance/nonce/code changes, account creation and deletion,
/// touches, nested snapshots and restores, commits with and without a state tracer, state roots, resets and several
/// blocks. Every result, exception, traced change and root goes to a log, so two builds of the journal can be compared
/// byte for byte: run it against both and diff the logs (or compare the printed digests).
/// </summary>
/// <remarks>
/// Explicit: it records behaviour rather than asserting it. STATE_FUZZ_SEEDS sets the seed count (default 200),
/// STATE_FUZZ_OUT the log directory (default the test work directory).
/// </remarks>
[TestFixture(false)]
[TestFixture(true)]
[Explicit("Differential fuzz: compare its logs across builds")]
public class StateProviderDifferentialFuzzTests(bool useFlat)
{
    private static readonly IReleaseSpec[] Specs = [Frontier.Instance, SpuriousDragon.Instance, Cancun.Instance, Prague.Instance];

    private static readonly byte[][] Codes =
    [
        [],
        [0x60, 0x00, 0x60, 0x00],
        [0x60, 0x01, 0x60, 0x01, 0x01],
        [0xef, 0x01, 0x00, .. new byte[20]],
    ];

    [Test]
    public void Record()
    {
        int seeds = int.Parse(Environment.GetEnvironmentVariable("STATE_FUZZ_SEEDS") ?? "200");
        string outDir = Environment.GetEnvironmentVariable("STATE_FUZZ_OUT") ?? TestContext.CurrentContext.WorkDirectory;
        Directory.CreateDirectory(outDir);
        string file = Path.Combine(outDir, $"state-fuzz-{(useFlat ? "flat" : "trie")}.log");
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
            // Ripemd (0x03) is SpuriousDragon's EIP-158 ignored account.
            Address[] addresses =
            [
                TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD, TestItem.AddressE,
                Address.FromNumber(3), Address.FromNumber(0x100),
            ];

            BlockHeader baseBlock;
            using (ws.BeginScope(IWorldState.PreGenesis))
            {
                for (int i = 0; i < addresses.Length; i++)
                {
                    switch (rnd.Next(4))
                    {
                        case 0: break;
                        case 1: ws.CreateAccount(addresses[i], UInt256.Zero); break;
                        default:
                            ws.CreateAccount(addresses[i], (UInt256)rnd.Next(1, 50), (ulong)rnd.Next(3));
                            if (rnd.Next(3) == 0) InsertCode(ws, addresses[i], Codes[rnd.Next(1, Codes.Length)], Cancun.Instance);
                            if (rnd.Next(2) == 0) ws.Set(new StorageCell(addresses[i], 1), (UInt256)rnd.Next(1, 9));
                            break;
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
                    RunBlock(ws, rnd, addresses, log);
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

    private static readonly Address[] WidePool = CreateWidePool();

    private static Address[] CreateWidePool()
    {
        Address[] pool = new Address[40];
        for (int i = 0; i < pool.Length; i++) pool[i] = Address.FromNumber((UInt256)(0x2A0 + i));
        return pool;
    }

    private static void RunBlock(WorldState ws, Random rnd, Address[] addresses, StreamWriter log)
    {
        List<Snapshot> snapshots = [];
        Snapshot? transactionStart = null;
        Address recent = addresses[0];
        for (int op = 0; op < 300; op++)
        {
            // Half the operations hit the last address again, as the EVM does, so the front cache sees use; a few
            // touch a wider pool so one commit window holds more accounts than the journal's initial capacity.
            Address a = rnd.Next(2) == 0 ? recent
                : rnd.Next(8) == 0 ? WidePool[rnd.Next(WidePool.Length)]
                : addresses[rnd.Next(addresses.Length)];
            recent = a;
            string n = a.Bytes[19].ToString("x2");
            IReleaseSpec spec = Specs[rnd.Next(Specs.Length)];
            UInt256 value = rnd.Next(4) == 0 ? UInt256.Zero : (UInt256)rnd.Next(1, 40);
            int kind = rnd.Next(100);
            try
            {
                switch (kind)
                {
                    case < 6: log.WriteLine($"b {n} {ws.GetBalance(a)}"); break;
                    case < 9: log.WriteLine($"n {n} {ws.GetNonce(a)}"); break;
                    case < 11: log.WriteLine($"h {n} {ws.GetCodeHash(a)}"); break;
                    case < 12: log.WriteLine($"c {n} {Convert.ToHexString(ws.GetCode(a).Span)}"); break;
                    case < 15: log.WriteLine($"x {n} {ws.AccountExists(a)} {ws.IsDeadAccount(a)} {ws.IsContract(a)}"); break;
                    case < 17: log.WriteLine($"z {n} {ws.IsNonZeroAccount(a, out bool exists)} {exists}"); break;
                    case < 20: log.WriteLine($"o {n} {ws.GetOriginalBalance(a)}"); break;
                    case < 30:
                        ws.AddToBalance(a, value, spec, out UInt256 added);
                        log.WriteLine($"+ {n} {value} {added}");
                        break;
                    case < 38:
                        ws.SubtractFromBalance(a, value, spec, out UInt256 subtracted);
                        log.WriteLine($"- {n} {value} {subtracted}");
                        break;
                    case < 43:
                        log.WriteLine($"+c {n} {value} {ws.AddToBalanceAndCreateIfNotExists(a, value, spec, out UInt256 old)} {old}");
                        break;
                    case < 48:
                        ws.IncrementNonce(a, (ulong)rnd.Next(1, 3), out ulong oldNonce);
                        log.WriteLine($"n+ {n} {oldNonce}");
                        break;
                    case < 50:
                        ws.DecrementNonce(a, 1);
                        log.WriteLine($"n- {n}");
                        break;
                    case < 53:
                        ulong nonce = (ulong)rnd.Next(5);
                        ws.SetNonce(a, nonce);
                        log.WriteLine($"n= {n} {nonce}");
                        break;
                    case < 55:
                        ws.SubtractFromBalanceAndSetNonce(a, value, (ulong)rnd.Next(5), spec);
                        log.WriteLine($"-n {n} {value}");
                        break;
                    case < 59:
                        ws.CreateAccount(a, value, (ulong)rnd.Next(2));
                        log.WriteLine($"C {n} {value}");
                        break;
                    case < 61:
                        ws.CreateAccountIfNotExists(a, value);
                        log.WriteLine($"Ci {n} {value}");
                        break;
                    case < 64:
                        ws.DeleteAccount(a);
                        log.WriteLine($"D {n}");
                        break;
                    case < 67:
                        log.WriteLine($"I {n} {InsertCode(ws, a, Codes[rnd.Next(Codes.Length)], spec)}");
                        break;
                    case < 68:
                        ws.CreateEmptyAccountIfDeleted(a);
                        log.WriteLine($"Z {n}");
                        break;
                    case < 70:
                        StorageCell cell = new(a, (UInt256)rnd.Next(3));
                        ws.Set(in cell, value);
                        log.WriteLine($"S {n}/{cell.Index} {value}");
                        break;
                    case < 78:
                        bool newTransaction = rnd.Next(3) == 0;
                        Snapshot snapshot = ws.TakeSnapshot(newTransaction);
                        snapshots.Add(snapshot);
                        if (newTransaction) transactionStart = snapshot;
                        log.WriteLine($"T {newTransaction} {snapshot.StateSnapshot}");
                        break;
                    case < 85:
                        if (snapshots.Count > 0)
                        {
                            int i = rnd.Next(snapshots.Count);
                            ws.Restore(snapshots[i]);
                            log.WriteLine($"R {i} {snapshots[i].StateSnapshot}");
                            snapshots.RemoveRange(i + 1, snapshots.Count - i - 1);
                            if (transactionStart is { } start && !snapshots.Contains(start)) transactionStart = null;
                        }
                        break;
                    case < 87:
                        // Re-applying a transaction's detached changes over the prefix it ran on, as block building does.
                        if (transactionStart is { } before)
                        {
                            WorldState.TransactionChanges? changes = ws.CaptureTransactionChanges(before, 1_000);
                            log.WriteLine($"A {changes is not null}");
                            if (changes is not null)
                            {
                                ws.Restore(before);
                                changes.Apply(ws);
                            }

                            snapshots.Clear();
                            transactionStart = null;
                        }
                        break;
                    case < 95:
                        Commit(ws, rnd, spec, log);
                        snapshots.Clear();
                        transactionStart = null;
                        break;
                    case < 97:
                        ws.RecalculateStateRoot();
                        log.WriteLine($"H {ws.StateRoot}");
                        break;
                    case < 98:
                        ws.Reset(resetBlockChanges: false);
                        snapshots.Clear();
                        transactionStart = null;
                        log.WriteLine("X");
                        break;
                    case < 99:
                        // A burst over many accounts grows the journal's per-account bookkeeping past its initial size.
                        int burstStart = rnd.Next(WidePool.Length);
                        int count = rnd.Next(17, 40);
                        for (int k = 0; k < count; k++)
                        {
                            Address w = WidePool[(burstStart + k) % WidePool.Length];
                            switch (rnd.Next(3))
                            {
                                case 0:
                                    log.WriteLine($"w {w.Bytes[19]:x2} {ws.GetBalance(w)}");
                                    break;
                                case 1:
                                    ws.AddToBalanceAndCreateIfNotExists(w, value, spec, out UInt256 burstOld);
                                    log.WriteLine($"w+ {w.Bytes[19]:x2} {burstOld}");
                                    break;
                                default:
                                    ws.CreateAccountIfNotExists(w, value);
                                    log.WriteLine($"wc {w.Bytes[19]:x2}");
                                    break;
                            }
                        }
                        break;
                    default:
                        ws.Commit(spec, NullStateTracer.Instance, commitRoots: true);
                        ws.RecalculateStateRoot();
                        snapshots.Clear();
                        transactionStart = null;
                        log.WriteLine($"K! {ws.StateRoot}");
                        break;
                }
            }
            catch (Exception e)
            {
                log.WriteLine($"E{kind} {n} {e.GetType().Name}: {e.Message}");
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

    private static bool InsertCode(WorldState ws, Address address, byte[] code, IReleaseSpec spec)
        => ws.InsertCode(address, ValueKeccak.Compute(code), code, spec);

    private sealed class LoggingTracer : IWorldStateTracer
    {
        public readonly StringBuilder Log = new();
        public bool IsTracingState => true;
        public bool IsTracingStorage => false;

        public void ReportBalanceChange(Address address, UInt256? before, UInt256? after) => Log.Append($" b{address.Bytes[19]:x2}:{before}>{after}");
        public void ReportCodeChange(Address address, ReadOnlyMemory<byte> before, ReadOnlyMemory<byte> after)
            => Log.Append($" c{address.Bytes[19]:x2}:{Convert.ToHexString(before.Span)}>{Convert.ToHexString(after.Span)}");
        public void ReportNonceChange(Address address, UInt256? before, UInt256? after) => Log.Append($" n{address.Bytes[19]:x2}:{before}>{after}");
        public void ReportAccountRead(Address address) => Log.Append($" r{address.Bytes[19]:x2}");
        public void ReportStorageChange(in StorageCell storageCell, byte[] before, byte[] after) { }
        public void ReportStorageRead(in StorageCell storageCell) { }
    }
}
