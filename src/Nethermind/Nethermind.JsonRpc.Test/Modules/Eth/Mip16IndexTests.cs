// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Nethermind.Blockchain;
using Nethermind.Blockchain.Find;
using Nethermind.Blockchain.Receipts;
using Nethermind.Blockchain.Synchronization;
using Nethermind.Blockchain.Tracing.ParityStyle;
using Nethermind.Core;
using Nethermind.Core.Crypto;
using Nethermind.Core.Extensions;
using Nethermind.Core.Specs;
using Nethermind.Core.Test.Blockchain;
using Nethermind.Core.Test.Builders;
using Nethermind.Db.LogIndex;
using Nethermind.Evm;
using Nethermind.Facade;
using Nethermind.Facade.Eth;
using Nethermind.Facade.Filters;
using Nethermind.Facade.Find;
using Nethermind.Int256;
using Nethermind.JsonRpc.Modules.Eth;
using Nethermind.JsonRpc.Modules.Eth.Query;
using Nethermind.Logging;
using Nethermind.Synchronization.FastBlocks;
using Nethermind.Synchronization.ParallelSync;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.JsonRpc.Test.Modules.Eth;

[TestFixture]
public class Mip16IndexTests
{
    private static byte[] TestHash(ulong bn, byte branch)
    {
        byte[] h = new byte[32];
        h[0] = branch;
        BinaryPrimitives.WriteUInt64LittleEndian(h.AsSpan(1, 8), bn);
        h[31] = 0xaa;
        return h;
    }

    private static Mip16Index.BlockEvent TestEvent(ulong b, byte branch, byte[] parent, bool traced, uint txCount, List<Mip16Index.Posting> posts)
    {
        byte[] miner = new byte[20];
        miner[0] = 0x11;
        return new Mip16Index.BlockEvent(b, TestHash(b, branch), parent, miner, 1_700_000_000UL + b * 12UL, traced, txCount, posts);
    }

    [Test]
    public void WyhashAndCrc32CCombine_MatchSpec()
    {
        byte[] a = Encoding.UTF8.GetBytes(string.Concat(System.Linq.Enumerable.Repeat("hello-hist0003-prefix-", 97)));
        byte[] b = Encoding.UTF8.GetBytes(string.Concat(System.Linq.Enumerable.Repeat("world-slots-suffix-123", 131)));
        byte[] all = [.. a, .. b];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Mip16Index.Crc32C("123456789"u8), Is.EqualTo(0xe3069283u));
            Assert.That(Mip16Index.Crc32CCombine(Mip16Index.Crc32C(a), Mip16Index.Crc32C(b), (ulong)b.Length), Is.EqualTo(Mip16Index.Crc32C(all)));
            // Wyhash64 final3 known-answer vectors covering all length branches (0, 1..3, 4..16, 17..48, >48) and all four WyS0..WyS3 constants.
            Assert.That(Mip16Index.Wyhash64([], Mip16Index.DefaultSeed), Is.EqualTo(0x9b8627fdf52f70acUL));
            Assert.That(Mip16Index.Wyhash64("abc"u8, Mip16Index.DefaultSeed), Is.EqualTo(0x6ccd447edd3df6a5UL));
            Assert.That(Mip16Index.Wyhash64("hello"u8, Mip16Index.DefaultSeed), Is.EqualTo(0xb814d11fc4ee8c6aUL));
            Assert.That(Mip16Index.Wyhash64("abcdefghijklmnopqrstuvwxyz"u8, Mip16Index.DefaultSeed), Is.EqualTo(0xedb7219c31d32edbUL));
            Assert.That(Mip16Index.Wyhash64("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"u8, Mip16Index.DefaultSeed), Is.EqualTo(0x66c613a48b9de6ddUL));
            Assert.That(Mip16Index.Wyhash64([], 0UL), Is.EqualTo(0x146a6b2ea9984c76UL));
            Assert.That(Mip16Index.Wyhash64("hello"u8, 0UL), Is.EqualTo(0x00ec2e2094795ab8UL));
        }
    }

    [Test]
    public void SyncToHeadSafe_CatchesAndLogsUnexpectedExceptions()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-safe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            IBlockFinder throwingFinder = Substitute.For<IBlockFinder>();
            throwingFinder.Head.Returns(_ => throw new FormatException("damaged record"));

            InterfaceLogger innerLogger = Substitute.For<InterfaceLogger>();
            innerLogger.IsWarn.Returns(true);
            ILogger logger = new(innerLogger);
            ILogManager logManager = new OneLoggerLogManager(logger);

            using Mip16IndexService svc = new(
                dir,
                throwingFinder,
                Substitute.For<IBlockchainBridge>(),
                Substitute.For<IReceiptFinder>(),
                Substitute.For<ISpecProvider>(),
                traceSource: null,
                startTimer: false,
                logManager: logManager);

            Assert.DoesNotThrow(() => svc.SyncToHeadSafe());
            innerLogger.Received(1).Warn(Arg.Is<string>(s => s.Contains("damaged record")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Test]
    public void ThreeWayChunksZeroCopyMergeAndQueries()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            byte[] a1 = new byte[20]; a1[0] = 1;
            byte[] a2 = new byte[20]; a2[0] = 2;
            byte[] a3 = new byte[20]; a3[0] = 3;
            byte[] a4 = new byte[20]; a4[0] = 4;
            byte[] a5 = new byte[20]; a5[0] = 5;
            ulong kInline1 = Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, a1);
            ulong kInline2 = Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, a2);
            ulong kFlat = Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, a3);
            ulong kDense = Mip16Index.HashTagAddr(Mip16Index.TagLogAddr, a4);
            ulong kMed = Mip16Index.HashTagAddr(Mip16Index.TagLogAddr, a5);

            Dictionary<ulong, byte[]> hashes = [];
            List<Mip16Index.BlockTx> want = [];
            byte[] prev = new byte[32];

            using Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 1, sealBlocks: 32, unfinalizedWindow: 8, compactFanin: 4);
            for (ulong b = 1; b <= 200; b++)
            {
                List<Mip16Index.Posting> posts = [];
                for (uint ti = 0; ti < 10; ti++)
                {
                    ulong g = (b - 1) * 10 + ti;
                    posts.Add(new(kDense, ti));
                    if (g % 25 == 0)
                    {
                        posts.Add(new(kMed, ti));
                        want.Add(new(b, ti));
                    }
                }
                if (b == 5) posts.Add(new(kInline1, 3));
                if (b == 7) { posts.Add(new(kInline2, 1)); posts.Add(new(kInline2, 4)); }
                if (b is >= 10 and < 20) posts.Add(new(kFlat, 2));
                Mip16Index.BlockEvent ev = TestEvent(b, 1, prev, b != 150, 10, posts);
                prev = ev.BlockHash;
                hashes[b] = ev.BlockHash;
                eng.PushBlock(ev);
            }
            eng.VerifyIntegrity();
            Assert.That(eng.SegmentCount, Is.LessThanOrEqualTo(3));

            Assert.Throws<IOException>(() => Mip16Index.Engine.Open(dir, 1));
            using Mip16Index.Engine ro = Mip16Index.Engine.OpenReadOnly(dir);
            byte[]? GetHash(ulong n) => hashes.GetValueOrDefault(n);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(eng.CoversRange(1, 200, true, GetHash), Is.False);
                Assert.That(eng.CoversRange(1, 149, true, GetHash), Is.True);
                Assert.That(eng.CoversRange(151, 200, true, GetHash), Is.True);
            }

            List<ulong[]> clauses = [[kDense], [kMed]];
            Assert.That(eng.TryQueryCandidates(clauses, 1, 200, false, false, GetHash, out List<Mip16Index.BlockTx> asc), Is.True);
            List<Mip16Index.BlockTx> wantDesc = [.. want];
            wantDesc.Reverse();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(asc, Is.EqualTo(want));
                Assert.That(ro.QueryCandidates(clauses, 1, 200, true), Is.EqualTo(wantDesc));
                Assert.That(ro.QueryCandidates([[kInline1]], 1, 200, false), Is.EqualTo(new List<Mip16Index.BlockTx> { new(5, 3) }));
                Assert.That(ro.QueryCandidates([[kInline2]], 1, 200, true), Is.EqualTo(new List<Mip16Index.BlockTx> { new(7, 4), new(7, 1) }));
                Assert.That(ro.QueryCandidates([[kFlat]], 1, 200, false).Count, Is.EqualTo(10));
                Assert.That(ro.QueryCandidates([[kInline1, kInline2]], 1, 200, false),
                    Is.EqualTo(new List<Mip16Index.BlockTx> { new(5, 3), new(7, 1), new(7, 4) }));
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void FailpointsTornWalReorgsAndGcSafety()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-fp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string unrelated = Path.Combine(dir, "keep-me.txt");
        File.WriteAllText(unrelated, "do not touch");
        try
        {
            byte[] addr = new byte[20]; addr[0] = 0x42;
            ulong k = Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, addr);
            Dictionary<ulong, byte[]> hashes = [];
            byte[] prev = new byte[32];

            using (Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 1, sealBlocks: 8, unfinalizedWindow: 4, maxSegTxs: 15, compactFanin: 4))
            {
                for (ulong b = 1; b <= 10; b++)
                {
                    Mip16Index.BlockEvent ev = TestEvent(b, 1, prev, true, 5, [new(k, 1)]);
                    prev = ev.BlockHash;
                    hashes[b] = ev.BlockHash;
                    eng.PushBlock(ev);
                }

                Mip16Index.FailPointHook = op =>
                {
                    if (op == "live.sync") { Mip16Index.FailPointHook = null; throw new IOException("injected live.sync"); }
                };
                Mip16Index.BlockEvent ev11 = TestEvent(11, 1, prev, true, 5, [new(k, 0)]);
                Assert.Throws<IOException>(() => eng.PushBlock(ev11));
                eng.PushBlock(ev11);
                prev = ev11.BlockHash;
                hashes[11] = ev11.BlockHash;

                Mip16Index.FailPointHook = op =>
                {
                    if (op == "manifest.syncdir") { Mip16Index.FailPointHook = null; throw new IOException("injected syncdir"); }
                };
                Assert.Throws<IOException>(() => eng.FlushSealed());
                Mip16Index.BlockEvent ev12 = TestEvent(12, 1, prev, true, 5, [new(k, 1)]);
                eng.PushBlock(ev12);
                hashes[12] = ev12.BlockHash;

                Assert.Throws<IOException>(() => eng.Reconcile(12, _ => null));
                Assert.That(eng.IndexedRange()!.Value.hi, Is.EqualTo(12UL));

                hashes[11] = TestHash(11, 2);
                hashes.Remove(12);
                ulong next = eng.Reconcile(11, n => hashes.GetValueOrDefault(n));
                Assert.That(next, Is.LessThanOrEqualTo(11UL));
                eng.VerifyIntegrity();
                eng.PushBlock(TestEvent(next, 2, hashes[next - 1], true, 5, [new(k, 0)]));
            }

            string[] liveFiles = [.. Directory.EnumerateFiles(dir, "live.*.log")];
            Assert.That(liveFiles, Is.Not.Empty);
            foreach (string lp in liveFiles)
            {
                using FileStream fs = new(lp, FileMode.Append, FileAccess.Write);
                fs.Write([1, 1, 0, 0, 0xde, 0xad]);
            }
            using (Mip16Index.Engine eng2 = Mip16Index.Engine.Open(dir, 1))
            {
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(eng2.Recovered, Is.True);
                    Assert.That(eng2.IndexedRange(), Is.EqualTo((1UL, 10UL)));
                }
                eng2.VerifyIntegrity();
            }
            Assert.That(File.ReadAllText(unrelated), Is.EqualTo("do not touch"));
        }
        finally
        {
            Mip16Index.FailPointHook = null;
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void GenesisCoverageAndBatchStreaming()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-gen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            byte[] a = new byte[20]; a[0] = 0x42;
            ulong k = Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, a);
            Dictionary<ulong, byte[]> hashes = new() { [0] = TestHash(0, 1) };
            byte[] prev = hashes[0];

            using Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 1, sealBlocks: 8, unfinalizedWindow: 4, compactFanin: 4);
            for (ulong b = 1; b <= 30; b++)
            {
                List<Mip16Index.Posting> posts = b % 2 == 0 ? [new(k, 0), new(k, 2)] : [];
                Mip16Index.BlockEvent ev = TestEvent(b, 1, prev, true, 3, posts);
                prev = ev.BlockHash;
                hashes[b] = ev.BlockHash;
                eng.PushBlock(ev);
            }
            byte[]? GetHash(ulong n) => hashes.GetValueOrDefault(n);
            List<ulong[]> clauses = [[k]];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(eng.TryQueryCandidates(clauses, 0, 0, false, false, GetHash, out List<Mip16Index.BlockTx> c0), Is.True);
                Assert.That(c0, Is.Empty);
                Assert.That(eng.TryQueryCandidates(clauses, 0, 30, false, true, GetHash, out List<Mip16Index.BlockTx> fullAsc), Is.True);
                Assert.That(eng.TryQueryCandidates(clauses, 0, 30, true, true, GetHash, out List<Mip16Index.BlockTx> fullDesc), Is.True);
                Assert.That(fullAsc.Count, Is.EqualTo(30));
                Assert.That(fullDesc.Count, Is.EqualTo(30));

                foreach (int maxBlocks in new[] { 1, 2, 5, 15, 32 })
                {
                    foreach (bool desc in new[] { false, true })
                    {
                        List<Mip16Index.BlockTx> want = desc ? fullDesc : fullAsc;
                        List<Mip16Index.BlockTx> got = [];
                        ulong curLo = 0, curHi = 30;
                        int batches = 0;
                        while (true)
                        {
                            batches++;
                            Assert.That(eng.TryQueryCandidatesBatch(clauses, curLo, curHi, desc, true, maxBlocks, GetHash, out List<Mip16Index.BlockTx> chunk, out ulong lastBlk, out bool hasMore), Is.True);
                            got.AddRange(chunk);
                            if (!hasMore) break;
                            if (desc) curHi = lastBlk - 1;
                            else curLo = lastBlk + 1;
                        }
                        Assert.That(got, Is.EqualTo(want));
                        if (maxBlocks == 1) Assert.That(batches, Is.EqualTo(15));
                        if (maxBlocks == 15) Assert.That(batches, Is.EqualTo(1));
                    }
                }
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void InvalidAnchorPreventsOpen()
    {
        string dir = Directory.CreateTempSubdirectory("mip16-anchor-").FullName;
        try
        {
            string path = Path.Combine(dir, "anchor.json");
            Mip16Index.SaveAnchor(dir, 4, TestHash(4, 1));
            string raw = File.ReadAllText(path);
            foreach (int end in new[] { raw.Length / 2, raw.Length - 1 })
            {
                File.WriteAllText(path, raw[..end]);
                Assert.Throws<IOException>(() => Mip16Index.Engine.Open(dir));
                Assert.Throws<IOException>(() => Mip16Index.Engine.OpenReadOnly(dir));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void CdnSnapshotAnchorAndMixedLiveQuery()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-cdn-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            byte[] addrA = new byte[20]; Array.Fill(addrA, (byte)0xa1);
            byte[] addrB = new byte[20]; Array.Fill(addrB, (byte)0xb2);
            byte[] t0 = new byte[32]; Array.Fill(t0, (byte)0x11);
            byte[] t1 = new byte[32]; Array.Fill(t1, (byte)0x22);

            List<Mip16Index.BlockEvent> cdnEvents = [];
            for (ulong b = 0; b <= 4; b++)
            {
                List<Mip16Index.Posting> posts = b == 2
                    ? [
                        new(Mip16Index.HashTagAddr(Mip16Index.TagLogAddr, addrA), 1),
                        new(Mip16Index.HashTagTopicAny(t0), 1),
                        new(Mip16Index.HashTagTopicAny(t1), 1),
                        new(Mip16Index.HashTagAddr(Mip16Index.TagTraceFrom, addrB), 1),
                    ]
                    : [];
                cdnEvents.Add(new Mip16Index.BlockEvent(
                    b, new byte[32], new byte[32], new byte[20], 0, true, b == 0 ? 0u : 2u, posts));
            }
            Mip16Index.BuildCdnSnapshotForTest(dir, 1, cdnEvents, Mip16Index.HistFlagUntypedTopics | Mip16Index.HistFlagNoTx);
            Mip16Index.SaveAnchor(dir, 3, TestHash(3, 1));
            Assert.Throws<IOException>(() => Mip16Index.Engine.Open(dir, 0));
            File.Delete(Path.Combine(dir, "anchor.json"));
            using (Mip16Index.Engine waiting = Mip16Index.Engine.Open(dir, 0))
                Assert.That(waiting.Reconcile(3, _ => null), Is.EqualTo(5UL));

            Dictionary<ulong, byte[]> hashes = [];
            for (ulong b = 0; b <= 8; b++) hashes[b] = TestHash(b, 1);
            byte[]? GetHash(ulong n) => hashes.GetValueOrDefault(n);

            using (Mip16Index.Engine unanchored = Mip16Index.Engine.Open(dir, 0, sealBlocks: 2, unfinalizedWindow: 1, compactFanin: 4))
            using (Assert.EnterMultipleScope())
            {
                Assert.That(unanchored.IndexedRange(), Is.EqualTo((0UL, 4UL)));
                Assert.That(unanchored.HasUnanchoredHashlessSnapshot, Is.True);
                Assert.That(unanchored.CoversRange(0, 4, false, GetHash), Is.False);
                // Reconcile must NOT mint anchor.json from local canonical hashes alone.
                Assert.That(unanchored.Reconcile(8, GetHash), Is.EqualTo(5UL));
                Assert.That(Mip16Index.ReadAnchor(dir), Is.Null);
                Assert.That(unanchored.CoversRange(0, 4, false, GetHash), Is.False);
                Assert.Throws<IOException>(() => unanchored.PushBlock(TestEvent(5, 1, hashes[4], true, 2, [])));
            }

            // Once an external anchor pins the snapshot boundary, Reconcile and CoversRange certify it.
            Mip16Index.SaveAnchor(dir, 4, hashes[4]);
            using Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 0, sealBlocks: 2, unfinalizedWindow: 1, compactFanin: 4);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(eng.IndexedRange(), Is.EqualTo((0UL, 4UL)));
                Assert.That(eng.HasUnanchoredHashlessSnapshot, Is.False);
                Assert.That(eng.Reconcile(8, GetHash), Is.EqualTo(5UL));
                Mip16Index.Anchor? anc = Mip16Index.ReadAnchor(dir);
                Assert.That(anc, Is.Not.Null);
                Assert.That(anc!.Value.Block, Is.EqualTo(4UL));
                Assert.That(anc.Value.Hash, Is.EqualTo(hashes[4]));
                Assert.That(eng.CoversRange(0, 4, true, GetHash), Is.True);

                for (ulong b = 5; b <= 8; b++)
                {
                    List<Mip16Index.Posting> posts = [];
                    if (b == 6 || b == 8)
                    {
                        uint ti = b == 6 ? 0u : 1u;
                        posts.Add(new(Mip16Index.HashTagAddr(Mip16Index.TagLogAddr, addrA), ti));
                        posts.Add(new(Mip16Index.HashTagAddrT0(addrA, t0), ti));
                        posts.Add(new(Mip16Index.HashTagT0Ti(Mip16Index.TagLogT0T1, t0, t1), ti));
                        posts.Add(new(Mip16Index.HashTagTopic(0, t0), ti));
                        posts.Add(new(Mip16Index.HashTagTopic(1, t1), ti));
                        posts.Add(new(Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, addrB), ti));
                        posts.Add(new(Mip16Index.HashTagAddr(Mip16Index.TagTraceFrom, addrB), ti));
                        posts.Add(new(Mip16Index.HashTagAddr(Mip16Index.TagEthOut, addrB), ti));
                    }
                    eng.PushBlock(TestEvent(b, 1, hashes[b - 1], true, 2, posts));
                }
                Assert.That(eng.SegmentCount, Is.GreaterThanOrEqualTo(2));

                List<Mip16Index.BlockTx> want = [new(2, 1), new(6, 0), new(8, 1)];
                List<Mip16Index.BlockTx> wantDesc = [new(8, 1), new(6, 0), new(2, 1)];
                byte[][][] topics = [[t0], [t1]];

                foreach (bool desc in new[] { false, true })
                {
                    List<Mip16Index.BlockTx> exp = desc ? wantDesc : want;
                    Assert.That(eng.TryQueryCandidatesBatchPlan((fl, _) => Mip16Index.BuildLogClauses(fl, [addrA], topics), 0, 8, desc, false, 64, GetHash, out List<Mip16Index.BlockTx> logs, out _, out _), Is.True);
                    Assert.That(logs, Is.EqualTo(exp));
                    Assert.That(eng.TryQueryCandidatesBatchPlan((fl, tr) => Mip16Index.BuildTxClauses(fl, tr, [addrB], null, null), 0, 8, desc, false, 64, GetHash, out List<Mip16Index.BlockTx> txs, out _, out _), Is.True);
                    Assert.That(txs, Is.EqualTo(exp));
                    Assert.That(eng.TryQueryCandidatesBatchPlan((fl, _) => Mip16Index.BuildFrameClauses(fl, true, [addrB], null, null), 0, 8, desc, true, 64, GetHash, out List<Mip16Index.BlockTx> xfers, out _, out _), Is.True);
                    Assert.That(xfers, Is.EqualTo(exp));
                }

                // A lagging head at the matching snapshot anchor must preserve both the sealed suffix (5..6) and live log (7..8).
                Assert.That(eng.Reconcile(4, GetHash), Is.EqualTo(9UL));
                Assert.That(eng.IndexedRange(), Is.EqualTo((0UL, 8UL)));

                hashes[5] = TestHash(5, 2);
                Assert.That(eng.Reconcile(5, GetHash), Is.EqualTo(5UL));
                Assert.That(eng.IndexedRange(), Is.EqualTo((0UL, 4UL)));

                hashes[4] = TestHash(4, 9);
                Assert.That(eng.CoversRange(0, 4, false, GetHash), Is.False);
                Assert.That(eng.Reconcile(5, GetHash), Is.EqualTo(0UL));
                Assert.That(eng.IndexedRange(), Is.Null);
                Assert.That(Mip16Index.ReadAnchor(dir), Is.Null);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class IncompleteTraceSource : IStoredTraceSource
    {
        public IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(
            ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
        {
            if (low <= 7 && high >= 7) throw new ResourceNotFoundException("traces of block 7 are not stored");
            yield break;
        }
    }

    [TestCase(65UL)]
    [TestCase(66UL)]
    public void MissingInteriorTracesRejectRange(ulong end)
    {
        IStoredTraceSource source = new IncompleteTraceSource();
        Assert.Throws<ResourceNotFoundException>(() => source.EnsureRangeAvailable(1, end, CancellationToken.None));
    }

    private sealed class MockTraceSource(TestRpcBlockchain chain) : IStoredTraceSource
    {
        public ulong PrunedBelow { get; set; }

        private static List<ParityLikeTxTrace> BuildBlockTraces(Block block)
        {
            List<ParityLikeTxTrace> list = [];
            for (int i = 0; i < block.Transactions.Length; i++)
            {
                Transaction tx = block.Transactions[i];
                ParityTraceAction act = new()
                {
                    Type = tx.To is null ? "create" : "call",
                    CallType = tx.To is null ? null : "call",
                    From = tx.SenderAddress ?? TestItem.AddressA,
                    To = tx.To ?? ContractAddress.From(tx.SenderAddress ?? TestItem.AddressA, tx.Nonce),
                    Value = tx.Value,
                    Gas = tx.GasLimit,
                    Input = tx.Data.ToArray(),
                    TraceAddress = Array.Empty<int>(),
                    Subtraces = [],
                    Result = new ParityTraceResult { GasUsed = 21_000, Output = [] }
                };
                list.Add(new ParityLikeTxTrace
                {
                    BlockHash = block.Hash!,
                    BlockNumber = (ulong)block.Number,
                    TransactionHash = tx.Hash!,
                    TransactionPosition = i,
                    Action = act
                });
            }
            return list;
        }

        public IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(
            ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
        {
            for (ulong bn = descending ? high : low; ; bn = descending ? bn - 1 : bn + 1)
            {
                if (bn > 0 && bn < PrunedBelow)
                    throw new ResourceNotFoundException($"traces of block {bn} are not stored");
                Block blk = chain.BlockFinder.FindBlock(bn)!;
                yield return (blk.Header, BuildBlockTraces(blk));
                if (bn == (descending ? low : high)) yield break;
            }
        }
    }

    [Test]
    public async Task IndexedQueryRpcModule_AscendingDescendingAndGenesisParity()
    {
        Hash256 topic = Keccak.Compute("Mip16Adapter(uint256)");
        byte[] initCode = Prepare.EvmCode
            .PushData(topic.Bytes.ToArray()).PushData(0).PushData(0).Op(Instruction.LOG1)
            .Done;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int b = 0; b < 5; b++)
        {
            ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            ulong nonceB = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
            Transaction tx1 = Build.A.Transaction.WithCode(initCode).WithNonce(nonceA).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Transaction tx2 = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(100).WithNonce(nonceB).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
            await chain.AddBlock(tx1, tx2);
        }

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-rpc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            MockTraceSource traces = new(chain);
            IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
            QueryRpcModule MakeMod(Mip16IndexService? svc)
            {
                QueryRpcModule m = new(
                    chain.BlockFinder,
                    chain.Bridge,
                    receipts,
                    chain.Container.Resolve<ILogFinder>(),
                    chain.Container.Resolve<FilterStore>(),
                    chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
                    chain.SpecProvider,
                    chain.RpcConfig,
                    chain.Container.Resolve<ILogIndexStorage>(),
                    traces);
                m.SetMip16Index(svc);
                return m;
            }

            using Mip16IndexService idxSvc = new(dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, traces, startTimer: false);
            idxSvc.SyncToHead();
            ulong head = (ulong)chain.BlockTree.Head!.Number;
            Assert.That(idxSvc.Covers(0, head, needTraces: true), Is.True);

            IQueryRpcModule nativeMod = MakeMod(null);
            IQueryRpcModule indexedMod = MakeMod(idxSvc);

            (string Method, string Primary, object Filter)[] cases =
            [
                ("eth_queryTransactions", "transactions", new { from = TestItem.AddressB }),
                ("eth_queryTransactions", "transactions", new { to = TestItem.AddressC }),
                ("eth_queryLogs", "logs", new { topics = new object?[] { topic } }),
                ("eth_queryTraces", "traces", new { from = TestItem.AddressB }),
                ("eth_queryTransfers", "transfers", new { to = TestItem.AddressC }),
            ];

            foreach ((string method, string primary, object filter) in cases)
            {
                foreach (bool desc in new[] { false, true })
                {
                    object req = new
                    {
                        fromBlock = desc ? head.ToHexString(true) : "0x0",
                        toBlock = desc ? "0x0" : head.ToHexString(true),
                        order = desc ? "desc" : "asc",
                        filter
                    };
                    string wantRaw = await RpcTest.TestSerializedRequest(nativeMod, method, req);
                    string gotRaw = await RpcTest.TestSerializedRequest(indexedMod, method, req);
                    JsonNode want = JsonNode.Parse(wantRaw)!["result"]!;
                    JsonNode got = JsonNode.Parse(gotRaw)!["result"]!;
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(got["data"]![primary]!.AsArray().Count, Is.GreaterThan(0), $"{method} desc={desc} returned empty");
                        Assert.That(got.ToJsonString(), Is.EqualTo(want.ToJsonString()), $"{method} desc={desc} mismatch");
                    }
                }
            }
            // After trace pruning, ALL 4 indexed trace/transfer cases (ASC/DESC) must return -32001 (not empty success).
            traces.PrunedBelow = 2;
            Address noMatchAddr = new("0x000000000000000000000000000000000000dead");
            foreach (string method in new[] { "eth_queryTraces", "eth_queryTransfers" })
            {
                foreach (bool desc in new[] { false, true })
                {
                    object prunedReq = new
                    {
                        fromBlock = desc ? head.ToHexString(true) : "0x1",
                        toBlock = desc ? "0x1" : head.ToHexString(true),
                        order = desc ? "desc" : "asc",
                        filter = new { from = noMatchAddr }
                    };
                    string gotPruned = await RpcTest.TestSerializedRequest(indexedMod, method, prunedReq);
                    JsonNode? errNode = JsonNode.Parse(gotPruned)!["error"];
                    using (Assert.EnterMultipleScope())
                    {
                        Assert.That(errNode, Is.Not.Null, $"{method} desc={desc} succeeded after trace pruning: {gotPruned}");
                        Assert.That(errNode!["code"]!.GetValue<int>(), Is.EqualTo(ErrorCodes.StandardResourceNotFound), $"{method} desc={desc} wrong error code");
                    }
                }
            }

            // Missing receipts on an interior block MUST return -32001 on indexed tx (with receipt fields) and log queries,
            // while tx queries without receipt fields still succeed.
            IReceiptFinder prunedReceipts = Substitute.For<IReceiptFinder>();
            prunedReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                return blk.Number == 3 ? [] : receipts.Get(blk);
            });
            QueryRpcModule prunedRcImpl = new(
                chain.BlockFinder,
                chain.Bridge,
                prunedReceipts,
                chain.Container.Resolve<ILogFinder>(),
                chain.Container.Resolve<FilterStore>(),
                chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
                chain.SpecProvider,
                chain.RpcConfig,
                chain.Container.Resolve<ILogIndexStorage>(),
                traces);
            prunedRcImpl.SetMip16Index(idxSvc);
            IQueryRpcModule prunedRcMod = prunedRcImpl;

            string prunedLogRes = await RpcTest.TestSerializedRequest(prunedRcMod, "eth_queryLogs", new
            {
                fromBlock = "0x1",
                toBlock = head.ToHexString(true),
                filter = new { address = noMatchAddr }
            });
            string prunedTxRes = await RpcTest.TestSerializedRequest(prunedRcMod, "eth_queryTransactions", new
            {
                fromBlock = "0x1",
                toBlock = head.ToHexString(true),
                filter = new { from = noMatchAddr }
            });
            string prunedTxHashOnlyRes = await RpcTest.TestSerializedRequest(prunedRcMod, "eth_queryTransactions", new
            {
                fromBlock = "0x1",
                toBlock = head.ToHexString(true),
                filter = new { from = noMatchAddr },
                fields = new { transactions = new[] { "hash" } }
            });
            using (Assert.EnterMultipleScope())
            {
                Assert.That(JsonNode.Parse(prunedLogRes)!["error"]?["code"]?.GetValue<int>(), Is.EqualTo(ErrorCodes.StandardResourceNotFound), prunedLogRes);
                Assert.That(JsonNode.Parse(prunedTxRes)!["error"]?["code"]?.GetValue<int>(), Is.EqualTo(ErrorCodes.StandardResourceNotFound), prunedTxRes);
                Assert.That(JsonNode.Parse(prunedTxHashOnlyRes)!["error"], Is.Null, prunedTxHashOnlyRes);
            }

            // The regenerating finder throws when neither stored receipts nor state are available.
            IReceiptFinder retained = Substitute.For<IReceiptFinder>();
            retained.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block block = ci.Arg<Block>();
                if (block.Number < 4 && block.Transactions.Length != 0)
                    throw new ResourceNotFoundException("receipts pruned");
                return receipts.Get(block);
            });
            using Mip16IndexService fresh = new(Path.Combine(dir, "retained"), chain.BlockFinder,
                chain.Bridge, retained, chain.SpecProvider, null);
            fresh.SyncToHead();
            Assert.That(fresh.Engine.IndexedRange(), Is.EqualTo((4UL, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void CrossLanguage_CanOpenExternalIndex()
    {
        string? env = Environment.GetEnvironmentVariable("MIP16_CROSS_DIR");
        if (string.IsNullOrEmpty(env)) Assert.Ignore("MIP16_CROSS_DIR not set");
        using Mip16Index.Engine eng = Mip16Index.Engine.OpenReadOnly(env);
        eng.VerifyIntegrity();
        (ulong lo, ulong hi)? rng = eng.IndexedRange();
        Assert.That(rng, Is.Not.Null);
        Assert.That(rng!.Value.hi, Is.GreaterThanOrEqualTo(rng.Value.lo));
        string qPath = Path.Combine(env, "queries.txt");
        string bPath = Path.Combine(env, "blocks.txt");
        if (File.Exists(qPath) && File.Exists(bPath))
        {
            Dictionary<ulong, byte[]> hashes = [];
            foreach (string line in File.ReadAllLines(bPath))
            {
                string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2) hashes[ulong.Parse(parts[0])] = Convert.FromHexString(parts[1]);
            }
            byte[]? GetHash(ulong n) => hashes.GetValueOrDefault(n);
            int checkedCount = 0;
            using (Assert.EnterMultipleScope())
            {
                foreach (string raw in File.ReadAllLines(qPath))
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    string[] p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string kind = p[0];
                    ulong qLo = ulong.Parse(p[1]), qHi = ulong.Parse(p[2]);
                    bool desc = p[3] == "1";
                    string arg = p[4];
                    List<Mip16Index.BlockTx> want = [];
                    if (p[5] != "-")
                    {
                        foreach (string pair in p[5].Split(','))
                        {
                            string[] bt = pair.Split(':');
                            want.Add(new(ulong.Parse(bt[0]), uint.Parse(bt[1])));
                        }
                    }
                    bool ok;
                    List<Mip16Index.BlockTx> got;
                    if (kind == "log")
                    {
                        string[] parts = arg.Split(':');
                        byte[] addr = Convert.FromHexString(parts[0]);
                        byte[][][] topics = [[Convert.FromHexString(parts[1])], [Convert.FromHexString(parts[2])]];
                        ok = eng.TryQueryCandidatesBatchPlan((fl, _) => Mip16Index.BuildLogClauses(fl, [addr], topics), qLo, qHi, desc, false, 64, GetHash, out got, out _, out _);
                    }
                    else if (kind == "tx")
                    {
                        byte[] from = Convert.FromHexString(arg);
                        ok = eng.TryQueryCandidatesBatchPlan((fl, tr) => Mip16Index.BuildTxClauses(fl, tr, [from], null, null), qLo, qHi, desc, false, 64, GetHash, out got, out _, out _);
                    }
                    else
                    {
                        byte[] from = Convert.FromHexString(arg);
                        ok = eng.TryQueryCandidatesBatchPlan((fl, _) => Mip16Index.BuildFrameClauses(fl, true, [from], null, null), qLo, qHi, desc, true, 64, GetHash, out got, out _, out _);
                    }
                    Assert.That(ok, Is.True, $"query rejected: {line}");
                    Assert.That(got, Is.EqualTo(want), $"query mismatch: {line}");
                    checkedCount++;
                }
                Assert.That(checkedCount, Is.GreaterThan(0));
            }
        }
    }

    [Test]
    public void Engine_SetStartBlockIfEmpty()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 1);
            eng.SetStartBlockIfEmpty(50);
            ulong next1 = eng.Reconcile(60, _ => null);
            eng.SetStartBlockIfEmpty(10);
            ulong next2 = eng.Reconcile(60, _ => null);
            eng.PushBlock(TestEvent(50, 1, TestHash(49, 1), true, 0, []));
            eng.SetStartBlockIfEmpty(100);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(next1, Is.EqualTo(50UL));
                Assert.That(next2, Is.EqualTo(50UL));
                Assert.That(eng.IndexedRange(), Is.EqualTo((50UL, 50UL)));
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class ConstantByteList(int count, byte[] item) : IReadOnlyList<byte[]>
    {
        public int Count => count;
        public byte[] this[int index] => item;
        public IEnumerator<byte[]> GetEnumerator()
        {
            for (int i = 0; i < count; i++) yield return item;
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Test]
    public void BuildClauses_LargeListCounts_DoNotOverflowCombinedKeyGuard()
    {
        // 46_341 * 46_341 overflows signed 32-bit int to a negative number (<= 32).
        const int overflowCount = 46_341;
        ConstantByteList addrs = new(overflowCount, new byte[20]);
        ConstantByteList sels = new(overflowCount, new byte[4]);
        ConstantByteList topics = new(overflowCount, new byte[32]);

        List<ulong[]>? txClauses = Mip16Index.BuildTxClauses(0u, false, null, addrs, sels);
        List<ulong[]>? logAddrT0 = Mip16Index.BuildLogClauses(0u, addrs, [topics]);
        List<ulong[]>? logT0T1 = Mip16Index.BuildLogClauses(0u, null, [topics, topics]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(txClauses, Is.Not.Null);
            Assert.That(txClauses!, Has.Count.EqualTo(1));
            Assert.That(txClauses![0], Has.Length.EqualTo(overflowCount));

            Assert.That(logAddrT0, Is.Not.Null);
            Assert.That(logAddrT0!, Has.Count.EqualTo(2));
            Assert.That(logAddrT0![0], Has.Length.EqualTo(overflowCount));
            Assert.That(logAddrT0![1], Has.Length.EqualTo(overflowCount));

            Assert.That(logT0T1, Is.Not.Null);
            Assert.That(logT0T1!, Has.Count.EqualTo(2));
            Assert.That(logT0T1![0], Has.Length.EqualTo(overflowCount));
            Assert.That(logT0T1![1], Has.Length.EqualTo(overflowCount));
        }
    }

    [Test]
    public void HistorySegment_Open_RejectsNegativeOrOverflowSectionOffsets()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-bounds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 1, sealBlocks: 2, unfinalizedWindow: 0))
            {
                eng.PushBlock(TestEvent(1, 1, TestHash(0, 1), true, 1, []));
                eng.PushBlock(TestEvent(2, 1, TestHash(1, 1), true, 1, []));
                eng.FlushSealed();
            }

            string dirFile = Directory.GetFiles(dir, "*.dir").Single();
            byte[] original = File.ReadAllBytes(dirFile);

            // Corrupt bucketsOff (offset 48) and tracedBitsOff (offset 96) to negative signed long values
            // with valid CRC32C footers; Engine.Open must reject with IOException, not crash.
            foreach (int fieldOffset in new[] { 40, 48, 56, 96 })
            {
                byte[] mutated = [.. original];
                BinaryPrimitives.WriteUInt64LittleEndian(mutated.AsSpan(fieldOffset, 8), ulong.MaxValue - 7UL);
                uint crc = Mip16Index.Crc32C(mutated.AsSpan(0, mutated.Length - 8));
                BinaryPrimitives.WriteUInt32LittleEndian(mutated.AsSpan(mutated.Length - 8, 4), crc);
                File.WriteAllBytes(dirFile, mutated);

                Assert.Throws<IOException>(() => Mip16Index.Engine.Open(dir, 1), $"fieldOffset={fieldOffset} should fail validation");
            }

            // Corrupt hiBlock < loBlock to verify DetectExistingStart rejects bad headers without unverified full Open.
            byte[] badRange = [.. original];
            BinaryPrimitives.WriteUInt64LittleEndian(badRange.AsSpan(8, 8), 10UL);
            BinaryPrimitives.WriteUInt64LittleEndian(badRange.AsSpan(16, 8), 5UL);
            File.WriteAllBytes(dirFile, badRange);
            Assert.Throws<IOException>(() => Mip16Index.Engine.Open(dir, 1));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public void Reconcile_HeadInsideSealedSegmentWithMatchingHash_PreservesSealedSegment()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-sealed-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Dictionary<ulong, byte[]> hashes = [];
            for (ulong b = 0; b <= 8; b++) hashes[b] = TestHash(b, 1);
            byte[]? GetHash(ulong n) => hashes.GetValueOrDefault(n);

            // Seal two segments: 1..4 and 5..8.
            using Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 1, sealBlocks: 4, unfinalizedWindow: 0);
            for (ulong b = 1; b <= 8; b++)
                eng.PushBlock(TestEvent(b, 1, hashes[b - 1], true, 1, []));
            eng.FlushSealed();
            Assert.That(eng.SegmentCount, Is.EqualTo(2));

            // Head at 0 (< _startBlock), 3 (inside seg 1), and 4 (exact seg 1 boundary) with matching hashes must preserve both segments.
            foreach (ulong laggingHead in new[] { 0UL, 3UL, 4UL })
            {
                ulong next = eng.Reconcile(laggingHead, GetHash);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(next, Is.EqualTo(9UL), $"head={laggingHead}");
                    Assert.That(eng.SegmentCount, Is.EqualTo(2), $"head={laggingHead}");
                    Assert.That(eng.IndexedRange(), Is.EqualTo((1UL, 8UL)), $"head={laggingHead}");
                }
            }

            // Divergent canonical hash at boundary 4 MUST roll back.
            hashes[4] = TestHash(4, 9);
            ulong afterFork = eng.Reconcile(4, GetHash);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(afterFork, Is.EqualTo(1UL));
                Assert.That(eng.SegmentCount, Is.EqualTo(0));
                Assert.That(eng.IndexedRange(), Is.Null);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test, NonParallelizable]
    public async Task PushBlock_SealAndCompact_AllowsConcurrentReaders()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-conc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        using ManualResetEventSlim enteredSegWrite = new(false);
        using ManualResetEventSlim releaseSegWrite = new(false);
        Task? writer = null;
        try
        {
            Dictionary<ulong, byte[]> hashes = [];
            for (ulong b = 0; b <= 30; b++) hashes[b] = TestHash(b, 1);
            byte[]? GetHash(ulong n) => hashes.GetValueOrDefault(n);
            byte[] addr = new byte[20];
            addr[0] = 0x42;

            using Mip16Index.Engine eng = Mip16Index.Engine.Open(dir, 1, sealBlocks: 2, unfinalizedWindow: 1, compactFanin: 2);
            eng.PushBlock(TestEvent(1, 1, hashes[0], true, 1, [new(Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, addr), 0)]));

            try
            {
                int paused = 0;
                Mip16Index.FailPointHook = op =>
                {
                    if (op == "seg.write" && Interlocked.Exchange(ref paused, 1) == 0)
                    {
                        enteredSegWrite.Set();
                        releaseSegWrite.Wait(5_000);
                    }
                };

                writer = Task.Run(() =>
                {
                    for (ulong b = 2; b <= 24; b++)
                    {
                        List<Mip16Index.Posting> posts = b % 3 == 0 ? [new(Mip16Index.HashTagAddr(Mip16Index.TagTxFrom, addr), 0)] : [];
                        eng.PushBlock(TestEvent(b, 1, hashes[b - 1], true, 1, posts));
                    }
                    eng.FlushSealed();
                });

                Assert.That(enteredSegWrite.Wait(5_000), Is.True, "writer should reach seg.write while sealing");

                // While the writer is paused inside seg.write, a concurrent reader MUST succeed without blocking on a write lock.
                bool ok = eng.TryQueryCandidatesBatchPlan(
                    (fl, tr) => Mip16Index.BuildTxClauses(fl, tr, [addr], null, null),
                    1, 1, desc: false, needTraces: false, maxBlocks: 64, GetHash,
                    out List<Mip16Index.BlockTx> cands, out _, out _);

                releaseSegWrite.Set();
                await writer;
                writer = null;

                using (Assert.EnterMultipleScope())
                {
                    Assert.That(ok, Is.True, "reader must succeed while writer is paused in seg.write");
                    Assert.That(cands, Is.EqualTo(new List<Mip16Index.BlockTx> { new(1, 0) }));
                    Assert.That(eng.CoversRange(1, 24, true, GetHash), Is.True);
                }
            }
            finally
            {
                Mip16Index.FailPointHook = null;
                releaseSegWrite.Set();
                if (writer is not null) await writer;
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class MismatchedHashTraceSource(TestRpcBlockchain chain, ulong mismatchBlock) : IStoredTraceSource
    {
        public IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(
            ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
        {
            for (ulong bn = descending ? high : low; ; bn = descending ? bn - 1 : bn + 1)
            {
                Block blk = chain.BlockFinder.FindBlock(bn)!;
                BlockHeader hdr = bn == mismatchBlock
                    ? Build.A.BlockHeader.WithNumber(bn).WithHash(Keccak.Compute("stale-reorg-block")).TestObject
                    : blk.Header;
                List<ParityLikeTxTrace> traces = [];
                for (int i = 0; i < blk.Transactions.Length; i++)
                {
                    Transaction tx = blk.Transactions[i];
                    traces.Add(new ParityLikeTxTrace
                    {
                        BlockHash = hdr.Hash!,
                        BlockNumber = bn,
                        TransactionHash = tx.Hash!,
                        TransactionPosition = i,
                        Action = new ParityTraceAction
                        {
                            Type = "call",
                            CallType = "call",
                            From = bn == mismatchBlock ? TestItem.AddressD : (tx.SenderAddress ?? TestItem.AddressA),
                            To = tx.To ?? TestItem.AddressC,
                            Value = tx.Value,
                            Gas = tx.GasLimit,
                            Input = Array.Empty<byte>(),
                            TraceAddress = Array.Empty<int>(),
                            Subtraces = [],
                            Result = new ParityTraceResult { GasUsed = 21_000, Output = Array.Empty<byte>() }
                        }
                    });
                }
                yield return (hdr, traces);
                if (bn == (descending ? low : high)) yield break;
            }
        }
    }

    [Test]
    public async Task ExtractPostings_DiscardsTracesOnBlockHashMismatch()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int b = 0; b < 3; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(10).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-trmismatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ulong head = (ulong)chain.BlockTree.Head!.Number;
            ulong mismatchBlk = head - 1;
            IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
            MismatchedHashTraceSource badTraces = new(chain, mismatchBlk);

            using Mip16IndexService svc = new(dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, badTraces, startTimer: false);
            svc.SyncToHead();

            using (Assert.EnterMultipleScope())
            {
                Assert.That(svc.Covers(1, head, needTraces: false), Is.True);
                Assert.That(svc.Covers(1, head, needTraces: true), Is.False);
                // Spoofed trace sender TestItem.AddressD from mismatched block must NOT be indexed.
                List<ulong[]> clauses = [[Mip16Index.HashTagAddr(Mip16Index.TagTraceFrom, TestItem.AddressD.Bytes)]];
                Assert.That(svc.TryQueryCandidates(clauses, 1, head, false, needTraces: false, out List<Mip16Index.BlockTx> cands), Is.True);
                Assert.That(cands, Is.Empty);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task IndexedQueryLogs_EmptyCandidateBlockAndPrefixCursorOnCancel()
    {
        Hash256 topicA = Keccak.Compute("Mip16EmptyCandA()");
        Hash256 topicB = Keccak.Compute("Mip16EmptyCandB()");
        byte[] emitA = Prepare.EvmCode
            .PushData(topicA.Bytes.ToArray()).PushData(0).PushData(0).Op(Instruction.LOG1)
            .Done;

        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        // Add an empty prefix block, then a candidate block, then another candidate block.
        await chain.AddBlock();
        ulong bEmptyPrefix = (ulong)chain.BlockTree.Head!.Number;

        ulong nonce1 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction tx1 = Build.A.Transaction.WithCode(emitA).WithNonce(nonce1).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(tx1);
        ulong bFalsePos = (ulong)chain.BlockTree.Head!.Number;

        ulong nonce2 = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        Transaction tx2 = Build.A.Transaction.WithCode(emitA).WithNonce(nonce2).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(tx2);
        ulong bCancel = (ulong)chain.BlockTree.Head!.Number;

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-logcand-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
            using Mip16IndexService svc = new(dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, null, startTimer: false);
            svc.SyncToHead();

            // Custom logFinder returns 0 logs for bFalsePos (completed empty candidate) and expires the controllable
            // scan budget deterministically once execution reaches bCancel, avoiding any wall-clock timer race.
            CancellationTokenSource scanBudget = new();
            ILogFinder logFinder = Substitute.For<ILogFinder>();
            logFinder.FindLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    BlockHeader fromHdr = ci.ArgAt<BlockHeader>(1);
                    CancellationToken ct = ci.ArgAt<CancellationToken>(3);
                    if ((ulong)fromHdr.Number == bCancel)
                    {
                        scanBudget.Cancel();
                        ct.ThrowIfCancellationRequested();
                    }
                    return Enumerable.Empty<FilterLog>();
                });

            QueryRpcModule impl = new(
                chain.BlockFinder,
                chain.Bridge,
                receipts,
                logFinder,
                chain.Container.Resolve<FilterStore>(),
                chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
                chain.SpecProvider,
                new JsonRpcConfig { Timeout = -1 },
                chain.Container.Resolve<ILogIndexStorage>(),
                mip16Index: svc)
            {
                ScanBudgetFactory = () => scanBudget,
            };
            IQueryRpcModule mod = impl;

            string raw = await RpcTest.TestSerializedRequest(mod, "eth_queryLogs", new
            {
                fromBlock = bEmptyPrefix.ToHexString(true),
                toBlock = bCancel.ToHexString(true),
                filter = new { topics = new object?[] { topicA, null } }
            });
            JsonNode parsed = JsonNode.Parse(raw)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(parsed["error"], Is.Null, $"expected partial page cursor, got: {raw}");
                string lastHex = parsed["result"]!["cursorBlock"]!["number"]!.GetValue<string>();
                Assert.That(Convert.ToUInt64(lastHex, 16), Is.EqualTo(bFalsePos));
            }

            // Also verify empty prefix cursor is preserved when the very first candidate cancels.
            CancellationTokenSource prefixScanBudget = new();
            ILogFinder cancelOnFirst = Substitute.For<ILogFinder>();
            cancelOnFirst.FindLogs(Arg.Any<LogFilter>(), Arg.Any<BlockHeader>(), Arg.Any<BlockHeader>(), Arg.Any<CancellationToken>())
                .Returns(ci =>
                {
                    CancellationToken ct = ci.ArgAt<CancellationToken>(3);
                    prefixScanBudget.Cancel();
                    ct.ThrowIfCancellationRequested();
                    return Enumerable.Empty<FilterLog>();
                });
            QueryRpcModule prefixImpl = new(
                chain.BlockFinder,
                chain.Bridge,
                receipts,
                cancelOnFirst,
                chain.Container.Resolve<FilterStore>(),
                chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
                chain.SpecProvider,
                new JsonRpcConfig { Timeout = -1 },
                chain.Container.Resolve<ILogIndexStorage>(),
                mip16Index: svc)
            {
                ScanBudgetFactory = () => prefixScanBudget,
            };
            IQueryRpcModule prefixMod = prefixImpl;

            string prefixRaw = await RpcTest.TestSerializedRequest(prefixMod, "eth_queryLogs", new
            {
                fromBlock = bEmptyPrefix.ToHexString(true),
                toBlock = bCancel.ToHexString(true),
                filter = new { topics = new object?[] { topicA, null } }
            });
            JsonNode prefixParsed = JsonNode.Parse(prefixRaw)!;
            using (Assert.EnterMultipleScope())
            {
                Assert.That(prefixParsed["error"], Is.Null, $"expected empty prefix cursor, got: {prefixRaw}");
                Assert.That(Convert.ToUInt64(prefixParsed["result"]!["cursorBlock"]!["number"]!.GetValue<string>(), 16), Is.EqualTo(bEmptyPrefix));
            }
            _ = topicB;
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_PrunedPrefixRestartsAndFastSyncDefersThenBackfills()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int b = 0; b < 5; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-lifecycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Fast sync: disabled capabilities defer anchoring; then partial floor indexes; then earlier floor backfills.
            EthCapabilities currentCaps = new(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(true),
                new ResourceAvailability(true),
                new ResourceAvailability(true),
                new ResourceAvailability(true));
            IEthCapabilitiesProvider capsProvider = Substitute.For<IEthCapabilitiesProvider>();
            capsProvider.GetCapabilities().Returns(_ => currentCaps);

            using (Mip16IndexService fastSvc = new(Path.Combine(dir, "fast"), chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, null, startTimer: false, capabilitiesProvider: capsProvider))
            {
                fastSvc.SyncToHead();
                Assert.That(fastSvc.Engine.IndexedRange(), Is.Null, "must defer anchoring while blocks/receipts are disabled");

                // Simulate partial history available starting at head - 1.
                ulong partialFloor = head - 1;
                IReceiptFinder partialReceipts = Substitute.For<IReceiptFinder>();
                bool fullAvailable = false;
                partialReceipts.Get(Arg.Any<Block>()).Returns(ci =>
                {
                    Block blk = ci.Arg<Block>();
                    if (!fullAvailable && (ulong)blk.Number < partialFloor && blk.Transactions.Length != 0)
                        throw new ResourceNotFoundException("not downloaded yet");
                    return receipts.Get(blk);
                });

                currentCaps = new(
                    new ChainHead(head, chain.BlockTree.Head!.Hash!),
                    new ResourceAvailability(false, partialFloor),
                    new ResourceAvailability(false, partialFloor),
                    new ResourceAvailability(false, partialFloor),
                    new ResourceAvailability(false, partialFloor));

                using Mip16IndexService backfillSvc = new(Path.Combine(dir, "backfill"), chain.BlockFinder, chain.Bridge, partialReceipts, chain.SpecProvider, null, startTimer: false, capabilitiesProvider: capsProvider);
                backfillSvc.SyncToHead();
                Assert.That(backfillSvc.Engine.IndexedRange(), Is.EqualTo((partialFloor, head)));

                // Now ancient sync finishes down to block 1 -> service resets and backfills.
                fullAvailable = true;
                currentCaps = new(
                    new ChainHead(head, chain.BlockTree.Head!.Hash!),
                    new ResourceAvailability(false, 1UL),
                    new ResourceAvailability(false, 1UL),
                    new ResourceAvailability(false, 1UL),
                    new ResourceAvailability(false, 1UL));
                backfillSvc.SyncToHead();
                Assert.That(backfillSvc.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
            }

            // 2. Non-empty index whose nextNum falls behind rolling pruning floor restarts at retainedFloor instead of stalling.
            ulong prunedBelow = head - 1;
            bool pruned = false;
            ulong visibleHead = 2;
            IBlockFinder bf = Substitute.For<IBlockFinder>();
            bf.Head.Returns(_ => chain.BlockFinder.FindBlock(visibleHead));
            bf.GetLowestBlock().Returns(_ => pruned ? prunedBelow : 0UL);
            bf.FindHeader(Arg.Any<ulong>()).Returns(ci =>
            {
                ulong n = ci.Arg<ulong>();
                if (n > visibleHead) return null;
                if (pruned && n < prunedBelow) return null;
                return chain.BlockFinder.FindHeader(n);
            });
            bf.FindBlock(Arg.Any<ulong>()).Returns(ci =>
            {
                ulong n = ci.Arg<ulong>();
                if (n > visibleHead) return null;
                if (pruned && n < prunedBelow) return null;
                return chain.BlockFinder.FindBlock(n);
            });

            EthCapabilities prunedCaps = new(
                new ChainHead(visibleHead, chain.BlockFinder.FindHeader(visibleHead)!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 0UL));
            IEthCapabilitiesProvider prunedCapsProvider = Substitute.For<IEthCapabilitiesProvider>();
            prunedCapsProvider.GetCapabilities().Returns(_ => prunedCaps);

            using Mip16IndexService pruneSvc = new(Path.Combine(dir, "pruned"), bf, chain.Bridge, receipts, chain.SpecProvider, null, startTimer: false, capabilitiesProvider: prunedCapsProvider);
            pruneSvc.SyncToHead();
            Assert.That(pruneSvc.Engine.IndexedRange(), Is.EqualTo((1UL, 2UL)));

            // Advance head and prune below prunedBelow; index must recover and index [prunedBelow..head].
            visibleHead = head;
            pruned = true;
            prunedCaps = new(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, prunedBelow),
                new ResourceAvailability(false, prunedBelow),
                new ResourceAvailability(false, prunedBelow),
                new ResourceAvailability(false, prunedBelow));
            pruneSvc.SyncToHead();
            Assert.That(pruneSvc.Engine.IndexedRange(), Is.EqualTo((prunedBelow, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_BackgroundOpenAndDisposeReleasesLock()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        await chain.AddBlock();
        IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-bgopen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (Mip16IndexService svc = new(dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, null, startTimer: true))
            {
                DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                while (!svc.IsReady && DateTime.UtcNow < deadline)
                    await Task.Delay(10);
                Assert.That(svc.IsReady, Is.True);
                await svc.StopAsync();
            }

            // Directory lock must be released on Dispose so a new instance can immediately open the same directory.
            using Mip16Index.Engine reopened = Mip16Index.Engine.Open(dir, 1);
            Assert.That(reopened, Is.Not.Null);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class CallbackBlockFinder(IBlockFinder inner, Action<ulong> onAccess) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindBlock(blockHash, options, blockNumber);
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options)
        {
            onAccess(blockNumber);
            return inner.FindBlock(blockNumber, options);
        }
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options)
        {
            onAccess(blockNumber);
            return inner.FindHeader(blockNumber, options);
        }
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory<ulong> blockNumbers, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    private sealed class CallbackTraceSource(IStoredTraceSource inner, Action<ulong> onRead) : IStoredTraceSource
    {
        public void EnsureRangeAvailable(ulong low, ulong high, CancellationToken cancellationToken) =>
            inner.EnsureRangeAvailable(low, high, cancellationToken);

        public IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(
            ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
        {
            onRead(low);
            return inner.Read(low, high, descending, addresses, cancellationToken);
        }
    }

    private sealed class CallbackLogFinder(ILogFinder inner, Action<ulong> onSingleBlock) : ILogFinder
    {
        public IEnumerable<FilterLog> FindLogs(LogFilter filter, CancellationToken cancellationToken = default) => inner.FindLogs(filter, cancellationToken);

        public IEnumerable<FilterLog> FindLogs(LogFilter filter, BlockHeader fromBlock, BlockHeader toBlock, CancellationToken cancellationToken = default)
        {
            if (fromBlock.Number == toBlock.Number) onSingleBlock(fromBlock.Number);
            return inner.FindLogs(filter, fromBlock, toBlock, cancellationToken);
        }
    }

    [Test]
    public async Task IndexedQuery_BatchContinuationMiss_FallsBackToNativeScan()
    {
        Hash256 topic = Keccak.Compute("Mip16BatchFallback()");
        byte[] emitLog = Prepare.EvmCode
            .PushData(topic.Bytes.ToArray()).PushData(0).PushData(0).Op(Instruction.LOG1)
            .Done;
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstMatch = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 5; b++)
        {
            ulong nonceA = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            ulong nonceB = chain.ReadOnlyState.GetNonce(TestItem.AddressB);
            Transaction tx1 = Build.A.Transaction.WithCode(emitLog).WithNonce(nonceA).WithGasLimit(1_000_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            Transaction tx2 = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(10).WithNonce(nonceB).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyB).TestObject;
            await chain.AddBlock(tx1, tx2);
        }

        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong triggerBlock = firstMatch + 1; // 2nd candidate in batch 1 ([firstMatch, firstMatch + 1]); batch 2 ([+2..+4]) will miss and resume natively.
        IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
        MockTraceSource traces = new(chain);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-cont-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            IQueryRpcModule nativeMod = new QueryRpcModule(
                chain.BlockFinder,
                chain.Bridge,
                receipts,
                chain.Container.Resolve<ILogFinder>(),
                chain.Container.Resolve<FilterStore>(),
                chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
                chain.SpecProvider,
                chain.RpcConfig,
                chain.Container.Resolve<ILogIndexStorage>(),
                traces);

            (string Method, object Filter)[] cases =
            [
                ("eth_queryTransactions", new { from = TestItem.AddressB }),
                ("eth_queryLogs", new { topics = new object?[] { topic } }),
                ("eth_queryTraces", new { from = TestItem.AddressB }),
            ];

            foreach ((string method, object filter) in cases)
            {
                string caseDir = Path.Combine(dir, method);
                Directory.CreateDirectory(caseDir);
                using Mip16IndexService svc = new(caseDir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, traces, startTimer: false);
                svc.SyncToHead();

                bool disposed = false;
                int txBlockHits = 0;
                void DisposeNow()
                {
                    if (!disposed)
                    {
                        disposed = true;
                        svc.Dispose();
                    }
                }

                // For transactions, preflight reads FindBlock(triggerBlock) once and batch 1 reads it a 2nd time; dispose on the 2nd hit.
                CallbackBlockFinder triggerFinder = new(chain.BlockFinder, bn =>
                {
                    if (method == "eth_queryTransactions" && bn == triggerBlock && ++txBlockHits >= 2)
                        DisposeNow();
                });
                CallbackLogFinder triggerLogs = new(chain.Container.Resolve<ILogFinder>(), bn =>
                {
                    if (method == "eth_queryLogs" && bn == triggerBlock)
                        DisposeNow();
                });
                CallbackTraceSource triggerTraces = new(traces, bn =>
                {
                    if (method == "eth_queryTraces" && bn == triggerBlock)
                        DisposeNow();
                });

                QueryRpcModule indexedImpl = new(
                    triggerFinder,
                    chain.Bridge,
                    receipts,
                    triggerLogs,
                    chain.Container.Resolve<FilterStore>(),
                    chain.Container.ResolveOptional<IBlockForRpcFactory>() ?? new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
                    chain.SpecProvider,
                    chain.RpcConfig,
                    chain.Container.Resolve<ILogIndexStorage>(),
                    triggerTraces,
                    mip16Index: svc)
                {
                    CandidateBatchBlocks = 2
                };

                object req = new { fromBlock = firstMatch.ToHexString(true), toBlock = head.ToHexString(true), filter };
                string wantRaw = await RpcTest.TestSerializedRequest(nativeMod, method, req);
                string gotRaw = await RpcTest.TestSerializedRequest((IQueryRpcModule)indexedImpl, method, req);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(disposed, Is.True, $"{method} should have triggered continuation miss");
                    Assert.That(JsonNode.Parse(gotRaw)!["result"]!.ToJsonString(), Is.EqualTo(JsonNode.Parse(wantRaw)!["result"]!.ToJsonString()), $"{method} continuation fallback failed: {gotRaw}");
                }
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_SkippedAncientReceiptsStartsAndDescendingDownloadDoesNotThrash()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int b = 0; b < 5; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-fastsync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. FastSync=true + DownloadReceiptsInFastSync=false: caps.Receipts.Disabled is true,
            // but SyncProgressResolver reports both feeds finished -> empty index MUST start on the retained suffix.
            ulong suffixFloor = head - 1;
            IReceiptFinder suffixReceipts = Substitute.For<IReceiptFinder>();
            suffixReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                if ((ulong)blk.Number < suffixFloor && blk.Transactions.Length != 0)
                    throw new ResourceNotFoundException("ancient receipts skipped");
                return receipts.Get(blk);
            });
            IEthCapabilitiesProvider skippedCaps = Substitute.For<IEthCapabilitiesProvider>();
            skippedCaps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, head),
                new ResourceAvailability(true),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, head)));
            ISyncProgressResolver finishedSync = Substitute.For<ISyncProgressResolver>();
            finishedSync.IsFastBlocksBodiesFinished().Returns(true);
            finishedSync.IsFastBlocksReceiptsFinished().Returns(true);

            using (Mip16IndexService skippedSvc = new(Path.Combine(dir, "skipped"), chain.BlockFinder, chain.Bridge, suffixReceipts, chain.SpecProvider, null, startTimer: false, capabilitiesProvider: skippedCaps, syncProgressResolver: finishedSync))
            {
                skippedSvc.SyncToHead();
                Assert.That(skippedSvc.Engine.IndexedRange(), Is.EqualTo((suffixFloor, head)));
            }

            // 2. Active descending ancient download: existing suffix must NOT be destructively reset while descending,
            // then backfills once when the ancient download finishes.
            bool receiptsFinished = false;
            ulong capOldest = head - 1;
            IEthCapabilitiesProvider descendingCaps = Substitute.For<IEthCapabilitiesProvider>();
            descendingCaps.GetCapabilities().Returns(_ => new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, head),
                new ResourceAvailability(false, capOldest),
                new ResourceAvailability(false, capOldest),
                new ResourceAvailability(false, head)));
            ISyncProgressResolver descendingSync = Substitute.For<ISyncProgressResolver>();
            descendingSync.IsFastBlocksBodiesFinished().Returns(true);
            descendingSync.IsFastBlocksReceiptsFinished().Returns(_ => receiptsFinished);

            using Mip16IndexService descSvc = new(Path.Combine(dir, "descending"), chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, null, startTimer: false, capabilitiesProvider: descendingCaps, syncProgressResolver: descendingSync);
            // Seed existing suffix starting at head - 1.
            descSvc.Engine.SetStartBlockIfEmpty(head - 1);
            receiptsFinished = true;
            descSvc.SyncToHead();
            Assert.That(descSvc.Engine.IndexedRange(), Is.EqualTo((head - 1, head)));

            // Now simulate active descending download publishing earlier floors (head - 3, then 1) while NOT finished.
            receiptsFinished = false;
            capOldest = head - 3;
            descSvc.SyncToHead();
            Assert.That(descSvc.Engine.IndexedRange(), Is.EqualTo((head - 1, head)), "must not reset while ancient download is still descending");

            capOldest = 1UL;
            descSvc.SyncToHead();
            Assert.That(descSvc.Engine.IndexedRange(), Is.EqualTo((head - 1, head)), "must still wait for download completion before resetting");

            // Once the ancient download finishes, a single backfill resets to 1..head.
            receiptsFinished = true;
            descSvc.SyncToHead();
            Assert.That(descSvc.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_SyncDisabledFastSyncRestart_StartsWithRealSyncProgressResolver()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int b = 0; b < 3; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        // Real SyncProgressResolver with FastSync=true, nonzero pivot, DownloadBodiesInFastSync=true, SynchronizationEnabled=false,
        // and an uninitialized BodiesSyncFeed (IsFinished == false). Empty index must NOT wait forever when sync cannot run.
        SyncConfig syncConfig = new()
        {
            SynchronizationEnabled = false,
            FastSync = true,
            PivotNumber = 2,
            DownloadBodiesInFastSync = true,
            DownloadReceiptsInFastSync = true,
        };
        IBarrierSyncFeed<BodiesSyncBatch> bodiesFeed = Substitute.For<IBarrierSyncFeed<BodiesSyncBatch>>();
        bodiesFeed.IsFinished.Returns(false);
        IBarrierSyncFeed<ReceiptsSyncBatch> receiptsFeed = Substitute.For<IBarrierSyncFeed<ReceiptsSyncBatch>>();
        receiptsFeed.IsFinished.Returns(false);
        IBarrierSyncFeed<BlockAccessListsSyncBatch> balFeed = Substitute.For<IBarrierSyncFeed<BlockAccessListsSyncBatch>>();
        balFeed.IsFinished.Returns(false);

        IBlockTree pivotTree = Substitute.For<IBlockTree>();
        pivotTree.SyncPivot.Returns((2UL, chain.BlockTree.FindHeader(2UL)?.Hash));
        SyncProgressResolver realResolver = new(
            pivotTree,
            Substitute.For<IFullStateFinder>(),
            syncConfig,
            bodiesFeed,
            receiptsFeed,
            balFeed);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-syncoff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.That(realResolver.IsFastBlocksBodiesFinished(), Is.False);
            using Mip16IndexService svc = new(
                dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, null,
                startTimer: false, syncProgressResolver: realResolver, syncConfig: syncConfig);
            svc.SyncToHead();
            Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_NonEmptyIndex_RecoversAcrossSkippedAncientReceiptPivotWithoutSkippingTransientGaps()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 5; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong initialHead = firstTxBlk;        // initially indexed [1..firstTxBlk]
        ulong pivot = firstTxBlk + 2;          // skipped ancient receipts through pivot; receipts available from pivot + 1 onward
        ulong suffixStart = pivot + 1;
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-skipreopen-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // 1. Seed a non-empty index up through initialHead.
            IBlockFinder initialFinder = Substitute.For<IBlockFinder>();
            initialFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(initialHead));
            initialFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= initialHead ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            initialFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= initialHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);
            using (Mip16IndexService seed = new(dir, initialFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)));
            }

            // 2. Reopen against a fast-synced DB with bodies from 1, pivot, skipped ancient receipts (Receipts.Disabled=true),
            // and receipts only from suffixStart onward (plus a transient miss at head on first pass).
            bool transientHeadMiss = true;
            IReceiptFinder skippedReceipts = Substitute.For<IReceiptFinder>();
            skippedReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                if ((ulong)blk.Number <= pivot && blk.Transactions.Length != 0)
                    return [];
                if (transientHeadMiss && (ulong)blk.Number == head && blk.Transactions.Length != 0)
                    return [];
                return fullReceipts.Get(blk);
            });

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, head),
                new ResourceAvailability(true),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, head)));
            ISyncProgressResolver syncResolver = Substitute.For<ISyncProgressResolver>();
            syncResolver.IsFastBlocksBodiesFinished().Returns(true);
            syncResolver.IsFastBlocksReceiptsFinished().Returns(true);
            syncResolver.SyncPivot.Returns((pivot, chain.BlockFinder.FindHeader(pivot)?.Hash));
            SyncConfig syncConfig = new() { FastSync = true, PivotNumber = pivot, DownloadBodiesInFastSync = true, DownloadReceiptsInFastSync = false };

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, chain.Bridge, skippedReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps, syncProgressResolver: syncResolver, syncConfig: syncConfig);

            // Must skip across the permanently skipped pivot [initialHead+1..pivot] to suffixStart,
            // stop at the transient head miss without discarding suffixStart, and finish head once it appears.
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head - 1)));

            // Calling SyncToHead again while head is transiently missing must keep [suffixStart..head-1].
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head - 1)));

            transientHeadMiss = false;
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_SkippedAncientReceipts_AdvancedResolverPivotAndTransientSuffixStartMiss()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 6; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong initialHead = firstTxBlk;        // indexed [1..initialHead]
        ulong originalPivot = firstTxBlk + 2;  // ancient receipts skipped through originalPivot
        ulong suffixStart = originalPivot + 1; // receipts actually start at suffixStart
        ulong advancedPivot = head - 1;        // SyncProgressResolver.SyncPivot moved past originalPivot
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-advpivot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            IBlockFinder initialFinder = Substitute.For<IBlockFinder>();
            initialFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(initialHead));
            initialFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= initialHead ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            initialFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= initialHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);

            // Case 1: Resolver SyncPivot has advanced to advancedPivot (> originalPivot), while receipts start at suffixStart.
            // Recovery must discover the actual receipt boundary suffixStart instead of jumping to advancedPivot + 1.
            string dirAdv = Path.Combine(dir, "adv");
            using (Mip16IndexService seed = new(dirAdv, initialFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)));
            }

            IReceiptFinder receiptsFromSuffix = Substitute.For<IReceiptFinder>();
            receiptsFromSuffix.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                if ((ulong)blk.Number <= originalPivot && blk.Transactions.Length != 0) return [];
                return fullReceipts.Get(blk);
            });
            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, head),
                new ResourceAvailability(true),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, head)));
            ISyncProgressResolver advResolver = Substitute.For<ISyncProgressResolver>();
            advResolver.IsFastBlocksBodiesFinished().Returns(true);
            advResolver.IsFastBlocksReceiptsFinished().Returns(true);
            advResolver.SyncPivot.Returns((advancedPivot, chain.BlockFinder.FindHeader(advancedPivot)?.Hash));
            SyncConfig advConfig = new() { FastSync = true, PivotNumber = originalPivot, DownloadBodiesInFastSync = true, DownloadReceiptsInFastSync = false };

            using (Mip16IndexService reopened = new(
                dirAdv, chain.BlockFinder, chain.Bridge, receiptsFromSuffix, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps, syncProgressResolver: advResolver, syncConfig: advConfig))
            {
                reopened.SyncToHead();
                Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
            }

            // Case 2: Transient miss at suffixStart (= pivot + 1) while head (= suffixStart + 1) is readable.
            // Must retry suffixStart without ResetToStart(head), then index [suffixStart..head] once suffixStart becomes readable.
            ulong narrowHead = suffixStart + 1;
            string dirTrans = Path.Combine(dir, "trans");
            using (Mip16IndexService seed = new(dirTrans, initialFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)));
            }

            IBlockFinder narrowFinder = Substitute.For<IBlockFinder>();
            narrowFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(narrowHead));
            narrowFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= narrowHead ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            narrowFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= narrowHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);

            bool transientSuffixMiss = true;
            IReceiptFinder transientReceipts = Substitute.For<IReceiptFinder>();
            transientReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                if ((ulong)blk.Number <= originalPivot && blk.Transactions.Length != 0) return [];
                if (transientSuffixMiss && (ulong)blk.Number == suffixStart && blk.Transactions.Length != 0) return [];
                return fullReceipts.Get(blk);
            });
            ISyncProgressResolver exactResolver = Substitute.For<ISyncProgressResolver>();
            exactResolver.IsFastBlocksBodiesFinished().Returns(true);
            exactResolver.IsFastBlocksReceiptsFinished().Returns(true);
            exactResolver.SyncPivot.Returns((originalPivot, chain.BlockFinder.FindHeader(originalPivot)?.Hash));
            IEthCapabilitiesProvider narrowCaps = Substitute.For<IEthCapabilitiesProvider>();
            narrowCaps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(narrowHead, chain.BlockFinder.FindHeader(narrowHead)!.Hash!),
                new ResourceAvailability(false, narrowHead),
                new ResourceAvailability(true),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, narrowHead)));

            using (Mip16IndexService reopened = new(
                dirTrans, narrowFinder, chain.Bridge, transientReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: narrowCaps, syncProgressResolver: exactResolver, syncConfig: advConfig))
            {
                reopened.SyncToHead();
                Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)), "must not discard earlier range and jump past transiently missing suffixStart");

                transientSuffixMiss = false;
                reopened.SyncToHead();
                Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, narrowHead)));
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_ActiveDescendingDownloadAboveIndexedTip_DoesNotDiscardExistingIndex()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 5; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong indexedTip = firstTxBlk + 1; // index covers 1..indexedTip
        ulong feedCursor = head - 1;       // descending receipt feed has reached head - 1 (> indexedTip)
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-descwait-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            IBlockFinder seedFinder = Substitute.For<IBlockFinder>();
            seedFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(indexedTip));
            seedFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= indexedTip ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            seedFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= indexedTip ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);
            using (Mip16IndexService seed = new(dir, seedFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, indexedTip)));
            }

            bool feedFinished = false;
            IReceiptFinder downloadingReceipts = Substitute.For<IReceiptFinder>();
            downloadingReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                if (!feedFinished && (ulong)blk.Number > indexedTip && (ulong)blk.Number < feedCursor && blk.Transactions.Length != 0)
                    return [];
                return fullReceipts.Get(blk);
            });
            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(_ => new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, head),
                new ResourceAvailability(false, feedFinished ? 1UL : feedCursor),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, head)));
            ISyncProgressResolver resolver = Substitute.For<ISyncProgressResolver>();
            resolver.IsFastBlocksBodiesFinished().Returns(true);
            resolver.IsFastBlocksReceiptsFinished().Returns(_ => feedFinished);

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, chain.Bridge, downloadingReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps, syncProgressResolver: resolver);

            // While descending download is still above indexedTip, existing [1..indexedTip] must NOT be discarded.
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, indexedTip)));

            // Once feed finishes, indexing resumes from indexedTip + 1 to head without losing 1..indexedTip.
            feedFinished = true;
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_DeriveFromState_RecoversWhenParentStateWindowAdvances()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 5; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong initialHead = firstTxBlk;
        ulong stateFloor = firstTxBlk + 2; // parent states below stateFloor expired; blocks >= stateFloor + 1 can regenerate
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-stateexp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Seed a non-empty index up through initialHead.
            IBlockFinder seedFinder = Substitute.For<IBlockFinder>();
            seedFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(initialHead));
            seedFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= initialHead ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            seedFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= initialHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);
            using (Mip16IndexService seed = new(dir, seedFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)));
            }

            // Simulate Receipt.DeriveFromState: keep stored receipts through initialHead, omit receipt bodies
            // for initialHead+1..stateFloor while parent states below stateFloor expired, and keep bodies intact (Blocks.OldestBlock=0).
            IReceiptStorage omittedStorage = Substitute.For<IReceiptStorage>();
            omittedStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                // Stored for 1..initialHead and derivable for blocks > stateFloor; missing for initialHead+1..stateFloor.
                return (ulong)blk.Number <= initialHead || (ulong)blk.Number > stateFloor ? fullReceipts.Get(blk) : [];
            });
            Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv> failingEnv =
                Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>>();
            failingEnv.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>?>())
                .Returns(false);
            Nethermind.Consensus.Receipts.ReceiptsRegenerator regenerator = new(
                failingEnv,
                chain.SpecProvider,
                new ReceiptsRootCalculator(),
                chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
                Nethermind.Consensus.NoPoS.Instance,
                LimboLogs.Instance);
            Nethermind.Consensus.Receipts.RegeneratingReceiptFinder regeneratingFinder = new(
                omittedStorage,
                chain.BlockFinder,
                regenerator);

            Nethermind.Facade.IBlockchainBridge stateBridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
            stateBridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(ci => chain.Bridge.RecoverTxSender(ci.ArgAt<Transaction>(0), ci.ArgAt<bool>(1)));
            stateBridge.HasFullStateForBlock(Arg.Any<BlockHeader?>()).Returns(ci => ci.Arg<BlockHeader?>() is { } hdr && (ulong)hdr.Number >= stateFloor);

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, stateFloor),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, stateFloor)));

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, stateBridge, regeneratingFinder, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((stateFloor + 1, head)));

            // Subsequent ticks must NOT discard the recovered suffix even though BlockReady(1) succeeds via stored early receipts.
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((stateFloor + 1, head)));
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((stateFloor + 1, head)));

            // Variant 2: Omit receipts ONLY for initialHead + 1 while keeping stateFloor's receipts on disk.
            // Recovery must walk back from stateFloor + 1 and start at stateFloor (immediately above the hole),
            // and subsequent ticks must not re-read stateFloor on every tick.
            string dirWalkBack = Path.Combine(dir, "walkback");
            using (Mip16IndexService seed2 = new(dirWalkBack, seedFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed2.SyncToHead();
                Assert.That(seed2.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)));
            }

            int stateFloorReads = 0;
            IReceiptStorage partialGapStorage = Substitute.For<IReceiptStorage>();
            partialGapStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                ulong bn = (ulong)blk.Number;
                if (bn == stateFloor) Interlocked.Increment(ref stateFloorReads);
                return bn == initialHead + 1 ? [] : fullReceipts.Get(blk);
            });
            Nethermind.Consensus.Receipts.RegeneratingReceiptFinder partialRegenFinder = new(
                partialGapStorage,
                chain.BlockFinder,
                regenerator);

            using Mip16IndexService reopened2 = new(
                dirWalkBack, chain.BlockFinder, stateBridge, partialRegenFinder, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            reopened2.SyncToHead();
            Assert.That(reopened2.Engine.IndexedRange(), Is.EqualTo((stateFloor, head)));
            int readsAfterRecovery = stateFloorReads;
            reopened2.SyncToHead();
            reopened2.SyncToHead();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened2.Engine.IndexedRange(), Is.EqualTo((stateFloor, head)));
                Assert.That(stateFloorReads, Is.EqualTo(readsAfterRecovery), "subsequent ticks must stop at the hole instead of re-reading stateFloor");
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_OrdinaryReceiptFinder_InteriorMissingReceiptDoesNotDiscardUsableSuffix()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 6; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong holeBlock = firstTxBlk + 1;       // missing interior receipt
        ulong suffixStart = firstTxBlk + 3;     // index already covers [suffixStart..head]; [holeBlock+1..suffixStart-1] also stored
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-interiorhole-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Seed an index covering [suffixStart..head].
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.Engine.SetStartBlockIfEmpty(suffixStart);
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
            }

            // Reopen with ordinary stored receipt finder (DeriveFromState=false), all bodies present,
            // receipts stored for both endpoints (1 and suffixStart - 1) but missing at interior holeBlock.
            int preSuffixReads = 0;
            IReceiptFinder interiorHoleReceipts = Substitute.For<IReceiptFinder>();
            interiorHoleReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                ulong bn = (ulong)blk.Number;
                if (bn == suffixStart - 1) Interlocked.Increment(ref preSuffixReads);
                return bn == holeBlock ? [] : fullReceipts.Get(blk);
            });
            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL)));

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, chain.Bridge, interiorHoleReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
            int readsAfterTick1 = preSuffixReads;
            reopened.SyncToHead();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)), "interior missing receipt must keep the usable suffix intact");
                Assert.That(preSuffixReads, Is.EqualTo(readsAfterTick1), "second tick should check the cached hole first instead of rescanning the tail");
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_DeriveFromState_PreByzantiumMissingReceiptDoesNotDiscardSuffix()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 6; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong preByzHole = firstTxBlk + 1;   // pre-EIP-658 nonempty block missing stored receipts
        ulong eip658Block = firstTxBlk + 2;  // Byzantium / EIP-658 activates here
        ulong suffixStart = firstTxBlk + 3;  // existing index covers [suffixStart..head]
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        // Spec provider where blocks < eip658Block are pre-Byzantium (IsEip658Enabled = false) and >= eip658Block are post-Byzantium.
        ISpecProvider mixedSpec = Substitute.For<ISpecProvider>();
        mixedSpec.GetSpec(Arg.Any<ForkActivation>()).Returns(ci =>
            ci.Arg<ForkActivation>().BlockNumber < eip658Block ? Nethermind.Specs.Forks.SpuriousDragon.Instance : Nethermind.Specs.Forks.Osaka.Instance);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-prebyz-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.Engine.SetStartBlockIfEmpty(suffixStart);
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
            }

            // Full state available everywhere, DeriveFromState on, all bodies intact, only preByzHole missing stored receipts.
            IReceiptStorage storage = Substitute.For<IReceiptStorage>();
            storage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci =>
                (ulong)ci.Arg<Block>().Number == preByzHole ? [] : fullReceipts.Get(ci.Arg<Block>()));
            Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv> failingEnv =
                Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>>();
            failingEnv.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>?>())
                .Returns(false);
            Nethermind.Consensus.Receipts.ReceiptsRegenerator regenerator = new(
                failingEnv,
                mixedSpec,
                new ReceiptsRootCalculator(),
                chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
                Nethermind.Consensus.NoPoS.Instance,
                LimboLogs.Instance);
            Nethermind.Consensus.Receipts.RegeneratingReceiptFinder regeneratingFinder = new(
                storage, chain.BlockFinder, regenerator);

            Nethermind.Facade.IBlockchainBridge fullStateBridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
            fullStateBridge.HasFullStateForBlock(Arg.Any<BlockHeader?>()).Returns(true);
            fullStateBridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(ci => chain.Bridge.RecoverTxSender(ci.ArgAt<Transaction>(0), ci.ArgAt<bool>(1)));

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL)));

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, fullStateBridge, regeneratingFinder, mixedSpec, null,
                startTimer: false, capabilitiesProvider: caps);

            reopened.SyncToHead();
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)),
                "pre-EIP-658 missing receipt cannot be regenerated from parent state and must not discard the suffix");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_OrdinaryReceiptFinder_MissingReceiptAtExistingSuffixStartDoesNotDiscardSuffix()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 2; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        await chain.AddBlock(); // empty block right before suffixStart
        for (int b = 0; b < 3; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong suffixStart = firstTxBlk + 3; // first nonempty block after empty block
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-suffixhole-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.Engine.SetStartBlockIfEmpty(suffixStart);
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
            }

            // Restart with DeriveFromState=false where 1..suffixStart-1 are readable but suffixStart's own receipt is missing.
            IReceiptFinder missingSuffixStartReceipts = Substitute.For<IReceiptFinder>();
            missingSuffixStartReceipts.Get(Arg.Any<Block>()).Returns(ci =>
                (ulong)ci.Arg<Block>().Number == suffixStart ? [] : fullReceipts.Get(ci.Arg<Block>()));
            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL)));

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, chain.Bridge, missingSuffixStartReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            reopened.SyncToHead();
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)),
                "must verify replayability through the existing indexed tip before discarding the suffix");
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_OrdinaryReceiptFinder_EmptyDirRecoversTailAfterPermanentGapWithoutDroppingOnTransientMiss()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 6; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong gapStart = firstTxBlk + 1;
        ulong tailStart = firstTxBlk + 3;
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
        caps.GetCapabilities().Returns(new EthCapabilities(
            new ChainHead(head, chain.BlockTree.Head!.Hash!),
            new ResourceAvailability(false, 0UL),
            new ResourceAvailability(false, 1UL),
            new ResourceAvailability(false, 1UL),
            new ResourceAvailability(false, 0UL)));

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-tailrec-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Case 1: Transient miss at gapStart must NOT drop the indexed prefix (1..gapStart-1).
            bool transientMissing = true;
            IReceiptFinder transientReceipts = Substitute.For<IReceiptFinder>();
            transientReceipts.Get(Arg.Any<Block>()).Returns(ci =>
                transientMissing && (ulong)ci.Arg<Block>().Number == gapStart ? [] : fullReceipts.Get(ci.Arg<Block>()));

            using (Mip16IndexService svc = new(
                Path.Combine(dir, "transient"), chain.BlockFinder, chain.Bridge, transientReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps))
            {
                svc.SyncToHead();
                Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, gapStart - 1)));

                // One retry tick while transiently missing still keeps the prefix.
                svc.SyncToHead();
                Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, gapStart - 1)));

                // Once the transient miss clears, indexing completes [1..head] without losing the prefix.
                transientMissing = false;
                svc.SyncToHead();
                Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
            }

            // Case 2: Permanent gap [gapStart..tailStart-1] starting from an empty directory on full sync without pruning.
            IReceiptFinder permanentGapReceipts = Substitute.For<IReceiptFinder>();
            permanentGapReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                ulong bn = (ulong)ci.Arg<Block>().Number;
                return bn >= gapStart && bn < tailStart ? [] : fullReceipts.Get(ci.Arg<Block>());
            });

            using Mip16IndexService permSvc = new(
                Path.Combine(dir, "permanent"), chain.BlockFinder, chain.Bridge, permanentGapReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            permSvc.SyncToHead();
            Assert.That(permSvc.Engine.IndexedRange(), Is.EqualTo((1UL, gapStart - 1)));

            // Tick 2 retries once (protecting against transient misses); Tick 3 confirms permanent gap and recovers [tailStart..head].
            permSvc.SyncToHead();
            Assert.That(permSvc.Engine.IndexedRange(), Is.EqualTo((1UL, gapStart - 1)));

            permSvc.SyncToHead();
            Assert.That(permSvc.Engine.IndexedRange(), Is.EqualTo((tailStart, head)));

            // Subsequent ticks keep the recovered tail intact.
            permSvc.SyncToHead();
            Assert.That(permSvc.Engine.IndexedRange(), Is.EqualTo((tailStart, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_FullInfoReceiptFinder_UsesReceiptStoragePresenceProbeWithoutDecodingBodies()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 5; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong holeBlock = firstTxBlk + 1;
        ulong suffixStart = firstTxBlk + 3;
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-fastprobe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.Engine.SetStartBlockIfEmpty(suffixStart);
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
            }

            // Production registration wraps IReceiptStorage in FullInfoReceiptFinder (which does not implement IReceiptStorage).
            // Injecting receiptStorage separately lets CanBackfillRange probe presence via HasBlock with 0 FindBlock body decodes.
            IReceiptStorage holeStorage = Substitute.For<IReceiptStorage>();
            holeStorage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci =>
                ci.ArgAt<ulong>(0) != holeBlock && chain.ReceiptStorage.HasBlock(ci.ArgAt<ulong>(0), ci.ArgAt<Hash256>(1)));
            holeStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci =>
                (ulong)ci.Arg<Block>().Number == holeBlock ? [] : chain.ReceiptStorage.Get(ci.Arg<Block>()));
            FullInfoReceiptFinder fullInfoFinder = new(holeStorage, Substitute.For<IReceiptsRecovery>(), chain.BlockFinder);

            int findBlockCalls = 0;
            IBlockFinder countingFinder = new CallbackBlockFinder(chain.BlockFinder, _ => { });
            CountingBodyBlockFinder bodyCounter = new(chain.BlockFinder, () => Interlocked.Increment(ref findBlockCalls));
            _ = countingFinder;

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL)));

            using Mip16IndexService reopened = new(
                dir, bodyCounter, chain.Bridge, fullInfoFinder, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps, receiptStorage: holeStorage);

            reopened.SyncToHead();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
                Assert.That(findBlockCalls, Is.EqualTo(0), "backfill presence probes through FullInfoReceiptFinder must not decode block bodies");
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    private sealed class CountingBodyBlockFinder(IBlockFinder inner, Action onFindBlock) : IBlockFinder
    {
        public Hash256? HeadHash => inner.HeadHash;
        public Hash256? GenesisHash => inner.GenesisHash;
        public Hash256? PendingHash => inner.PendingHash;
        public Hash256? FinalizedHash => inner.FinalizedHash;
        public Hash256? SafeHash => inner.SafeHash;
        public Block? Head => inner.Head;
        public long CanonicalChainVersion => inner.CanonicalChainVersion;
        public Block? FindBlock(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) { onFindBlock(); return inner.FindBlock(blockHash, options, blockNumber); }
        public Block? FindBlock(ulong blockNumber, BlockTreeLookupOptions options) { onFindBlock(); return inner.FindBlock(blockNumber, options); }
        public bool HasBlock(ulong blockNumber, Hash256 blockHash) => inner.HasBlock(blockNumber, blockHash);
        public (BlockInfo? Info, ChainLevelInfo? Level) GetInfo(ulong number, Hash256 blockHash) => inner.GetInfo(number, blockHash);
        public UInt256? GetTotalDifficulty(BlockHeader header) => inner.GetTotalDifficulty(header);
        public BlockHeader? FindHeader(Hash256 blockHash, BlockTreeLookupOptions options, ulong? blockNumber = null) => inner.FindHeader(blockHash, options, blockNumber);
        public BlockHeader? FindHeader(ulong blockNumber, BlockTreeLookupOptions options) => inner.FindHeader(blockNumber, options);
        public void FindCanonicalHeadersIfBloomMatches(ulong firstBlockNumber, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(firstBlockNumber, bloomMatches, headers, found);
        public void FindCanonicalHeadersIfBloomMatches(ReadOnlyMemory<ulong> blockNumbers, Func<ReadOnlySpan<byte>, bool> bloomMatches, Memory<BlockHeader?> headers, Memory<bool> found) =>
            inner.FindCanonicalHeadersIfBloomMatches(blockNumbers, bloomMatches, headers, found);
        public Hash256? FindBlockHash(ulong blockNumber) => inner.FindBlockHash(blockNumber);
        public bool IsMainChain(BlockHeader blockHeader) => inner.IsMainChain(blockHeader);
        public bool IsMainChain(Hash256 blockHash, bool throwOnMissingHash = true) => inner.IsMainChain(blockHash, throwOnMissingHash);
        public BlockHeader? FindBestSuggestedHeader() => inner.FindBestSuggestedHeader();
        public ulong GetLowestBlock() => inner.GetLowestBlock();
    }

    private sealed class BlockingTraceSource(IStoredTraceSource inner, ulong blockToWaitOn, ManualResetEventSlim entered) : IStoredTraceSource
    {
        public IEnumerable<(BlockHeader Header, IReadOnlyList<ParityLikeTxTrace> Traces)> Read(
            ulong low, ulong high, bool descending, IReadOnlyList<Address> addresses, CancellationToken cancellationToken)
        {
            if (low == blockToWaitOn && high == blockToWaitOn)
            {
                entered.Set();
                cancellationToken.WaitHandle.WaitOne(5_000);
                cancellationToken.ThrowIfCancellationRequested();
            }
            return inner.Read(low, high, descending, addresses, cancellationToken);
        }
    }

    [Test]
    public async Task Mip16IndexService_StopAsyncCancellingTraceRead_DoesNotCommitUntracedBlock()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 2; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(10).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
        MockTraceSource realTraces = new(chain);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-stoptrace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using ManualResetEventSlim entered = new(false);
            BlockingTraceSource blockingTraces = new(realTraces, head, entered);

            using (Mip16IndexService svc = new(dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, blockingTraces, startTimer: true))
            {
                Assert.That(entered.Wait(5_000), Is.True, "background sync should reach the trace read for head");
                await svc.StopAsync();
            }

            // Reopen with normal traces: head must NOT have been committed with tracedOk=false during shutdown.
            using Mip16IndexService reopened = new(dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, realTraces, startTimer: false);
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, head - 1)));
            reopened.SyncToHead();
            using (Assert.EnterMultipleScope())
            {
                Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
                Assert.That(reopened.Covers(firstTxBlk, head, needTraces: true), Is.True);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_LaggingHeadDefersBackfillUntilHeadReachesIndexedTip()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 6; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong fullHead = (ulong)chain.BlockTree.Head!.Number;
        ulong laggingHead = firstTxBlk + 1; // e.g. restored by LoadStartBlock below the preserved suffix
        ulong holeBlock = laggingHead + 1;  // missing receipt right above the lagging head
        ulong suffixStart = firstTxBlk + 4; // preserved suffix [suffixStart..fullHead]
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-laggingbackfill-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Seed an existing suffix index [suffixStart..fullHead].
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.Engine.SetStartBlockIfEmpty(suffixStart);
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((suffixStart, fullHead)));
            }

            // Reopen while Head is restored at laggingHead (< suffixStart), with 1..laggingHead readable
            // and a receipt hole at holeBlock (laggingHead + 1).
            ulong visibleHead = laggingHead;
            bool holePresent = true;
            IBlockFinder dynamicHeadFinder = Substitute.For<IBlockFinder>();
            dynamicHeadFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(visibleHead));
            dynamicHeadFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= visibleHead ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            dynamicHeadFinder.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindHeader(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicHeadFinder.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(ci => chain.BlockFinder.FindHeader(ci.ArgAt<Hash256>(0), ci.ArgAt<BlockTreeLookupOptions>(1), ci.ArgAt<ulong?>(2)));
            dynamicHeadFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= visibleHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);
            dynamicHeadFinder.FindBlock(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindBlock(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicHeadFinder.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead && chain.BlockFinder.HasBlock(ci.ArgAt<ulong>(0), ci.ArgAt<Hash256>(1)));

            IReceiptFinder holeReceipts = Substitute.For<IReceiptFinder>();
            holeReceipts.Get(Arg.Any<Block>()).Returns(ci =>
                holePresent && (ulong)ci.Arg<Block>().Number == holeBlock ? [] : fullReceipts.Get(ci.Arg<Block>()));

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(_ => new EthCapabilities(
                new ChainHead(visibleHead, chain.BlockFinder.FindHeader(visibleHead)!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL)));

            using Mip16IndexService reopened = new(
                dir, dynamicHeadFinder, chain.Bridge, holeReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            // While head lags behind fullHead, backfill must be deferred and [suffixStart..fullHead] preserved.
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, fullHead)));

            // Once head reaches fullHead, CanBackfillRange sees the receipt hole at holeBlock and still preserves the suffix.
            visibleHead = fullHead;
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, fullHead)));

            // When the hole is filled and head is at fullHead, backfill cleanly resets to [1..fullHead].
            holePresent = false;
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, fullHead)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_TailRecoveryKeepsPrefixUntilTailHasReadableNonEmptyBlock()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        // Add 4 nonempty blocks: [firstTxBlk .. firstTxBlk + 3]
        for (int b = 0; b < 4; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        // Add an empty block after the gap.
        await chain.AddBlock();
        ulong emptyHead = (ulong)chain.BlockTree.Head!.Number;
        // Add a receipted nonempty block after the empty block.
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong receiptedHead = (ulong)chain.BlockTree.Head!.Number;
        ulong prefixEnd = firstTxBlk + 1; // indexed prefix [1..prefixEnd]
        ulong gapStart = prefixEnd + 1;   // missing receipts for [gapStart .. emptyHead - 1]
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-emptytail-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            ulong visibleHead = emptyHead;
            IBlockFinder dynamicHeadFinder = Substitute.For<IBlockFinder>();
            dynamicHeadFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(visibleHead));
            dynamicHeadFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= visibleHead ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            dynamicHeadFinder.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindHeader(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicHeadFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= visibleHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);
            dynamicHeadFinder.FindBlock(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindBlock(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicHeadFinder.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead && chain.BlockFinder.HasBlock(ci.ArgAt<ulong>(0), ci.ArgAt<Hash256>(1)));

            IReceiptFinder gapReceipts = Substitute.For<IReceiptFinder>();
            gapReceipts.Get(Arg.Any<Block>()).Returns(ci =>
            {
                ulong bn = (ulong)ci.Arg<Block>().Number;
                return bn >= gapStart && bn < emptyHead ? [] : fullReceipts.Get(ci.Arg<Block>());
            });

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(_ => new EthCapabilities(
                new ChainHead(visibleHead, chain.BlockFinder.FindHeader(visibleHead)!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL)));

            using Mip16IndexService svc = new(
                dir, dynamicHeadFinder, chain.Bridge, gapReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            // Initial sync indexes [1..prefixEnd] and stops at gapStart.
            svc.SyncToHead();
            Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, prefixEnd)));

            // Even after multiple failed ticks, an empty tip at emptyHead with no readable nonempty block beyond
            // the gap must NOT discard [1..prefixEnd].
            svc.SyncToHead();
            svc.SyncToHead();
            svc.SyncToHead();
            Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, prefixEnd)));

            // Once head advances to receiptedHead (a readable nonempty block), StuckGapRetries ticks recover the tail [emptyHead..receiptedHead].
            visibleHead = receiptedHead;
            svc.SyncToHead();
            Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, prefixEnd)));

            svc.SyncToHead();
            Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((emptyHead, receiptedHead)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_LaggingHeadInsideLiveLogPreservesSuffixAndRollsBackOnHashMismatch()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 6; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong fullHead = (ulong)chain.BlockTree.Head!.Number;
        ulong suffixStart = firstTxBlk + 3; // live-log suffix [suffixStart..fullHead]
        ulong holeBlock = suffixStart + 1;  // missing receipt inside the preserved live-log suffix
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-livelag-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Seed an unsealed live-log suffix [suffixStart..fullHead].
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.Engine.SetStartBlockIfEmpty(suffixStart);
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((suffixStart, fullHead)));
            }

            // Reopen with Head at suffixStart (matching block inside live log) and receipt missing at suffixStart + 1.
            ulong visibleHead = suffixStart;
            bool corruptSuffixStartHash = false;
            IBlockFinder dynamicHeadFinder = Substitute.For<IBlockFinder>();
            dynamicHeadFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(visibleHead));
            dynamicHeadFinder.FindHeader(Arg.Any<ulong>()).Returns(ci =>
            {
                ulong bn = ci.Arg<ulong>();
                if (bn > visibleHead) return null;
                BlockHeader? hdr = chain.BlockFinder.FindHeader(bn);
                if (hdr is not null && corruptSuffixStartHash && bn == suffixStart)
                    return Build.A.BlockHeader.WithNumber(bn).WithHash(TestItem.KeccakA).TestObject;
                return hdr;
            });
            dynamicHeadFinder.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindHeader(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicHeadFinder.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(ci => chain.BlockFinder.FindHeader(ci.ArgAt<Hash256>(0), ci.ArgAt<BlockTreeLookupOptions>(1), ci.ArgAt<ulong?>(2)));
            dynamicHeadFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= visibleHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);
            dynamicHeadFinder.FindBlock(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindBlock(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicHeadFinder.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead && chain.BlockFinder.HasBlock(ci.ArgAt<ulong>(0), ci.ArgAt<Hash256>(1)));

            IReceiptFinder holeReceipts = Substitute.For<IReceiptFinder>();
            holeReceipts.Get(Arg.Any<Block>()).Returns(ci =>
                (ulong)ci.Arg<Block>().Number == holeBlock ? [] : fullReceipts.Get(ci.Arg<Block>()));

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(_ => new EthCapabilities(
                new ChainHead(visibleHead, chain.BlockFinder.FindHeader(visibleHead)!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL)));

            using Mip16IndexService reopened = new(
                dir, dynamicHeadFinder, chain.Bridge, holeReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps);

            // Matching lower head inside the live log must preserve [suffixStart..fullHead] without truncating or backfilling.
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, fullHead)));

            // Once head reaches fullHead, backfill sees the missing receipt at suffixStart + 1 and still preserves [suffixStart..fullHead].
            visibleHead = fullHead;
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, fullHead)));

            // A hash mismatch at suffixStart when head == suffixStart MUST still roll back.
            visibleHead = suffixStart;
            corruptSuffixStartHash = true;
            ulong nextAfterFork = reopened.Engine.Reconcile(suffixStart, n => dynamicHeadFinder.FindHeader(n)?.Hash?.Bytes.ToArray());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(nextAfterFork, Is.EqualTo(suffixStart));
                Assert.That(reopened.Engine.IndexedRange(), Is.Null);
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_SkippedPivotAndStateExpiryResetsRequireReadableNonEmptyBlock()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        // Add 4 nonempty blocks: [firstTxBlk .. firstTxBlk + 3]
        for (int b = 0; b < 4; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        // Empty block at pivot + 1 / stateFloor + 1.
        await chain.AddBlock();
        ulong emptyTip = (ulong)chain.BlockTree.Head!.Number;
        // Receipted nonempty block after the empty block.
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong receiptedTip = (ulong)chain.BlockTree.Head!.Number;
        ulong prefixEnd = firstTxBlk + 1;
        ulong pivot = emptyTip - 1;
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-nonemptyrst-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Case 1: Skipped ancient receipts through pivot, with emptyTip at pivot + 1.
            string skipDir = Path.Combine(dir, "skip");
            ulong visibleHead = prefixEnd;
            IBlockFinder dynamicFinder = Substitute.For<IBlockFinder>();
            dynamicFinder.Head.Returns(_ => chain.BlockFinder.FindBlock(visibleHead));
            dynamicFinder.FindHeader(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= visibleHead ? chain.BlockFinder.FindHeader(ci.Arg<ulong>()) : null);
            dynamicFinder.FindHeader(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindHeader(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicFinder.FindHeader(Arg.Any<Hash256>(), Arg.Any<BlockTreeLookupOptions>(), Arg.Any<ulong?>()).Returns(ci => chain.BlockFinder.FindHeader(ci.ArgAt<Hash256>(0), ci.ArgAt<BlockTreeLookupOptions>(1), ci.ArgAt<ulong?>(2)));
            dynamicFinder.FindBlock(Arg.Any<ulong>()).Returns(ci => ci.Arg<ulong>() <= visibleHead ? chain.BlockFinder.FindBlock(ci.Arg<ulong>()) : null);
            dynamicFinder.FindBlock(Arg.Any<ulong>(), Arg.Any<BlockTreeLookupOptions>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead ? chain.BlockFinder.FindBlock(ci.ArgAt<ulong>(0), ci.ArgAt<BlockTreeLookupOptions>(1)) : null);
            dynamicFinder.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci => ci.ArgAt<ulong>(0) <= visibleHead && chain.BlockFinder.HasBlock(ci.ArgAt<ulong>(0), ci.ArgAt<Hash256>(1)));

            using (Mip16IndexService seed = new(skipDir, dynamicFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, prefixEnd)));
            }

            IReceiptFinder skippedReceipts = Substitute.For<IReceiptFinder>();
            skippedReceipts.Get(Arg.Any<Block>()).Returns(ci =>
                (ulong)ci.Arg<Block>().Number <= pivot && ci.Arg<Block>().Transactions.Length != 0 ? [] : fullReceipts.Get(ci.Arg<Block>()));

            IEthCapabilitiesProvider skipCaps = Substitute.For<IEthCapabilitiesProvider>();
            skipCaps.GetCapabilities().Returns(_ => new EthCapabilities(
                new ChainHead(visibleHead, chain.BlockFinder.FindHeader(visibleHead)!.Hash!),
                new ResourceAvailability(false, visibleHead),
                new ResourceAvailability(true),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, visibleHead)));
            ISyncProgressResolver finishedSync = Substitute.For<ISyncProgressResolver>();
            finishedSync.IsFastBlocksBodiesFinished().Returns(true);
            finishedSync.IsFastBlocksReceiptsFinished().Returns(true);
            finishedSync.SyncPivot.Returns((pivot, chain.BlockFinder.FindHeader(pivot)?.Hash));
            SyncConfig skipSyncCfg = new() { FastSync = true, PivotNumber = pivot, DownloadBodiesInFastSync = true, DownloadReceiptsInFastSync = false };

            visibleHead = emptyTip;
            using (Mip16IndexService svc = new(
                skipDir, dynamicFinder, chain.Bridge, skippedReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: skipCaps, syncProgressResolver: finishedSync, syncConfig: skipSyncCfg))
            {
                // Empty head at pivot + 1 must NOT discard [1..prefixEnd].
                svc.SyncToHead();
                Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, prefixEnd)));

                // Once receiptedTip arrives, recovery resets to [emptyTip..receiptedTip].
                visibleHead = receiptedTip;
                svc.SyncToHead();
                Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((emptyTip, receiptedTip)));
            }

            // Case 2: DeriveFromState state expiry where receipts are missing through stateFloor (= pivot)
            // and emptyTip (= stateFloor + 1) is the empty head.
            string regenDir = Path.Combine(dir, "regen");
            visibleHead = prefixEnd;
            using (Mip16IndexService seed = new(regenDir, dynamicFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, prefixEnd)));
            }

            ulong stateFloor = pivot;
            IReceiptStorage partialStorage = Substitute.For<IReceiptStorage>();
            partialStorage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci =>
            {
                ulong bn = ci.ArgAt<ulong>(0);
                return (bn <= prefixEnd || bn > stateFloor) && chain.ReceiptStorage.HasBlock(bn, ci.ArgAt<Hash256>(1));
            });
            partialStorage.HasDurableBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci =>
            {
                ulong bn = ci.ArgAt<ulong>(0);
                return (bn <= prefixEnd || bn > stateFloor) && chain.ReceiptStorage.HasDurableBlock(bn, ci.ArgAt<Hash256>(1));
            });
            partialStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci =>
            {
                Block blk = ci.Arg<Block>();
                ulong bn = (ulong)blk.Number;
                return bn <= prefixEnd || bn > stateFloor ? chain.ReceiptStorage.Get(blk) : [];
            });
            Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv> failingEnv =
                Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>>();
            failingEnv.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>?>())
                .Returns(false);
            Nethermind.Consensus.Receipts.ReceiptsRegenerator regenerator = new(
                failingEnv,
                chain.SpecProvider,
                new ReceiptsRootCalculator(),
                chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
                Nethermind.Consensus.NoPoS.Instance,
                LimboLogs.Instance);
            Nethermind.Consensus.Receipts.RegeneratingReceiptFinder regenFinder = new(partialStorage, dynamicFinder, regenerator);

            Nethermind.Facade.IBlockchainBridge stateBridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
            stateBridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(ci => chain.Bridge.RecoverTxSender(ci.ArgAt<Transaction>(0), ci.ArgAt<bool>(1)));
            stateBridge.HasFullStateForBlock(Arg.Any<BlockHeader?>()).Returns(ci => ci.Arg<BlockHeader?>() is { } hdr && (ulong)hdr.Number >= stateFloor);

            IEthCapabilitiesProvider regenCaps = Substitute.For<IEthCapabilitiesProvider>();
            regenCaps.GetCapabilities().Returns(_ => new EthCapabilities(
                new ChainHead(visibleHead, chain.BlockFinder.FindHeader(visibleHead)!.Hash!),
                new ResourceAvailability(false, stateFloor),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, stateFloor)));

            visibleHead = emptyTip;
            using Mip16IndexService regenSvc = new(
                regenDir, dynamicFinder, stateBridge, regenFinder, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: regenCaps, receiptStorage: partialStorage);

            // Empty head at stateFloor + 1 must NOT discard [1..prefixEnd].
            regenSvc.SyncToHead();
            Assert.That(regenSvc.Engine.IndexedRange(), Is.EqualTo((1UL, prefixEnd)));

            // Once receiptedTip arrives with regenerable parent state, recovery resets to [emptyTip..receiptedTip].
            visibleHead = receiptedTip;
            regenSvc.SyncToHead();
            Assert.That(regenSvc.Engine.IndexedRange(), Is.EqualTo((emptyTip, receiptedTip)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_FramePlannerUsesTransferAndSelectorKeysAndSkipsFalsePositiveBlocks()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        Address recipient = TestItem.AddressC;
        byte[] selOther = Bytes.FromHexString("0x11111111");
        byte[] selTarget = Bytes.FromHexString("0xa9059cbb");

        ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
        // Block A: zero-value call to recipient with selOther.
        Transaction zeroValTx = Build.A.Transaction.WithTo(recipient).WithValue(0).WithData(selOther).WithNonce(nonce++).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(zeroValTx);
        ulong zeroValBlock = (ulong)chain.BlockTree.Head!.Number;

        // Block B: non-zero-value transfer to recipient with selTarget.
        Transaction transferTx = Build.A.Transaction.WithTo(recipient).WithValue(5).WithData(selTarget).WithNonce(nonce++).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(transferTx);
        ulong transferBlock = (ulong)chain.BlockTree.Head!.Number;

        // Block C: contract creation (tx.To == null) with derived contract address.
        ulong createNonce = nonce++;
        Address createdAddr = ContractAddress.From(TestItem.AddressA, createNonce);
        Transaction createTx = Build.A.Transaction.WithCode([0x00]).WithNonce(createNonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
        await chain.AddBlock(createTx);
        ulong head = (ulong)chain.BlockTree.Head!.Number;

        IReceiptFinder receipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);
        MockTraceSource traces = new(chain);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-frameplan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using Mip16IndexService svc = new(dir, chain.BlockFinder, chain.Bridge, receipts, chain.SpecProvider, traces, startTimer: false);
            svc.SyncToHead();
            Assert.That(svc.Engine.IndexedRange(), Is.EqualTo((1UL, head)));

            HashSet<ulong> readBlocks = [];
            IStoredTraceSource trackingTraces = new CallbackTraceSource(traces, bn => readBlocks.Add(bn));
            IQueryRpcModule module = new QueryRpcModule(
                chain.BlockFinder,
                chain.Bridge,
                receipts,
                chain.Container.Resolve<ILogFinder>(),
                chain.Container.Resolve<FilterStore>(),
                new BlockForRpcFactory(chain.BlockFinder, NullBlockTimestampMsProvider.Instance),
                chain.SpecProvider,
                chain.RpcConfig,
                chain.Container.Resolve<ILogIndexStorage>(),
                trackingTraces,
                mip16Index: svc);

            // 1. to-filtered eth_queryTransfers must use TagEthIn and skip zeroValBlock without calling ReadFrames on it.
            readBlocks.Clear();
            using JsonDocument xferResp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTransfers", new
            {
                fromBlock = $"0x{zeroValBlock:x}",
                toBlock = $"0x{head:x}",
                filter = new { to = recipient.ToString(true, false) },
            }));
            JsonElement xferArr = xferResp.RootElement.GetProperty("result").GetProperty("data").GetProperty("transfers");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(xferArr.GetArrayLength(), Is.EqualTo(1));
                Assert.That(xferArr[0].GetProperty("blockNumber").GetString(), Is.EqualTo($"0x{transferBlock:x}"));
                Assert.That(readBlocks, Does.Contain(transferBlock));
                Assert.That(readBlocks, Does.Not.Contain(zeroValBlock), "zero-value call block must be pruned by TagEthIn");
            }

            // 2. to + selector eth_queryTraces must use TagTraceToSel and skip zeroValBlock (different selector).
            readBlocks.Clear();
            using JsonDocument traceResp = JsonDocument.Parse(await RpcTest.TestSerializedRequest(module, "eth_queryTraces", new
            {
                fromBlock = $"0x{zeroValBlock:x}",
                toBlock = $"0x{head:x}",
                filter = new { to = recipient.ToString(true, false), selector = "0xa9059cbb" },
            }));
            JsonElement traceArr = traceResp.RootElement.GetProperty("result").GetProperty("data").GetProperty("traces");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(traceArr.GetArrayLength(), Is.EqualTo(1));
                Assert.That(traceArr[0].GetProperty("blockNumber").GetString(), Is.EqualTo($"0x{transferBlock:x}"));
                Assert.That(readBlocks, Does.Contain(transferBlock));
                Assert.That(readBlocks, Does.Not.Contain(zeroValBlock), "non-matching selector block must be pruned by TagTraceToSel");
            }

            // 3. Contract creation must NOT post derived address under TagTxTo.
            bool txPlanOk = svc.Engine.TryQueryCandidatesBatchPlan(
                (fl, tr) => Mip16Index.BuildTxClauses(fl, tr, null, [createdAddr.Bytes.ToArray()], null),
                1, head, desc: false, needTraces: false, maxBlocks: 64,
                n => chain.BlockFinder.FindHeader(n)?.Hash?.Bytes.ToArray(),
                out List<Mip16Index.BlockTx> txCands, out _, out _);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(txPlanOk, Is.True);
                Assert.That(txCands, Is.Empty, "contract creation with null tx.To must not emit a TagTxTo posting");
            }

            // 4. CDN snapshot segments (HistFlagUntypedTopics | HistFlagNoTx) must retain TagTraceFrom/TagTraceTo clauses.
            byte[] toBytes = recipient.Bytes.ToArray();
            List<ulong[]>? cdnXferClauses = Mip16Index.BuildFrameClauses(Mip16Index.HistFlagUntypedTopics | Mip16Index.HistFlagNoTx, transfersOnly: true, null, [toBytes], null);
            List<ulong[]>? cdnSelClauses = Mip16Index.BuildFrameClauses(Mip16Index.HistFlagUntypedTopics | Mip16Index.HistFlagNoTx, transfersOnly: false, null, [toBytes], [selTarget]);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(cdnXferClauses, Is.Not.Null);
                Assert.That(cdnXferClauses![0][0], Is.EqualTo(Mip16Index.HashTagAddr(Mip16Index.TagTraceTo, toBytes)));
                Assert.That(cdnSelClauses, Is.Not.Null);
                Assert.That(cdnSelClauses![0][0], Is.EqualTo(Mip16Index.HashTagAddr(Mip16Index.TagTraceTo, toBytes)));
            }
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_DeriveFromStateBackfillRejectsCacheOnlyLruHoleAtSuffixStart()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        ulong firstTxBlk = (ulong)chain.BlockTree.Head!.Number + 1;
        for (int b = 0; b < 5; b++)
        {
            ulong nonce = chain.ReadOnlyState.GetNonce(TestItem.AddressA);
            Transaction tx = Build.A.Transaction.WithTo(TestItem.AddressC).WithValue(1).WithNonce(nonce).WithGasLimit(100_000).WithGasPrice(20.GWei).SignedAndResolved(TestItem.PrivateKeyA).TestObject;
            await chain.AddBlock(tx);
        }
        ulong head = (ulong)chain.BlockTree.Head!.Number;
        ulong suffixStart = firstTxBlk + 2;
        IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

        string dir = Path.Combine(Path.GetTempPath(), "mip16-cs-lruhole-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Seed existing suffix [suffixStart..head].
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.Engine.SetStartBlockIfEmpty(suffixStart);
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));
            }

            // Under DeriveFromState, 1..(suffixStart - 1) are durable on disk, while suffixStart's receipts exist ONLY
            // in the LRU cache (HasBlock == true, HasDurableBlock == false) after its parent state expired.
            bool suffixStartDurable = false;
            IReceiptStorage lruStorage = Substitute.For<IReceiptStorage>();
            lruStorage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci =>
                chain.ReceiptStorage.HasBlock(ci.ArgAt<ulong>(0), ci.ArgAt<Hash256>(1)));
            lruStorage.HasDurableBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci =>
            {
                ulong bn = ci.ArgAt<ulong>(0);
                return (bn != suffixStart || suffixStartDurable) && chain.ReceiptStorage.HasDurableBlock(bn, ci.ArgAt<Hash256>(1));
            });
            lruStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci =>
                chain.ReceiptStorage.Get(ci.Arg<Block>()));

            Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv> failingEnv =
                Substitute.For<Nethermind.State.OverridableEnv.IShareableOverridableEnvSource<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>>();
            failingEnv.TryBuildAndOverrideAtTarget(Arg.Any<BlockHeader>(), Arg.Any<Dictionary<Address, AccountOverride>?>(), out Arg.Any<Nethermind.State.OverridableEnv.Scope<Nethermind.Consensus.Receipts.ReceiptsRegenerationEnv>?>())
                .Returns(false);
            Nethermind.Consensus.Receipts.ReceiptsRegenerator regenerator = new(
                failingEnv,
                chain.SpecProvider,
                new ReceiptsRootCalculator(),
                chain.Container.Resolve<Nethermind.Crypto.IEthereumEcdsa>(),
                Nethermind.Consensus.NoPoS.Instance,
                LimboLogs.Instance);
            Nethermind.Consensus.Receipts.RegeneratingReceiptFinder regenFinder = new(lruStorage, chain.BlockFinder, regenerator);

            Nethermind.Facade.IBlockchainBridge stateBridge = Substitute.For<Nethermind.Facade.IBlockchainBridge>();
            stateBridge.RecoverTxSender(Arg.Any<Transaction>(), Arg.Any<bool>()).Returns(ci => chain.Bridge.RecoverTxSender(ci.ArgAt<Transaction>(0), ci.ArgAt<bool>(1)));
            // Parent state expired for suffixStart (parent == suffixStart - 1), retained only for suffixStart + 1..head.
            stateBridge.HasFullStateForBlock(Arg.Any<BlockHeader?>()).Returns(ci => ci.Arg<BlockHeader?>() is { } hdr && (ulong)hdr.Number >= suffixStart);

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, suffixStart),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, suffixStart)));

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, stateBridge, regenFinder, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps, receiptStorage: lruStorage);

            // Cache-only LRU hit at suffixStart with expired parent state must NOT let backfill discard [suffixStart..head].
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((suffixStart, head)));

            // Once suffixStart has durable receipts on disk, backfill cleanly resets and indexes [1..head].
            suffixStartDurable = true;
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Test]
    public async Task Mip16IndexService_UsesCapsLogsNotTxLookupLimitedCapsReceiptsForRetentionAndBackfill()
    {
        using TestRpcBlockchain chain = await TestRpcBlockchain.ForTest(SealEngineType.NethDev).Build();
        for (int i = 0; i < 3; i++)
        {
            Transaction tx = Build.A.Transaction
                .WithTo(TestItem.AddressC)
                .WithValue(1)
                .WithNonce((ulong)i)
                .WithGasLimit(21_000)
                .WithGasPrice(1)
                .SignedAndResolved(TestItem.PrivateKeyA)
                .TestObject;
            await chain.AddBlock(tx);
        }
        ulong initialHead = chain.BlockTree.Head!.Number;
        string dir = Path.Combine(Path.GetTempPath(), $"mip16-caps-logs-{Guid.NewGuid():N}");
        try
        {
            IReceiptFinder fullReceipts = chain.Container.ResolveKeyed<IReceiptFinder>(IReceiptFinder.RegenerableKey);

            // Seed [1..initialHead] on disk before mining the remaining blocks.
            using (Mip16IndexService seed = new(dir, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seed.SyncToHead();
                Assert.That(seed.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)));
            }

            for (int i = 3; i < 8; i++)
            {
                Transaction tx = Build.A.Transaction
                    .WithTo(TestItem.AddressC)
                    .WithValue(1)
                    .WithNonce((ulong)i)
                    .WithGasLimit(21_000)
                    .WithGasPrice(1)
                    .SignedAndResolved(TestItem.PrivateKeyA)
                    .TestObject;
                await chain.AddBlock(tx);
            }
            ulong head = chain.BlockTree.Head!.Number;
            Assert.That(head, Is.GreaterThanOrEqualTo(initialHead + 5));

            // Simulate finite TxLookupLimit: caps.Receipts floor is near head while caps.Logs (block receipts) covers 1..head.
            bool transientMiss = true;
            IReceiptStorage flakyStorage = Substitute.For<IReceiptStorage>();
            flakyStorage.HasBlock(Arg.Any<ulong>(), Arg.Any<Hash256>()).Returns(ci =>
                (!transientMiss || ci.ArgAt<ulong>(0) != initialHead + 1) &&
                chain.ReceiptStorage.HasBlock(ci.ArgAt<ulong>(0), ci.ArgAt<Hash256>(1)));
            flakyStorage.Get(Arg.Any<Block>(), Arg.Any<bool>(), Arg.Any<bool>()).Returns(ci =>
                transientMiss && (ulong)ci.Arg<Block>().Number == initialHead + 1 ? [] : fullReceipts.Get(ci.Arg<Block>()));

            IEthCapabilitiesProvider caps = Substitute.For<IEthCapabilitiesProvider>();
            caps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(false, head - 1),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL))
            { Logs = new ResourceAvailability(false, 1UL) });

            using Mip16IndexService reopened = new(
                dir, chain.BlockFinder, chain.Bridge, flakyStorage, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: caps, receiptStorage: flakyStorage);

            // Case 1: Transient miss at initialHead + 1 with finite TxLookupLimit must NOT reset index to head - 1.
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, initialHead)));

            // Once the transient receipt returns, indexing continues cleanly to [1..head].
            transientMiss = false;
            reopened.SyncToHead();
            Assert.That(reopened.Engine.IndexedRange(), Is.EqualTo((1UL, head)));

            // Case 2: Backfill from a suffix [head - 1..head] must succeed using caps.Logs even when caps.Receipts is disabled (TxLookupLimit=MaxValue).
            string dirBackfill = Path.Combine(dir, "backfill");
            using (Mip16IndexService seedSuffix = new(dirBackfill, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null, startTimer: false))
            {
                seedSuffix.Engine.SetStartBlockIfEmpty(head - 1);
                seedSuffix.SyncToHead();
                Assert.That(seedSuffix.Engine.IndexedRange(), Is.EqualTo((head - 1, head)));
            }

            IEthCapabilitiesProvider disabledTxIndexCaps = Substitute.For<IEthCapabilitiesProvider>();
            disabledTxIndexCaps.GetCapabilities().Returns(new EthCapabilities(
                new ChainHead(head, chain.BlockTree.Head!.Hash!),
                new ResourceAvailability(false, 0UL),
                new ResourceAvailability(true),
                new ResourceAvailability(false, 1UL),
                new ResourceAvailability(false, 0UL))
            { Logs = new ResourceAvailability(false, 1UL) });

            using Mip16IndexService backfillSvc = new(
                dirBackfill, chain.BlockFinder, chain.Bridge, fullReceipts, chain.SpecProvider, null,
                startTimer: false, capabilitiesProvider: disabledTxIndexCaps, receiptStorage: chain.ReceiptStorage);
            backfillSvc.SyncToHead();
            Assert.That(backfillSvc.Engine.IndexedRange(), Is.EqualTo((1UL, head)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }
}
