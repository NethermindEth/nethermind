// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using Nethermind.Core;
using Nethermind.Core.Buffers;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Threading;
using Nethermind.Db;
using Nethermind.Logging;
using Nethermind.Trie;
using Nethermind.Trie.NodeBuffer;
using Nethermind.Trie.Pruning;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Store.Test;

public class PatriciaTreeBulkSetterTests
{
    public enum ParallelTrieOperation { BulkSet, UpdateRootHash, ResolveKey }

    [Test]
    public void Parallel_trie_operations_share_and_restore_worker_budget([Values] ParallelTrieOperation operation, [Range(0, 2)] int concurrency)
    {
        if (Core.Cpu.RuntimeInformation.IsSingleProcessor) Assert.Ignore("Requires parallel trie work.");

        using MemDb db = new();
        RawScopedTrieStore backing = new(db);
        PatriciaTree initial = new(backing, LimboLogs.Instance);
        List<(Hash256 key, byte[]? value)> items = GenRandomOfLength(4096);
        foreach ((Hash256 key, byte[]? value) in items) initial.Set(key.Bytes, value!);
        initial.Commit();

        ConcurrentBag<int> observedBudgets = [];
        bool observing = false;
        void RecordBudget()
        {
            if (!observing) return;
            int budget = ParallelUnbalancedWork.WorkerScheduler.Current?.Concurrency ?? 0;
            if (operation != ParallelTrieOperation.UpdateRootHash || budget != 0) observedBudgets.Add(budget);
        }

        IScopedTrieStore store = Substitute.For<IScopedTrieStore>();
        store.FindCachedOrUnknown(Arg.Any<TreePath>(), Arg.Any<Hash256>())
            .Returns(call => new TrieNode(NodeType.Unknown, call.Arg<Hash256>()));
        store.LoadRlp(Arg.Any<TreePath>(), Arg.Any<Hash256>(), Arg.Any<ReadFlags>()).Returns(call =>
        {
            if (operation == ParallelTrieOperation.BulkSet) RecordBudget();
            return backing.LoadRlp(call.Arg<TreePath>(), call.Arg<Hash256>(), call.Arg<ReadFlags>());
        });
        ICappedArrayPool pool = Substitute.For<ICappedArrayPool>();
        pool.Rent(Arg.Any<int>()).Returns(call =>
        {
            if (operation != ParallelTrieOperation.BulkSet) RecordBudget();
            return new CappedArray<byte>(new byte[call.Arg<int>()]);
        });
        PatriciaTree tree = new(store, initial.RootHash, true, LimboLogs.Instance, pool);
        using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(items.Count);
        foreach ((Hash256 key, _) in items)
        {
            entries.Add(new PatriciaTree.BulkSetEntry(key, [42]));
            if (operation != ParallelTrieOperation.BulkSet) tree.Set(key.Bytes, [42]);
        }

        using ParallelUnbalancedWork.WorkerScope? outer = concurrency == 0 ? null : ParallelUnbalancedWork.BeginWorkerScope(concurrency);
        observing = true;
        if (operation == ParallelTrieOperation.BulkSet) tree.BulkSet(entries);
        else if (operation == ParallelTrieOperation.UpdateRootHash) tree.UpdateRootHash(canBeParallel: true);
        else
        {
            TreePath path = TreePath.Empty;
            tree.RootRef!.ResolveKey(store, ref path, bufferPool: pool, canBeParallel: true);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observedBudgets, Is.Not.Empty);
            Assert.That(observedBudgets, Is.All.EqualTo(concurrency == 0 ? Core.Cpu.RuntimeInformation.ProcessorCount : concurrency));
            Assert.That(ParallelUnbalancedWork.WorkerScope.Current, Is.SameAs(outer));
        }
    }

    [Test]
    public void Serial_root_hashing_preserves_the_callers_worker_scope([Values] bool canBeParallel, [Values] bool inheritedScope)
    {
        using MemDb db = new();
        ConcurrentBag<ParallelUnbalancedWork.WorkerScope> observedScopes = [];
        ICappedArrayPool pool = Substitute.For<ICappedArrayPool>();
        pool.Rent(Arg.Any<int>()).Returns(call =>
        {
            observedScopes.Add(ParallelUnbalancedWork.WorkerScope.Current!);
            return new CappedArray<byte>(new byte[call.Arg<int>()]);
        });
        PatriciaTree tree = new(new RawScopedTrieStore(db), Keccak.EmptyTreeHash, true, LimboLogs.Instance, pool);
        tree.Set(Keccak.EmptyTreeHash.Bytes, [42]);
        using ParallelUnbalancedWork.WorkerScope? outer = inheritedScope ? ParallelUnbalancedWork.BeginWorkerScope(2) : null;

        tree.UpdateRootHash(canBeParallel);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(observedScopes, Is.Not.Empty);
            Assert.That(observedScopes, Is.All.SameAs(outer));
            Assert.That(ParallelUnbalancedWork.WorkerScope.Current, Is.SameAs(outer));
        }
    }

    /// <summary>The depth from which <see cref="FailingTrieStore"/> has no nodes: each job's first write walks one level
    /// below its depth-2 node and throws there, one frame deep.</summary>
    private const int MissingDepth = 3;

    [Test]
    public void Write_after_a_failed_parallel_bulk_set_on_the_same_thread_is_applied([Values(INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.HalfPath)] INodeStorage.KeyScheme scheme)
    {
        if (Core.Cpu.RuntimeInformation.IsSingleProcessor) Assert.Ignore("Requires parallel trie work.");

        using MemDb db = new();
        (Hash256 root, List<(Hash256 key, byte[]? value)> updates) = OnNewThread(() => CreatePrefixedTree(db, scheme));
        (Hash256 key, byte[]? value) write = updates[0];
        Hash256 expected = OnNewThread(() => SetOneByOne(CreateTree(db, scheme, root), [write]));

        (Exception failure, Hash256 actual) = OnNewThread(() =>
        {
            Exception failed;
            // A budget of one runs every job on this thread, so the job that throws hands its stack back here.
            using (ParallelUnbalancedWork.BeginWorkerScope(1))
            {
                failed = TryBulkSet(CreateTree(db, scheme, root, missingDepth: MissingDepth), updates)!;
            }

            return (failed, SetOneByOne(CreateTree(db, scheme, root), [write]));
        });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failure, Is.InstanceOf<MissingTrieNodeException>());
            Assert.That(actual, Is.EqualTo(expected));
        }
    }

    [Test]
    public void Parallel_bulk_set_on_a_worker_that_ran_a_failed_job_computes_the_right_root([Values(INodeStorage.KeyScheme.Hash, INodeStorage.KeyScheme.HalfPath)] INodeStorage.KeyScheme scheme,
        [Values] bool rootMissingNibble7)
    {
        if (Core.Cpu.RuntimeInformation.IsSingleProcessor) Assert.Ignore("Requires parallel trie work.");

        using MemDb db = new();
        (Hash256 root, List<(Hash256 key, byte[]? value)> updates) = OnNewThread(() => CreatePrefixedTree(db, scheme, rootMissingNibble7 ? 7 : -1));
        Hash256 expected = OnNewThread(() => SetOneByOne(CreateTree(db, scheme, root), updates));

        using Rendezvous failingJobs = new();
        using Rendezvous laterJobs = new();
        using BlockingCollection<IThreadPoolWorkItem> runners = new();
        // The scope's only runner besides the caller: both bulk sets spread their jobs over these two threads.
        Thread worker = new(() =>
        {
            foreach (IThreadPoolWorkItem runner in runners.GetConsumingEnumerable()) runner.Execute();
        })
        {
            IsBackground = true
        };
        worker.Start();

        (Exception failure, Exception? laterFailure, Hash256 actual) result;
        try
        {
            result = OnNewThread(() =>
            {
                using (new ParallelUnbalancedWork.WorkerScope(2, runners.Add))
                {
                    // Each thread's job reaches a missing node before either throws, so both threads end up with a failed job.
                    PatriciaTree failing = CreateTree(db, scheme, root, missingDepth: MissingDepth,
                        onLoad: path => { if (path.Length >= MissingDepth) failingJobs.Arrive(); });
                    Exception failed = TryBulkSet(failing, updates)!;

                    // An unrelated tree on the same threads; each of them takes a job before either goes on.
                    PatriciaTree later = CreateTree(db, scheme, root, onLoad: path => { if (path.Length >= 1) laterJobs.Arrive(); });
                    Exception? laterFailed = TryBulkSet(later, updates);
                    if (laterFailed is null) later.UpdateRootHash();
                    return (failed, laterFailed, later.RootHash);
                }
            });
        }
        finally
        {
            // Lets the runner thread finish before runners is disposed, also when the body throws.
            runners.CompleteAdding();
            worker.Join();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.failure, Is.InstanceOf<MissingTrieNodeException>());
            Assert.That(failingJobs.Met, Is.EqualTo(2), "Both threads ran a job that hit the missing node.");
            Assert.That(laterJobs.Met, Is.EqualTo(2), "Both threads ran a job of the later bulk set.");
            Assert.That(result.laterFailure, Is.Null);
            Assert.That(result.actual, Is.EqualTo(expected));
        }
    }

    /// <summary>
    /// A committed tree with 16 keys under each two-nibble prefix whose first nibble is not <paramref name="missingFirstNibble"/>,
    /// and an update of one key under each prefix whose second nibble is below 9: at least 128 entries over at least two first
    /// nibbles, so a bulk set of them runs in parallel, and one entry per depth-2 node, so each job writes it with a single walk
    /// from that node.
    /// </summary>
    private static (Hash256 root, List<(Hash256 key, byte[]? value)> updates) CreatePrefixedTree(MemDb db, INodeStorage.KeyScheme scheme, int missingFirstNibble = -1)
    {
        Random rng = new(1);
        PatriciaTree tree = CreateTree(db, scheme, Keccak.EmptyTreeHash);
        List<(Hash256 key, byte[]? value)> updates = [];
        for (int prefix = 0; prefix < 256; prefix++)
        {
            if (prefix >> 4 == missingFirstNibble) continue;
            for (int i = 0; i < 16; i++)
            {
                byte[] key = new byte[32];
                rng.NextBytes(key);
                key[0] = (byte)prefix;
                tree.Set(key, MakeRandomValue(rng, canBeNull: false)!);
                if (i == 0 && (prefix & 0xf) < 9) updates.Add((new Hash256(key), MakeRandomValue(rng, canBeNull: false)));
            }
        }

        tree.Commit();
        return (tree.RootHash, updates);
    }

    private static PatriciaTree CreateTree(MemDb db, INodeStorage.KeyScheme scheme, Hash256 root, int missingDepth = int.MaxValue, Action<TreePath>? onLoad = null) =>
        new(new FailingTrieStore(new RawScopedTrieStore(new NodeStorage(db, scheme)), missingDepth, onLoad!), root, true, LimboLogs.Instance);

    private static Hash256 SetOneByOne(PatriciaTree tree, List<(Hash256 key, byte[]? value)> items)
    {
        foreach ((Hash256 key, byte[]? value) in items) tree.Set(key.Bytes, value!);
        tree.UpdateRootHash();
        return tree.RootHash;
    }

    private static Exception? TryBulkSet(PatriciaTree tree, List<(Hash256 key, byte[]? value)> items)
    {
        using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(items.Count);
        foreach ((Hash256 key, byte[]? value) in items) entries.Add(new PatriciaTree.BulkSetEntry(key, value));
        try
        {
            tree.BulkSet(entries);
            return null;
        }
        catch (Exception e)
        {
            return e;
        }
    }

    /// <summary>Runs <paramref name="func"/> on a thread of its own, which no earlier trie write has used.</summary>
    private static T OnNewThread<T>(Func<T> func)
    {
        T? result = default;
        ExceptionDispatchInfo? failure = null;
        Thread thread = new(() =>
        {
            try
            {
                result = func();
            }
            catch (Exception e)
            {
                failure = ExceptionDispatchInfo.Capture(e);
            }
        });
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result!;
    }

    public static IEnumerable<TestCaseData> NewBranchesGen()
    {
        Random rng = new(0);

        yield return new TestCaseData(GenRandomOfLength(1)).SetName("1");
        yield return new TestCaseData(GenRandomOfLength(1)).SetName("2");

        for (int i = 0; i < 10; i++)
        {
            yield return new TestCaseData(GenRandomOfLength(10, seed: i)).SetName($"10 {i}");
        }
        yield return new TestCaseData(GenRandomOfLength(100)).SetName("100");
        yield return new TestCaseData(GenRandomOfLength(1000)).SetName("1000");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("0000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("1000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("2000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("3000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("4000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("5000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("6000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("7000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("8000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("9000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("b000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("c000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("d000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("e000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("f000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
        }).SetName("top level branch");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("a000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a100000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a200000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a300000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a400000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a500000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a600000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a700000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a800000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a900000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("aa00000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("ab00000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("ac00000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("ad00000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("ae00000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("af00000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
        }).SetName("second level branch");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("a000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("a100000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("f000000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("f100000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("f200000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
        }).SetName("multi last hex");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("aaaa000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("bbbbdddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("bbbbeeee00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("cccccccc00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            (new Hash256("cccc000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
        }).SetName("deep value");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("3333333333333333333333333333333333333333333333333333333333333333"), MakeRandomValue(rng)),
            (new Hash256("3333333332222222222222222222222222222222222222222222222222222222"), MakeRandomValue(rng)),
        }).SetName("matching long extension");
    }

    public static IEnumerable<TestCaseData> PreExistingDataGen()
    {
        Random rng = new(0);

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()).SetName("baseline");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("3333333333333333333333333333333333333333333333333333333333333333"), MakeRandomValue(rng)),
        }).SetName("one long leaf");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("3333333333333333333333333333333333333333333333333333333333333333"), MakeRandomValue(rng)),
            (new Hash256("3322222222222222222222222222222222222222222222222222222222222222"), MakeRandomValue(rng)),
        }).SetName("one extension");

        yield return new TestCaseData(new List<(Hash256 key, byte[]? value)>()
        {
            (new Hash256("3333333332222222222222222222222222222222222222222222222222222222"), MakeRandomValue(rng)),
            (new Hash256("3333333333333333333333333333333333333333333333333333333333333333"), MakeRandomValue(rng)),
            (new Hash256("3333333344444444444444444444444444444444444444444444444444444444"), MakeRandomValue(rng)),
        }).SetName("long extension with branch child");

        yield return new TestCaseData(GenRandomOfLength(1000)).SetName("random 1000");
    }

    public static IEnumerable<TestCaseData> BulkSetTestGen()
    {
        Random rng = new(0);

        foreach (TestCaseData existingData in PreExistingDataGen())
        {
            foreach (TestCaseData testCaseData in NewBranchesGen())
            {
                yield return new TestCaseData(existingData.Arguments[0], testCaseData.Arguments[0]).SetName(existingData.TestName + " and " + testCaseData.TestName);
            }

            List<(Hash256 key, byte[]? value)> originalSet = (List<(Hash256 key, byte[]? value)>)existingData.Arguments[0]!;
            List<(Hash256 key, byte[]? value)> removal = originalSet.Select((kv) => (kv.key, (byte[]?)null)).ToList();
            yield return new TestCaseData(existingData.Arguments[0], removal).SetName(existingData.TestName + " and remove self completely ");
        }

        yield return new TestCaseData(
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaa000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
            },
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), null),
            }
        ).SetName("simple delete");

        yield return new TestCaseData(
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaa000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("bbbbdddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("bbbbeeee00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("cccccccc00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("cccc000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng))
            },
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("bbbbeeee00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("cccc000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng))
            }
        ).SetName("replace");

        yield return new TestCaseData(
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaa000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("bbbbdddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("bbbbeeee00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("cccccccc00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("cccc000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng))
            },
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("bbbbeeee00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng)),
                (new Hash256("cccc000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng))
            }
        ).SetName("replace");

        List<(Hash256 key, byte[]? value)> reappliedEntry =
            [
                (new Hash256("abaa000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng, canBeNull: false)),
                (new Hash256("aaaadddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng, canBeNull: false)),
                (new Hash256("bbbbdddd00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng, canBeNull: false)),
                (new Hash256("bbbbeeee00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng, canBeNull: false)),
                (new Hash256("cccccccc00000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng, canBeNull: false)),
                (new Hash256("cccc000000000000000000000000000000000000000000000000000000000000"), MakeRandomValue(rng, canBeNull: false))
            ];
        yield return new TestCaseData(reappliedEntry, reappliedEntry).SetName("reapply specific");

        yield return new TestCaseData(GenRandomOfLength(100), GenRandomOfLength(100)).SetName("reapply 100");
        for (int i = 0; i < 10; i++)
        {
            yield return new TestCaseData(GenRandomOfLength(1000, i), GenRandomOfLength(1000, i * 2)).SetName($"random {i}");
        }

        List<(Hash256 key, byte[]? value)> list = GenRandomOfLength(100);
        List<(Hash256 key, byte[]? value)> eraseList = list.Select<(Hash256 key, byte[]? value), (Hash256 key, byte[]? value)>((k) => (k.key, null)).ToList();

        yield return new TestCaseData(GenRandomOfLength(100), eraseList).SetName("delete");

        yield return new TestCaseData(
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaa000000000000000000000000000000000000000000000000000000000000"), [1]),
                (new Hash256("aaaabbbb00000000000000000000000000000000000000000000000000000000"), [1]),
                (new Hash256("aaaacccc00000000000000000000000000000000000000000000000000000000"), [1]),
            },
            new List<(Hash256 key, byte[]? value)>()
            {
                (new Hash256("aaaabbbb00000000000000000000000000000000000000000000000000000000"), [2]),
                (new Hash256("aaaacccc00000000000000000000000000000000000000000000000000000000"), [1]),
            }
        ).SetName("extension head");

    }

    static byte[]? MakeRandomValue(Random rng, bool canBeNull = true)
    {
        if (canBeNull && rng.NextDouble() < 0.05)
        {
            return null;
        }
        if (canBeNull && rng.NextDouble() < 0.05)
        {
            return [];
        }
        byte[] randData = new byte[32];
        rng.NextBytes(randData);
        return randData;
    }

    internal static List<(Hash256 key, byte[]? value)> GenRandomOfLength(int itemCount, int seed = 0)
    {
        Random rng = new(seed);
        List<(Hash256 key, byte[]? value)> items = [];

        for (int i = 0; i < itemCount; i++)
        {
            byte[] buffer = new byte[32];
            rng.NextBytes(buffer);
            Hash256 key = new(buffer);
            rng.NextBytes(buffer);

            items.Add((key, buffer.AsSpan().ToArray()));
        }

        return items;
    }

#pragma warning disable CS0162 // Unreachable code detected
    [TestCaseSource(nameof(BulkSetTestGen))]
    public void BulkSet(List<(Hash256 key, byte[]? value)> existingItems, List<(Hash256 key, byte[]? value)> items)
    {
        const bool recordDump = true;
        (Hash256 root, TimeSpan baselineTime, long baselineWriteCount, string originalDump) = CalculateBaseline(existingItems, items, recordDump);

        TimeSpan newTime;
        long newWriteCount = 0;
        {
            TestMemDb db = new();
            IScopedTrieStore trieStore = new StrictRawScopedTrieStore(new RawScopedTrieStore(db));
            PatriciaTree pTree = new(trieStore, LimboLogs.Instance);
            pTree.RootHash = Keccak.EmptyTreeHash;

            foreach ((Hash256 key, byte[]? value) existingItem in existingItems)
            {
                pTree.Set(existingItem.key.Bytes, existingItem.value!);
            }

            pTree.Commit();

            using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(items.Count);
            foreach ((Hash256 key, byte[]? value) valueTuple in items)
            {
                entries.Add(new PatriciaTree.BulkSetEntry(valueTuple.key, valueTuple.value));
            }

            long sw = Stopwatch.GetTimestamp();
            pTree.BulkSet(entries);
            pTree.Commit();
            newTime = Stopwatch.GetElapsedTime(sw);
            newWriteCount = db.WritesCount;

            if (recordDump)
            {
                TreeDumper td = new(expectAccounts: false);
                pTree.Commit();
                pTree.Accept(new NodeRecordVisitorAdapter<OldStyleTrieVisitContext>(td), pTree.RootHash);
                if (pTree.RootHash != root)
                {
                    TestContext.Error.WriteLine($"Baseline {originalDump}");
                    TestContext.Error.WriteLine($"But got {td}");
                }
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(newWriteCount, Is.LessThanOrEqualTo(baselineWriteCount));
                Assert.That(pTree.RootHash, Is.EqualTo(root));
            }
        }

        TestContext.Error.WriteLine($"Time is Baseline: {baselineTime}, Bulk: {newTime}");
        TestContext.Error.WriteLine($"Write count is Baseline: {baselineWriteCount}, Bulk: {newWriteCount}");
        Assert.That(newWriteCount, Is.LessThanOrEqualTo(baselineWriteCount));
    }

    [TestCaseSource(nameof(BulkSetTestGen))]
    public void BulkSetRootHashUpdated(List<(Hash256 key, byte[]? value)> existingItems, List<(Hash256 key, byte[]? value)> items)
    {
        const bool recordDump = true;
        (Hash256 root, TimeSpan baselineTime, long baselineWriteCount, string originalDump) = CalculateBaseline(existingItems, items, recordDump);

        TestMemDb db = new();
        IScopedTrieStore trieStore = new StrictRawScopedTrieStore(new RawScopedTrieStore(db));
        PatriciaTree pTree = new(trieStore, LimboLogs.Instance);
        pTree.RootHash = Keccak.EmptyTreeHash;

        foreach ((Hash256 key, byte[]? value) existingItem in existingItems)
        {
            pTree.Set(existingItem.key.Bytes, existingItem.value!);
        }

        pTree.UpdateRootHash();

        using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(items.Count);
        foreach ((Hash256 key, byte[]? value) valueTuple in items)
        {
            entries.Add(new PatriciaTree.BulkSetEntry(valueTuple.key, valueTuple.value));
        }

        pTree.BulkSet(entries);
        pTree.UpdateRootHash();
        Assert.That(pTree.RootHash, Is.EqualTo(root));
    }

    [TestCaseSource(nameof(BulkSetTestGen))]
    public void BulkSetPreSorted(List<(Hash256 key, byte[]? value)> existingItems, List<(Hash256 key, byte[]? value)> items)
    {
        const bool recordDump = false;
        (Hash256 root, TimeSpan baselineTime, long baselineWriteCount, string originalDump) = CalculateBaseline(existingItems, items, recordDump);

        TimeSpan preSortedTime;
        long preSortedWriteCount;
        {
            TestMemDb db = new();
            IScopedTrieStore trieStore = new StrictRawScopedTrieStore(new RawScopedTrieStore(db));
            PatriciaTree pTree = new(trieStore, LimboLogs.Instance);
            pTree.RootHash = Keccak.EmptyTreeHash;

            foreach ((Hash256 key, byte[]? value) existingItem in existingItems)
            {
                pTree.Set(existingItem.key.Bytes, existingItem.value!);
            }

            pTree.Commit();


            using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(items.Count);
            foreach ((Hash256 key, byte[]? value) valueTuple in items)
            {
                entries.Add(new PatriciaTree.BulkSetEntry(valueTuple.key, valueTuple.value));
            }

            entries.AsSpan().Sort();

            long sw = Stopwatch.GetTimestamp();
            pTree.BulkSet(entries, PatriciaTree.Flags.WasSorted);
            pTree.Commit();
            preSortedWriteCount = db.WritesCount;
            preSortedTime = Stopwatch.GetElapsedTime(sw);

            if (recordDump)
            {
                TreeDumper td = new(expectAccounts: false);
                pTree.Commit();
                pTree.Accept(new NodeRecordVisitorAdapter<OldStyleTrieVisitContext>(td), pTree.RootHash);
                if (pTree.RootHash != root)
                {
                    TestContext.Error.WriteLine($"Baseline {originalDump}");
                    TestContext.Error.WriteLine($"But in sorted got {td}");
                }
            }

            Assert.That(pTree.RootHash, Is.EqualTo(root));
        }

        TestContext.Error.WriteLine($"Time is Baseline: {baselineTime}, Sorted Bulk: {preSortedTime}");
        TestContext.Error.WriteLine($"Write count is Baseline: {baselineWriteCount}, Sorted Bulk: {preSortedWriteCount}");
        Assert.That(preSortedWriteCount, Is.LessThanOrEqualTo(baselineWriteCount));
    }

    [TestCaseSource(nameof(BulkSetTestGen))]
    public void BulkSetOneByOne(List<(Hash256 key, byte[]? value)> existingItems, List<(Hash256 key, byte[]? value)> items)
    {
        const bool recordDump = false;
        (Hash256 root, TimeSpan baselineTime, long baselineWriteCount, string originalDump) = CalculateBaseline(existingItems, items, recordDump);

        TimeSpan bulkSetOne;
        long writeCount;

        {
            // Just the bulk set one stack
            TestMemDb db = new();
            IScopedTrieStore trieStore = new StrictRawScopedTrieStore(new RawScopedTrieStore(db));
            PatriciaTree pTree = new(trieStore, LimboLogs.Instance);
            pTree.RootHash = Keccak.EmptyTreeHash;

            foreach ((Hash256 key, byte[]? value) existingItem in existingItems)
            {
                pTree.Set(existingItem.key.Bytes, existingItem.value!);
            }

            pTree.Commit();


            long sw = Stopwatch.GetTimestamp();
            foreach ((Hash256 key, byte[]? value) valueTuple in items)
            {
                using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(items.Count);
                entries.Add(new PatriciaTree.BulkSetEntry(valueTuple.key, valueTuple.value));
                pTree.BulkSet(entries, PatriciaTree.Flags.None);
            }

            pTree.Commit();
            writeCount = db.WritesCount;
            bulkSetOne = Stopwatch.GetElapsedTime(sw);

            if (recordDump)
            {
                TreeDumper td = new(expectAccounts: false);
                pTree.Commit();
                pTree.Accept(new NodeRecordVisitorAdapter<OldStyleTrieVisitContext>(td), pTree.RootHash);
                if (pTree.RootHash != root)
                {
                    TestContext.Error.WriteLine($"Baseline {originalDump}");
                    TestContext.Error.WriteLine($"But in multiple set one got {td}");
                }
            }

            Assert.That(pTree.RootHash, Is.EqualTo(root));
        }

        TestContext.Error.WriteLine($"Time is Baseline: {baselineTime}, One by one time: {bulkSetOne}");
        TestContext.Error.WriteLine($"Write count is Baseline: {baselineWriteCount}, Write count: {writeCount}");
        Assert.That(writeCount, Is.LessThanOrEqualTo(baselineWriteCount));
    }

    private static (Hash256, TimeSpan, long, string originalDump) CalculateBaseline(List<(Hash256 key, byte[]? value)> existingItems, List<(Hash256 key, byte[]? value)> items, bool recordDump)
    {
        Hash256 root;
        String originalDump = "";
        TimeSpan baselineTime;
        long baselineWriteCount = 0;
        {
            TestMemDb db = new();
            IScopedTrieStore trieStore = new StrictRawScopedTrieStore(new RawScopedTrieStore(db));
            PatriciaTree pTree = new(trieStore, LimboLogs.Instance);
            pTree.RootHash = Keccak.EmptyTreeHash;

            foreach ((Hash256 key, byte[]? value) existingItem in existingItems)
            {
                pTree.Set(existingItem.key.Bytes, existingItem.value!);
            }
            pTree.Commit();

            long sw = Stopwatch.GetTimestamp();

            foreach ((Hash256 key, byte[]? value) valueTuple in items) pTree.Set(valueTuple.key.Bytes, valueTuple.value!);

            pTree.Commit();

            baselineTime = Stopwatch.GetElapsedTime(sw);

            if (recordDump)
            {
                pTree.Commit();
                TreeDumper td = new(expectAccounts: false);
                pTree.Accept(new NodeRecordVisitorAdapter<OldStyleTrieVisitContext>(td), pTree.RootHash);
                originalDump = td.ToString();
            }
            root = pTree.RootHash;

            baselineWriteCount = db.WritesCount;
        }
        return (root, baselineTime, baselineWriteCount, originalDump);
    }
#pragma warning restore CS0162 // Unreachable code detected

    [Test]
    public void BulkSet_ShouldThrowOnNonUniqueEntries()
    {
        IScopedTrieStore trieStore = new StrictRawScopedTrieStore(new RawScopedTrieStore(new TestMemDb()));
        PatriciaTree pTree = new(trieStore, LimboLogs.Instance);
        pTree.RootHash = Keccak.EmptyTreeHash;

        Random rng = new(0);

        using ArrayPoolListRef<PatriciaTree.BulkSetEntry> entries = new(3);
        entries.Add(new PatriciaTree.BulkSetEntry(new ValueHash256("8818888888888888888888888888888888888888888888888888888888888888"), MakeRandomValue(rng)));
        entries.Add(new PatriciaTree.BulkSetEntry(new ValueHash256("8828888888888888888888888888888888888888888888888888888888888888"), MakeRandomValue(rng)));
        entries.Add(new PatriciaTree.BulkSetEntry(new ValueHash256("8848888888888888888888888888888888888888888888888888888888888888"), MakeRandomValue(rng)));
        entries.Add(new PatriciaTree.BulkSetEntry(new ValueHash256("8848888888888888888888888888888888888888888888888888888888888888"), MakeRandomValue(rng)));
        entries.Add(new PatriciaTree.BulkSetEntry(new ValueHash256("8858888888888888888888888888888888888888888888888888888888888888"), MakeRandomValue(rng)));

        bool thrown = false;
        try
        {
            pTree.BulkSet(entries);
        }
        catch (InvalidOperationException)
        {
            thrown = true;
        }

        Assert.That(thrown, Is.True);
    }

    public static IEnumerable<TestCaseData> BucketSortTestCase()
    {
        yield return new TestCaseData(
            0,
            new List<ValueHash256>()
            {
                new("1211111111111111111111111111111111111111111111111111111111111111"),
                new("4111111111111111111111111111111111111111111111111111111111111111"),
                new("1111111111111111111111111111111111111111111111111111111111111111"),
                new("4211111111111111111111111111111111111111111111111111111111111111"),
            },
            new List<ValueHash256>()
            {
                new("1211111111111111111111111111111111111111111111111111111111111111"),
                new("4111111111111111111111111111111111111111111111111111111111111111"),
                new("1111111111111111111111111111111111111111111111111111111111111111"),
                new("4211111111111111111111111111111111111111111111111111111111111111"),
            },
            new[] { 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 },
            (ushort)(0b0000000000010010)
        ).SetName("standard");

        yield return new TestCaseData(
            0,
            new List<ValueHash256>()
            {
                new("0000000000000000000000000000000000000000000000000000000000000000"),
                new("1000000000000000000000000000000000000000000000000000000000000000"),
                new("2000000000000000000000000000000000000000000000000000000000000000"),
                new("3000000000000000000000000000000000000000000000000000000000000000"),
                new("4000000000000000000000000000000000000000000000000000000000000000"),
                new("5000000000000000000000000000000000000000000000000000000000000000"),
                new("6000000000000000000000000000000000000000000000000000000000000000"),
                new("7000000000000000000000000000000000000000000000000000000000000000"),
                new("8000000000000000000000000000000000000000000000000000000000000000"),
                new("9000000000000000000000000000000000000000000000000000000000000000"),
                new("a000000000000000000000000000000000000000000000000000000000000000"),
                new("b000000000000000000000000000000000000000000000000000000000000000"),
                new("c000000000000000000000000000000000000000000000000000000000000000"),
                new("d000000000000000000000000000000000000000000000000000000000000000"),
                new("e000000000000000000000000000000000000000000000000000000000000000"),
                new("f000000000000000000000000000000000000000000000000000000000000000"),
            },
            new List<ValueHash256>()
            {
                new("0000000000000000000000000000000000000000000000000000000000000000"),
                new("1000000000000000000000000000000000000000000000000000000000000000"),
                new("2000000000000000000000000000000000000000000000000000000000000000"),
                new("3000000000000000000000000000000000000000000000000000000000000000"),
                new("4000000000000000000000000000000000000000000000000000000000000000"),
                new("5000000000000000000000000000000000000000000000000000000000000000"),
                new("6000000000000000000000000000000000000000000000000000000000000000"),
                new("7000000000000000000000000000000000000000000000000000000000000000"),
                new("8000000000000000000000000000000000000000000000000000000000000000"),
                new("9000000000000000000000000000000000000000000000000000000000000000"),
                new("a000000000000000000000000000000000000000000000000000000000000000"),
                new("b000000000000000000000000000000000000000000000000000000000000000"),
                new("c000000000000000000000000000000000000000000000000000000000000000"),
                new("d000000000000000000000000000000000000000000000000000000000000000"),
                new("e000000000000000000000000000000000000000000000000000000000000000"),
                new("f000000000000000000000000000000000000000000000000000000000000000"),
            },
            new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
            (ushort)(0b1111111111111111)
        ).SetName("full");

        yield return new TestCaseData(
            0,
            new List<ValueHash256>()
            {
                new("f000000000000000000000000000000000000000000000000000000000000000"),
                new("e000000000000000000000000000000000000000000000000000000000000000"),
                new("d000000000000000000000000000000000000000000000000000000000000000"),
                new("c000000000000000000000000000000000000000000000000000000000000000"),
                new("b000000000000000000000000000000000000000000000000000000000000000"),
                new("a000000000000000000000000000000000000000000000000000000000000000"),
                new("9000000000000000000000000000000000000000000000000000000000000000"),
                new("8000000000000000000000000000000000000000000000000000000000000000"),
                new("7000000000000000000000000000000000000000000000000000000000000000"),
                new("6000000000000000000000000000000000000000000000000000000000000000"),
                new("5000000000000000000000000000000000000000000000000000000000000000"),
                new("4000000000000000000000000000000000000000000000000000000000000000"),
                new("3000000000000000000000000000000000000000000000000000000000000000"),
                new("2000000000000000000000000000000000000000000000000000000000000000"),
                new("1000000000000000000000000000000000000000000000000000000000000000"),
                new("0000000000000000000000000000000000000000000000000000000000000000"),
            },
            new List<ValueHash256>()
            {
                new("0000000000000000000000000000000000000000000000000000000000000000"),
                new("1000000000000000000000000000000000000000000000000000000000000000"),
                new("2000000000000000000000000000000000000000000000000000000000000000"),
                new("3000000000000000000000000000000000000000000000000000000000000000"),
                new("4000000000000000000000000000000000000000000000000000000000000000"),
                new("5000000000000000000000000000000000000000000000000000000000000000"),
                new("6000000000000000000000000000000000000000000000000000000000000000"),
                new("7000000000000000000000000000000000000000000000000000000000000000"),
                new("8000000000000000000000000000000000000000000000000000000000000000"),
                new("9000000000000000000000000000000000000000000000000000000000000000"),
                new("a000000000000000000000000000000000000000000000000000000000000000"),
                new("b000000000000000000000000000000000000000000000000000000000000000"),
                new("c000000000000000000000000000000000000000000000000000000000000000"),
                new("d000000000000000000000000000000000000000000000000000000000000000"),
                new("e000000000000000000000000000000000000000000000000000000000000000"),
                new("f000000000000000000000000000000000000000000000000000000000000000"),
            },
            new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 },
            (ushort)(0b1111111111111111)
        ).SetName("reversed");

        TestCaseData GenRandom(int nibIndex, int count)
        {
            byte[] buffer = new byte[32];
            Random rng = new(0);
            List<ValueHash256> hashes = [];
            for (int i = 0; i < count; i++)
            {
                rng.NextBytes(buffer);
                hashes.Add(new ValueHash256(buffer));
            }

            List<ValueHash256> partiallySorted = hashes.OrderBy((hash) => Nibbles.BytesToNibbleBytes(hash.Bytes)[nibIndex]).ToList();
            int[] indexes = new int[16];
            int curNib = 0;
            int mask = 0;
            for (int i = 0; i < partiallySorted.Count && curNib < 16; i++)
            {
                ValueHash256 hash = partiallySorted[i];
                int nib = Nibbles.BytesToNibbleBytes(hash.Bytes)[nibIndex];
                if (nib >= curNib)
                {
                    indexes[nib] = i;
                    mask |= (1 << nib);
                    curNib = nib + 1;
                }
            }

            return new TestCaseData(
                nibIndex,
                hashes,
                partiallySorted,
                indexes,
                (ushort)mask
            );
        }

        yield return GenRandom(0, 1).SetName("rand-0-1");
        yield return GenRandom(0, 2).SetName("rand-0-2");
        yield return GenRandom(0, 10).SetName("rand-0-10");
        yield return GenRandom(1, 10).SetName("rand-1-10");
        yield return GenRandom(1, 100).SetName("rand-1-100");
    }

    [TestCaseSource(nameof(BucketSortTestCase))]
    public void TestBucketSort(int nibIndex, List<ValueHash256> paths, List<ValueHash256> expectedPaths, int[] expectedResult, ushort expectedMask)
    {
        using ArrayPoolList<PatriciaTree.BulkSetEntry> items = new(paths.Count);
        foreach (ValueHash256 ValueHash256 in paths)
        {
            items.Add(new PatriciaTree.BulkSetEntry(ValueHash256, Array.Empty<byte>()));
        }

        Span<int> result = stackalloc int[TrieNode.BranchesCount];
        using ArrayPoolList<PatriciaTree.BulkSetEntry> buffer = new(paths.Count, paths.Count);

        AssertBucketSort(PatriciaTree.BucketSort16Small(items.AsSpan(), buffer.AsSpan(), nibIndex, result), buffer, result, expectedPaths, expectedResult, expectedMask);
        AssertBucketSort(PatriciaTree.BucketSort16Large(items.AsSpan(), buffer.AsSpan(), nibIndex, result), buffer, result, expectedPaths, expectedResult, expectedMask);
        AssertBucketSort(PatriciaTree.BucketSort16(items.AsSpan(), buffer.AsSpan(), nibIndex, result), buffer, result, expectedPaths, expectedResult, expectedMask);
    }

    private static void AssertBucketSort(int resultMask, ArrayPoolList<PatriciaTree.BulkSetEntry> buffer, Span<int> result, List<ValueHash256> expectedPaths, int[] expectedResult, ushort expectedMask)
    {
        int[] resultCopy = result.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(buffer.Select((it) => it.Path), Is.EquivalentTo(expectedPaths));
            Assert.That(resultCopy, Is.EquivalentTo(expectedResult));
            Assert.That(resultMask, Is.EqualTo(expectedMask));
        }
    }

    [TestCaseSource(nameof(BucketSortTestCase))]
    public void HexarySearch(int nibIndex, List<ValueHash256> paths, List<ValueHash256> expectedPaths, int[] expectedResult, ushort expectedMask)
    {
        using ArrayPoolList<PatriciaTree.BulkSetEntry> items = new(paths.Count);
        foreach (ValueHash256 hash256 in paths)
        {
            items.Add(new PatriciaTree.BulkSetEntry(hash256, Array.Empty<byte>()));
        }
        items.AsSpan().Sort((a, b) => a.GetPathNibble(nibIndex).CompareTo(b.GetPathNibble(nibIndex)));

        Span<int> result = stackalloc int[TrieNode.BranchesCount];
        AssertHexarySearch(PatriciaTree.HexarySearchAlreadySortedSmall(items.AsSpan(), nibIndex, result), result, expectedResult, expectedMask);
        AssertHexarySearch(PatriciaTree.HexarySearchAlreadySortedLarge(items.AsSpan(), nibIndex, result), result, expectedResult, expectedMask);
        AssertHexarySearch(PatriciaTree.HexarySearchAlreadySorted(items.AsSpan(), nibIndex, result), result, expectedResult, expectedMask);
    }

    private static void AssertHexarySearch(int resultMask, Span<int> result, int[] expectedResult, ushort expectedMask)
    {
        int[] resultCopy = result.ToArray();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(resultMask, Is.EqualTo(expectedMask));
            Assert.That(resultCopy, Is.EqualTo(expectedResult));
        }
    }

    public class StrictRawScopedTrieStore(IScopedTrieStore baseTrieStore) : IScopedTrieStore
    {
        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash)
        {
            TrieNode node = baseTrieStore.FindCachedOrUnknown(in path, hash);
            if (hash != Keccak.EmptyTreeHash)
            {
                byte[] rlp = LoadRlp(path, hash)!;
                Assert.That(Keccak.Compute(rlp), Is.EqualTo(hash));
            }
            return node;
        }

        public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) => baseTrieStore.LoadRlp(in path, hash, flags);

        public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) => baseTrieStore.TryLoadRlp(in path, hash, flags);

        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? address) => baseTrieStore.GetStorageTrieNodeResolver(address);

        public INodeStorage.KeyScheme Scheme => baseTrieStore.Scheme;

        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) => baseTrieStore.BeginCommit(root, writeFlags);
    }

    /// <summary>Holds each thread at its first arrival until a second thread arrives.</summary>
    private sealed class Rendezvous : IDisposable
    {
        private readonly Barrier _barrier = new(2);
        private readonly ThreadLocal<bool> _arrived = new();
        private int _met;

        /// <summary>How many threads went on with another thread waiting at the same time.</summary>
        public int Met => Volatile.Read(ref _met);

        public void Arrive()
        {
            if (_arrived.Value) return;
            _arrived.Value = true;
            if (_barrier.SignalAndWait(TimeSpan.FromSeconds(10))) Interlocked.Increment(ref _met);
        }

        public void Dispose()
        {
            _barrier.Dispose();
            _arrived.Dispose();
        }
    }

    /// <summary>Has no node at <paramref name="missingDepth"/> or deeper, as a pruned or partly written store, and calls
    /// <paramref name="onLoad"/> before each load.</summary>
    private sealed class FailingTrieStore(IScopedTrieStore baseTrieStore, int missingDepth, Action<TreePath> onLoad) : IScopedTrieStore
    {
        public TrieNode FindCachedOrUnknown(in TreePath path, Hash256 hash) => baseTrieStore.FindCachedOrUnknown(in path, hash);

        public byte[]? LoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None)
        {
            onLoad?.Invoke(path);
            return path.Length < missingDepth
                ? baseTrieStore.LoadRlp(in path, hash, flags)
                : throw new MissingTrieNodeException($"Node {hash} at {path} is missing.", null, path, hash);
        }

        public byte[]? TryLoadRlp(in TreePath path, Hash256 hash, ReadFlags flags = ReadFlags.None) =>
            path.Length < missingDepth ? baseTrieStore.TryLoadRlp(in path, hash, flags) : null;

        public ITrieNodeResolver GetStorageTrieNodeResolver(Hash256? address) => baseTrieStore.GetStorageTrieNodeResolver(address);

        public INodeStorage.KeyScheme Scheme => baseTrieStore.Scheme;

        public ICommitter BeginCommit(TrieNode? root, WriteFlags writeFlags = WriteFlags.None) => baseTrieStore.BeginCommit(root, writeFlags);
    }
}
