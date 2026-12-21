// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Nethermind.Facade.Filters;
using Nethermind.Blockchain.Test.Builders;
using Nethermind.Core;
using Nethermind.Core.Collections;
using Nethermind.Core.Crypto;
using Nethermind.Core.Test;
using Nethermind.Core.Test.Builders;
using Nethermind.Core.Test.IO;
using Nethermind.Db;
using Nethermind.Db.LogIndex;
using Nethermind.Db.Rocks;
using Nethermind.Db.Rocks.Config;
using Nethermind.Logging;
using Testably.Abstractions;
using NSubstitute;
using NUnit.Framework;

namespace Nethermind.Blockchain.Test.Filters;

[Parallelizable(ParallelScope.All)]
public class LogIndexFilterVisitorTests
{
    private record Ranges(Dictionary<Address, List<int>> Address, Dictionary<Hash256, List<int>>[] Topic)
    {
        public List<int> this[Address address] => Address[address];
        public List<int> this[int topicIndex, Hash256 hash] => Topic[topicIndex][hash];
    }

    public class EnumeratorWrapper(int[] array) : IEnumerator<int>
    {
        private readonly IEnumerator<int> _enumerator = array.Cast<int>().GetEnumerator();
        public bool MoveNext() => _enumerator.MoveNext();
        public void Reset() => _enumerator.Reset();
        public int Current => _enumerator.Current;
        object IEnumerator.Current => Current;
        public virtual void Dispose() => _enumerator.Dispose();
    }

    private sealed class SeekableEnumeratorWrapper(int[] array) : ISeekableIntEnumerator
    {
        private int _index = -1;
        private bool _completed;

        public int MoveNextCalls { get; private set; }
        public int SkipToCalls { get; private set; }

        public bool MoveNext()
        {
            MoveNextCalls++;
            if (_completed) return false;
            _index++;
            if (_index >= array.Length)
            {
                _completed = true;
                return false;
            }
            return true;
        }

        public bool SkipTo(int target)
        {
            SkipToCalls++;
            if (_completed) return false;
            if (_index >= 0 && array[_index] >= target) return true;

            int start = _index + 1;
            int found = Array.BinarySearch(array, start, array.Length - start, target);
            _index = found >= 0 ? found : ~found;
            if (_index >= array.Length)
            {
                _completed = true;
                return false;
            }
            return true;
        }

        public void Reset()
        {
            _index = -1;
            _completed = false;
        }

        public int Current => _index >= 0 && _index < array.Length ? array[_index] : default;
        object IEnumerator.Current => Current;
        public void Dispose() => _completed = true;
    }

    [TestCase(
        new[] { 1, 3, 5, 7, 9, },
        new[] { 0, 2, 4, 6, 8 },
        TestName = "Non-intersecting, but similar ranges"
    )]
    [TestCase(
        new[] { 1, 2, 3, 4, 5, },
        new[] { 5, 6, 7, 8, 9 },
        TestName = "Intersects on first/last"
    )]
    [TestCase(
        new[] { 1, 2, 3, 4, 5, },
        new[] { 6, 7, 8, 9, 10 },
        TestName = "Non-intersecting ranges"
    )]
    public void IntersectEnumerator(int[] s1, int[] s2)
    {
        int[] expected = s1.Intersect(s2).Order().ToArray();

        VerifyEnumerator<LogIndexFilterVisitor.IntersectEnumerator>(s1, s2, expected);
        VerifyEnumerator<LogIndexFilterVisitor.IntersectEnumerator>(s2, s1, expected);
    }

    [TestCase(1, 1)]
    [TestCase(20, 20)]
    [TestCase(20, 100)]
    [TestCase(100, 100)]
    [TestCase(1000, 1000)]
    public void IntersectEnumerator_Random(int len1, int len2)
    {
        Random random = new(42);
        int[] s1 = RandomAscending(random, len1, Math.Max(1, len1 / 10));
        int[] s2 = RandomAscending(random, len2, Math.Max(1, len2 / 10));

        int[] expected = s1.Intersect(s2).Order().ToArray();
        Assert.That(expected, Is.Not.Empty, "Unreliable test: Needs non-empty sequence to verify against.");

        VerifyEnumerator<LogIndexFilterVisitor.IntersectEnumerator>(s1, s2, expected);
        VerifyEnumerator<LogIndexFilterVisitor.IntersectEnumerator>(s2, s1, expected);
    }

    [TestCase(0, 0)]
    [TestCase(0, 1)]
    [TestCase(0, 10)]
    public void IntersectEnumerator_SomeEmpty(int len1, int len2)
    {
        int[] s1 = Enumerable.Range(0, len1).ToArray();
        int[] s2 = Enumerable.Range(0, len2).ToArray();

        VerifyEnumerator<LogIndexFilterVisitor.IntersectEnumerator>(s1, s2, []);
        VerifyEnumerator<LogIndexFilterVisitor.IntersectEnumerator>(s2, s1, []);
    }

    [TestCase(
        new[] { 1, 2, 3, 4, 5, },
        new[] { 2, 3, 4 },
        TestName = "Contained"
    )]
    [TestCase(
        new[] { 1, 2, 3, 4, 5, },
        new[] { 1, 2, 3, 4, 5, },
        TestName = "Identical"
    )]
    [TestCase(
        new[] { 1, 3, 5, 7, 9, },
        new[] { 2, 4, 6, 8, 10 },
        TestName = "Complementary"
    )]
    public void UnionEnumerator(int[] s1, int[] s2)
    {
        int[] expected = s1.Union(s2).Distinct().Order().ToArray();

        VerifyEnumerator<LogIndexFilterVisitor.UnionEnumerator>(s1, s2, expected);
        VerifyEnumerator<LogIndexFilterVisitor.UnionEnumerator>(s2, s1, expected);
    }

    [TestCase(1, 1)]
    [TestCase(20, 20)]
    [TestCase(20, 100)]
    [TestCase(100, 100)]
    [TestCase(1000, 1000)]
    public void UnionEnumerator_Random(int len1, int len2)
    {
        Random random = new(42);
        int[] s1 = RandomAscending(random, len1, Math.Max(1, len1 / 10));
        int[] s2 = RandomAscending(random, len2, Math.Max(1, len2 / 10));

        int[] expected = s1.Union(s2).Distinct().Order().ToArray();

        VerifyEnumerator<LogIndexFilterVisitor.UnionEnumerator>(s1, s2, expected);
        VerifyEnumerator<LogIndexFilterVisitor.UnionEnumerator>(s2, s1, expected);
    }

    [TestCase(0, 0)]
    [TestCase(0, 1)]
    [TestCase(0, 10)]
    public void UnionEnumerator_SomeEmpty(int len1, int len2)
    {
        int[] s1 = Enumerable.Range(0, len1).ToArray();
        int[] s2 = Enumerable.Range(0, len2).ToArray();

        int[] expected = s1.Union(s2).Distinct().Order().ToArray();

        VerifyEnumerator<LogIndexFilterVisitor.UnionEnumerator>(s1, s2, expected);
        VerifyEnumerator<LogIndexFilterVisitor.UnionEnumerator>(s2, s1, expected);
    }

    [TestCase(3, 0)]
    [TestCase(3, 1)]
    [TestCase(3, 50)]
    [TestCase(10, 1)]
    [TestCase(10, 50)]
    [TestCase(100, 20)]
    [TestCase(1000, 50)]
    public void KWayUnionEnumerator_MatchesReferenceAndBinaryChain(int count, int maxLength)
    {
        Random random = new(42);
        int[][] sequences = new int[count][];
        for (int i = 0; i < sequences.Length; i++)
            sequences[i] = RandomAscending(random, random.Next(maxLength + 1), random.Next(1, 20));

        int[] expected = sequences.SelectMany(static s => s).Distinct().Order().ToArray();

        using LogIndexFilterVisitor.KWayUnionEnumerator enumerator = new(ToEnumerators(sequences));
        Assert.That(EnumerateOnce(enumerator), Is.EqualTo(expected));

        enumerator.Reset();
        Assert.That(EnumerateOnce(enumerator), Is.EqualTo(expected));

        enumerator.Reset();
        for (int i = 0; i < expected.Length / 2; i++)
            enumerator.MoveNext();

        enumerator.Reset();
        Assert.That(EnumerateOnce(enumerator), Is.EqualTo(expected));

        List<IEnumerator<int>> chainEnumerators = ToEnumerators(sequences);
        IEnumerator<int> chain = chainEnumerators[0];
        for (int i = 1; i < chainEnumerators.Count; i++)
            chain = new LogIndexFilterVisitor.UnionEnumerator(chain, chainEnumerators[i]);

        using (chain)
            Assert.That(EnumerateOnce(chain), Is.EqualTo(expected));
    }

    [Test]
    public void KWayUnionEnumerator_Dispose([Values(3, 10)] int count)
    {
        List<IEnumerator<int>> enumerators = [];
        for (int i = 0; i < count; i++)
            enumerators.Add(Substitute.ForPartsOf<EnumeratorWrapper>(new[] { i, i + 1 }));

        using (LogIndexFilterVisitor.KWayUnionEnumerator enumerator = new(enumerators))
            Assert.That(EnumerateOnce(enumerator), Is.EqualTo(Enumerable.Range(0, count + 1)));

        enumerators.ForEach(static enumerator => enumerator.Received(1).Dispose());
    }

    [Test]
    public void IntersectEnumerator_Skewed_UsesLeapfrogSkipTo([Values] bool sparseFirst)
    {
        int[] dense = Enumerable.Range(0, 100_000).ToArray();
        int[] sparse = [500, 25_000, 75_000, 99_999];

        using SeekableEnumeratorWrapper denseEnum = new(dense);
        using SeekableEnumeratorWrapper sparseEnum = new(sparse);
        using LogIndexFilterVisitor.IntersectEnumerator intersect = sparseFirst
            ? new(sparseEnum, denseEnum)
            : new(denseEnum, sparseEnum);

        int[] actual = EnumerateOnce(intersect).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(sparse));
            Assert.That(denseEnum.MoveNextCalls, Is.LessThanOrEqualTo(sparse.Length + 1));
            Assert.That(denseEnum.SkipToCalls, Is.LessThanOrEqualTo(sparse.Length * 2 + 1));
        }
    }

    [Test]
    public void IntersectEnumerator_NestedCompoundTrees_PropagateSkipTo([Values("intersect", "union2", "unionK")] string denseTreeKind)
    {
        int[] denseA = Enumerable.Range(0, 50_000).Select(static i => i * 2).ToArray();
        int[] denseB = Enumerable.Range(0, 50_000).Select(static i => i * 2 + (i % 5 == 0 ? 0 : 1)).ToArray();
        int[] denseC = Enumerable.Range(0, 50_000).Select(static i => i * 2 + 1).ToArray();
        int[] sparse = [0, 10_000, 40_000, 99_990];

        SeekableEnumeratorWrapper eA = new(denseA);
        SeekableEnumeratorWrapper eB = new(denseB);
        SeekableEnumeratorWrapper eC = new(denseC);
        SeekableEnumeratorWrapper eSparse = new(sparse);

        IEnumerator<int> denseTree = denseTreeKind switch
        {
            "intersect" => new LogIndexFilterVisitor.IntersectEnumerator(eA, eB),
            "union2" => new LogIndexFilterVisitor.UnionEnumerator(eA, eC),
            _ => new LogIndexFilterVisitor.KWayUnionEnumerator([eA, eB, eC])
        };

        int[] expected = denseTreeKind switch
        {
            "intersect" => sparse.Intersect(denseA.Intersect(denseB)).Order().ToArray(),
            "union2" => sparse.Intersect(denseA.Union(denseC)).Order().ToArray(),
            _ => sparse.Intersect(denseA.Union(denseB).Union(denseC)).Order().ToArray()
        };

        using LogIndexFilterVisitor.IntersectEnumerator root = new(eSparse, denseTree);
        int[] actual = EnumerateOnce(root).ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(actual, Is.EqualTo(expected));
            Assert.That(eA.MoveNextCalls, Is.EqualTo(0), "dense stream A should advance via SkipTo, not linear MoveNext");
            Assert.That(eA.SkipToCalls, Is.LessThanOrEqualTo(sparse.Length * 2 + 2));
        }
    }

    [Test]
    public void CompositeEnumerators_SkipTo_MatchesReference(
        [Values("intersect", "union2", "unionK")] string kind,
        [Values] bool seekableInner)
    {
        int[] s1 = [1, 3, 5, 10, 20, 30, 50, 100];
        int[] s2 = [2, 3, 6, 10, 25, 30, 60, 100];
        int[] s3 = [3, 4, 10, 15, 30, 75, 100];

        int[] expected = kind switch
        {
            "intersect" => s1.Intersect(s2).Order().ToArray(),
            "union2" => s1.Union(s2).Order().ToArray(),
            _ => s1.Union(s2).Union(s3).Order().ToArray()
        };

        IEnumerator<int> Wrap(int[] values) => seekableInner
            ? new SeekableEnumeratorWrapper(values)
            : values.Cast<int>().GetEnumerator();

        ISeekableIntEnumerator Create() => kind switch
        {
            "intersect" => new LogIndexFilterVisitor.IntersectEnumerator(Wrap(s1), Wrap(s2)),
            "union2" => new LogIndexFilterVisitor.UnionEnumerator(Wrap(s1), Wrap(s2)),
            _ => new LogIndexFilterVisitor.KWayUnionEnumerator([Wrap(s1), Wrap(s2), Wrap(s3)])
        };

        // SkipTo before first MoveNext, idempotent SkipTo, interleaved MoveNext, Reset, and past-end SkipTo.
        foreach (int startTarget in new[] { -5, 0, 3, 11, 30, 99, 100, 101 })
        {
            using ISeekableIntEnumerator enumerator = Create();
            List<int> actual = [];
            if (enumerator.SkipTo(startTarget))
            {
                int first = enumerator.Current;
                actual.Add(first);
                bool sameTarget = enumerator.SkipTo(first);
                bool lowerTarget = enumerator.SkipTo(first - 1);
                int currentAfterIdempotent = enumerator.Current;
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(sameTarget, Is.True);
                    Assert.That(lowerTarget, Is.True);
                    Assert.That(currentAfterIdempotent, Is.EqualTo(first));
                }

                while (enumerator.MoveNext())
                    actual.Add(enumerator.Current);
            }

            bool afterEnd = enumerator.SkipTo(0);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(actual, Is.EqualTo(expected.Where(x => x >= startTarget).ToArray()));
                Assert.That(afterEnd, Is.False);
            }

            enumerator.Reset();
            Assert.That(EnumerateOnce(enumerator), Is.EqualTo(expected));
        }
    }

    [TestCaseSource(nameof(FilterTestData))]
    public void FilterEnumerator(string name, LogFilter filter, List<int> expected)
    {
        Assert.That(expected.Count,
            Is.InRange(from: 1, to: ToBlock - FromBlock - 1),
            "Unreliable test: none or all blocks are selected."
        );
        ILogIndexStorage storage = Substitute.For<ILogIndexStorage>();

        foreach ((Address address, List<int> range) in LogIndexRanges.Address)
        {
            storage
                .GetEnumerator(address, Arg.Any<int>(), Arg.Any<int>())
                .Returns(info => range.SkipWhile(x => x < info.ArgAt<int>(1)).TakeWhile(x => x <= info.ArgAt<int>(2)).GetEnumerator());
        }

        for (int i = 0; i < LogIndexRanges.Topic.Length; i++)
        {
            foreach ((Hash256 topic, List<int> range) in LogIndexRanges.Topic[i])
            {
                storage
                    .GetEnumerator(Arg.Is(i), topic, Arg.Any<int>(), Arg.Any<int>())
                    .Returns(info => range.SkipWhile(x => x < info.ArgAt<int>(2)).TakeWhile(x => x <= info.ArgAt<int>(3)).GetEnumerator());
            }
        }

        Assert.That(storage.EnumerateBlockNumbersFor(filter, FromBlock, ToBlock), Is.EqualTo(expected));
    }

    [TestCaseSource(nameof(FilterTestData))]
    public async Task FilterEnumerator_OnRocksDb_MatchesWithAndWithoutMultiScan(string name, LogFilter filter, List<int> expected)
    {
        using TempPath dbPath = TempPath.GetTempDirectory();
        await using LogIndexStorage singleKey = await CreateIndexedStorageAsync(Path.Combine(dbPath.Path, "single"), multiScan: false);
        await using LogIndexStorage multiScan = await CreateIndexedStorageAsync(Path.Combine(dbPath.Path, "multi"), multiScan: true);
        await using LogIndexStorage ioUring = await CreateIndexedStorageAsync(Path.Combine(dbPath.Path, "io-uring"), multiScan: true, ioUring: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(singleKey.EnumerateBlockNumbersFor(filter, FromBlock, ToBlock), Is.EqualTo(expected));
            foreach (LogIndexStorage storage in new[] { multiScan, ioUring })
            {
                Assert.That(storage.EnumerateBlockNumbersFor(filter, FromBlock, ToBlock), Is.EqualTo(expected));
                Assert.That(storage.EnumerateBlockNumbersFor(filter, 17, 63), Is.EqualTo(expected.Where(static b => b is >= 17 and <= 63)));
            }
        }
    }

    /// <summary>
    /// Indexes <see cref="LogIndexRanges"/> into RocksDB, half forward and half backward in batches of ten blocks,
    /// with chunks small enough that every key spans several of them.
    /// </summary>
    private static async Task<LogIndexStorage> CreateIndexedStorageAsync(string path, bool multiScan, bool ioUring = false)
    {
        Directory.CreateDirectory(path);
        DbConfig dbConfig = new();
        RocksDbConfigFactory configFactory = new(dbConfig, new PruningConfig(), new TestHardwareInfo(0), LimboLogs.Instance);
        RocksDbFactory dbFactory = new(configFactory, dbConfig, new HyperClockCacheWrapper(), new RealFileSystem(), LimboLogs.Instance, path);
        LogIndexStorage storage = new(dbFactory, LimboLogs.Instance,
            new LogIndexConfig { Enabled = true, MaxReorgDepth = 1, CompressionDistance = 4, UseMultiScan = multiScan, UseIoUring = ioUring });

        const int batchSize = 10;
        const int half = (int)(ToBlock + 1) / 2;
        for (int start = half; start <= (int)ToBlock; start += batchSize)
            await AddBatchAsync(Enumerable.Range(start, batchSize), isBackwardSync: false);
        for (int end = half; end > 0; end -= batchSize)
            await AddBatchAsync(Enumerable.Range(end - batchSize, batchSize).Reverse(), isBackwardSync: true);

        return storage;

        async Task AddBatchAsync(IEnumerable<int> blocks, bool isBackwardSync)
        {
            BlockReceipts[] batch = [.. blocks.Select(static block => new BlockReceipts(block, [Build.A.Receipt.WithLogs(CreateLogs(block)).TestObject]))];
            await storage.AddReceiptsAsync(storage.Aggregate(batch, isBackwardSync, null), null);
            await storage.CompactAsync(mergeIterations: 1);
        }

        static LogEntry[] CreateLogs(int block)
        {
            List<LogEntry> logs = [];
            foreach ((Address address, List<int> blocks) in LogIndexRanges.Address)
            {
                if (blocks.Contains(block))
                    logs.Add(Build.A.LogEntry.WithAddress(address).TestObject);
            }

            for (int topicIndex = 0; topicIndex < LogIndexRanges.Topic.Length; topicIndex++)
            {
                foreach ((Hash256 topic, List<int> blocks) in LogIndexRanges.Topic[topicIndex])
                {
                    if (!blocks.Contains(block)) continue;
                    Hash256[] topics = [.. Enumerable.Repeat(Keccak.Zero, topicIndex), topic];
                    logs.Add(Build.A.LogEntry.WithAddress(TestItem.AddressF).WithTopics(topics).TestObject);
                }
            }

            return [.. logs];
        }
    }

    [TestCaseSource(nameof(FilterTestData))]
    public void FilterEnumerator_Dispose(string name, LogFilter filter, List<int> _)
    {
        int[] blockNumbers = [1, 2, 3, 4, 5];
        List<IEnumerator<int>> enumerators = [];

        ILogIndexStorage storage = Substitute.For<ILogIndexStorage>();
        storage.GetEnumerator(Arg.Any<Address>(), Arg.Any<int>(), Arg.Any<int>()).Returns(_ => MockEnumerator());
        storage.GetEnumerator(Arg.Any<int>(), Arg.Any<Hash256>(), Arg.Any<int>(), Arg.Any<int>()).Returns(_ => MockEnumerator());

        storage.EnumerateBlockNumbersFor(filter, FromBlock, ToBlock).ForEach(_ => { });

        enumerators.ForEach(static enumerator => enumerator.Received(1).Dispose());

        IEnumerator<int> MockEnumerator()
        {
            IEnumerator<int>? enumerator = Substitute.ForPartsOf<EnumeratorWrapper>(blockNumbers);
            enumerators.Add(enumerator);
            return enumerator;
        }
    }

    public static IEnumerable FilterTestData
    {
        get
        {
            yield return new TestCaseData(
                "AddressA", // name

                BuildFilter() // filter
                    .WithAddress(TestItem.AddressA)
                    .Build(),

                LogIndexRanges[TestItem.AddressA] // expected range
            );

            yield return new TestCaseData(
                "AddressA or AddressA",

                BuildFilter()
                    .WithAddresses(TestItem.AddressA, TestItem.AddressA)
                    .Build(),

                LogIndexRanges[TestItem.AddressA]
            );

            yield return new TestCaseData(
                "AddressA or AddressB",

                BuildFilter()
                    .WithAddresses(TestItem.AddressA, TestItem.AddressB)
                    .Build(),

                LogIndexRanges[TestItem.AddressA].Union(LogIndexRanges[TestItem.AddressB])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "AddressA or AddressB or AddressC",

                BuildFilter()
                    .WithAddresses(TestItem.AddressA, TestItem.AddressB, TestItem.AddressC)
                    .Build(),

                LogIndexRanges[TestItem.AddressA].Union(LogIndexRanges[TestItem.AddressB]).Union(LogIndexRanges[TestItem.AddressC])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "AddressA or AddressB or AddressC or AddressD or AddressE",

                BuildFilter()
                    .WithAddresses(TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD, TestItem.AddressE)
                    .Build(),

                LogIndexRanges[TestItem.AddressA].Union(LogIndexRanges[TestItem.AddressB]).Union(LogIndexRanges[TestItem.AddressC])
                    .Union(LogIndexRanges[TestItem.AddressD]).Union(LogIndexRanges[TestItem.AddressE])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "TopicA",

                BuildFilter()
                    .WithTopicExpressions(
                        TestTopicExpressions.Specific(TestItem.KeccakA)
                    ).Build(),

                LogIndexRanges[0, TestItem.KeccakA]
            );

            yield return new TestCaseData(
                "TopicA or TopicA",

                BuildFilter()
                    .WithTopicExpressions(
                        TestTopicExpressions.Or(TestItem.KeccakA, TestItem.KeccakA)
                    ).Build(),

                LogIndexRanges[0, TestItem.KeccakA]
            );

            yield return new TestCaseData(
                "TopicA or TopicB",

                BuildFilter()
                    .WithTopicExpressions(
                        TestTopicExpressions.Or(TestItem.KeccakA, TestItem.KeccakB)
                    ).Build(),

                LogIndexRanges[0, TestItem.KeccakA].Union(LogIndexRanges[0, TestItem.KeccakB])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "TopicA or TopicB or TopicC",

                BuildFilter()
                    .WithTopicExpressions(
                        TestTopicExpressions.Or(TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC)
                    ).Build(),

                LogIndexRanges[0, TestItem.KeccakA].Union(LogIndexRanges[0, TestItem.KeccakB]).Union(LogIndexRanges[0, TestItem.KeccakC])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "TopicA, TopicB",

                BuildFilter()
                    .WithTopicExpressions(
                        TestTopicExpressions.Specific(TestItem.KeccakA),
                        TestTopicExpressions.Specific(TestItem.KeccakB)
                    ).Build(),

                LogIndexRanges[0, TestItem.KeccakA]
                    .Intersect(LogIndexRanges[1, TestItem.KeccakB])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "TopicA, -, TopicA",

                BuildFilter()
                    .WithTopicExpressions(
                        TestTopicExpressions.Specific(TestItem.KeccakA),
                        TestTopicExpressions.Any,
                        TestTopicExpressions.Specific(TestItem.KeccakA)
                    ).Build(),

                LogIndexRanges[0, TestItem.KeccakA]
                    .Intersect(LogIndexRanges[2, TestItem.KeccakA])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "TopicA, -, TopicB or TopicC",

                BuildFilter()
                    .WithTopicExpressions(
                        TestTopicExpressions.Specific(TestItem.KeccakA),
                        TestTopicExpressions.Any,
                        TestTopicExpressions.Or(TestItem.KeccakB, TestItem.KeccakC)
                    ).Build(),
                LogIndexRanges[0, TestItem.KeccakA]
                    .Intersect(LogIndexRanges[2, TestItem.KeccakB].Union(LogIndexRanges[2, TestItem.KeccakC]))
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "AddressA | TopicA or TopicB, TopicC",

                BuildFilter()
                    .WithAddress(TestItem.AddressA)
                    .WithTopicExpressions(
                        TestTopicExpressions.Or(TestItem.KeccakA, TestItem.KeccakB),
                        TestTopicExpressions.Specific(TestItem.KeccakC)
                    ).Build(),

                LogIndexRanges[0, TestItem.KeccakA].Union(LogIndexRanges[0, TestItem.KeccakB])
                    .Intersect(LogIndexRanges[1, TestItem.KeccakC])
                    .Intersect(LogIndexRanges[TestItem.AddressA])
                    .Distinct().Order().ToList()
            );

            yield return new TestCaseData(
                "AddressA or AddressB | TopicA or TopicB, -, TopicC, TopicD or TopicE",

                BuildFilter()
                    .WithAddresses(TestItem.AddressA, TestItem.AddressB)
                    .WithTopicExpressions(
                        TestTopicExpressions.Or(TestItem.KeccakA, TestItem.KeccakB),
                        TestTopicExpressions.Any,
                        TestTopicExpressions.Specific(TestItem.KeccakC),
                        TestTopicExpressions.Or(TestItem.KeccakD, TestItem.KeccakE)
                    ).Build(),

                LogIndexRanges[TestItem.AddressA].Union(LogIndexRanges[TestItem.AddressB])
                    .Intersect(LogIndexRanges[0, TestItem.KeccakA].Union(LogIndexRanges[0, TestItem.KeccakB]))
                    .Intersect(LogIndexRanges[2, TestItem.KeccakC])
                    .Intersect(LogIndexRanges[3, TestItem.KeccakD].Union(LogIndexRanges[3, TestItem.KeccakE]))
                    .Distinct().Order().ToList()
            );
        }
    }

    private static int[] RandomAscending(Random random, int count, int maxDelta)
    {
        int[] result = new int[count];

        for (int i = 0; i < result.Length; i++)
        {
            int min = i > 0 ? result[i - 1] : -1;
            result[i] = random.Next(min + 1, min + 1 + maxDelta);
        }

        return result;
    }

    private static List<IEnumerator<int>> ToEnumerators(int[][] sequences) =>
        sequences.Select(static s => (IEnumerator<int>)s.ToList().GetEnumerator()).ToList();

    private static void VerifyEnumerator<T>(int[] s1, int[] s2, int[] ex)
        where T : IEnumerator<int>
    {
        using T plain = (T)Activator.CreateInstance(
            typeof(T),
            s1.Cast<int>().GetEnumerator(),
            s2.Cast<int>().GetEnumerator()
        )!;

        using T seekable = (T)Activator.CreateInstance(
            typeof(T),
            new SeekableEnumeratorWrapper(s1),
            new SeekableEnumeratorWrapper(s2)
        )!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(EnumerateOnce(plain), Is.EqualTo(ex));
            Assert.That(EnumerateOnce(seekable), Is.EqualTo(ex));
        }
    }

    private static IEnumerable<int> EnumerateOnce(IEnumerator<int> enumerator)
    {
        while (enumerator.MoveNext())
            yield return enumerator.Current;
    }

    private const ulong FromBlock = 0;
    private const ulong ToBlock = 99;

    private static readonly Ranges LogIndexRanges = GenerateLogIndexRanges();

    private static Ranges GenerateLogIndexRanges()
    {
        Random random = new(42);

        Dictionary<Address, List<int>> addressRanges = [];
        foreach (Address address in new[] { TestItem.AddressA, TestItem.AddressB, TestItem.AddressC, TestItem.AddressD, TestItem.AddressE })
        {
            List<int> range = Enumerable.Range((int)FromBlock, (int)(ToBlock + 1)).Where(_ => random.NextDouble() < 0.3).ToList();
            addressRanges.Add(address, range);
        }

        Dictionary<Hash256, List<int>>[] topicRanges = Enumerable
            .Range(0, LogIndexStorage.MaxTopics)
            .Select(_ => new Dictionary<Hash256, List<int>>()).ToArray();

        foreach (Dictionary<Hash256, List<int>> ranges in topicRanges)
        {
            foreach (Hash256 topic in new[] { TestItem.KeccakA, TestItem.KeccakB, TestItem.KeccakC, TestItem.KeccakD, TestItem.KeccakE })
            {
                List<int> range = Enumerable.Range((int)FromBlock, (int)(ToBlock + 1)).Where(_ => random.NextDouble() < 0.2).ToList();
                ranges.Add(topic, range);
            }
        }

        return new(addressRanges, topicRanges);
    }

    private static FilterBuilder BuildFilter() => FilterBuilder.New()
        .FromBlock(FromBlock)
        .ToBlock(ToBlock);
}
