// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Linq;
using Nethermind.Core.Test;
using NUnit.Framework;
using NUnit.Framework.Internal;

namespace Ethereum.Basic.Test;

[NonParallelizable]
public class TestChunkFilterTests
{
    private string _testChunk = null!;

    [SetUp]
    public void SetUp() =>
        _testChunk = Environment.GetEnvironmentVariable("TEST_CHUNK")!;

    [TearDown]
    public void TearDown() =>
        Environment.SetEnvironmentVariable("TEST_CHUNK", _testChunk);

    [Test]
    public void FilterByChunk_IsLazy()
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", "2of3");
        int enumeratedCount = 0;

        IEnumerable<int> filtered = TestChunkFilter.FilterByChunk(CountedRange(9, () => enumeratedCount++));

        Assert.That(enumeratedCount, Is.Zero);

        List<int> result = [];
        foreach (int value in filtered)
        {
            result.Add(value);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result, Is.EqualTo(new[] { 1, 4, 7 }));
            Assert.That(enumeratedCount, Is.EqualTo(9));
        }
    }

    [TestCase("1of3", new[] { 0, 3, 6 })]
    [TestCase("2of3", new[] { 1, 4, 7 })]
    [TestCase("3of3", new[] { 2, 5, 8 })]
    [TestCase(null, new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 })]
    [TestCase("", new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8 })]
    public void FilterByChunk_WithExplicitChunk_IgnoresEnvironment(string? chunk, int[] expected)
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", "1of9");

        Assert.That(TestChunkFilter.FilterByChunk(Enumerable.Range(0, 9), chunk), Is.EqualTo(expected));
    }

    [Test]
    public void FilterByChunk_WithInvalidExplicitChunk_Throws([Values("8of3", "0of3", "garbage")] string chunk) =>
        Assert.Throws<ArgumentException>(() => TestChunkFilter.FilterByChunk(Enumerable.Range(0, 9), chunk));

    [Test]
    public void ShouldRunInChunk_WithoutTestChunkSet_ReturnsTrueForEverything()
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", null);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(TestChunkFilter.ShouldRunInChunk(""), Is.True);
            Assert.That(TestChunkFilter.ShouldRunInChunk("Some.Test.FullName"), Is.True);
            Assert.That(TestChunkFilter.ShouldRunInChunk("Another.Test"), Is.True);
        }
    }

    [Test]
    public void ShouldRunInChunk_PartitionsTestsAcrossAllChunksWithoutGapsOrOverlap()
    {
        const int chunkTotal = 4;
        const int testCount = 1000;
        int[] runsPerChunk = new int[chunkTotal];

        for (int chunkIndex = 1; chunkIndex <= chunkTotal; chunkIndex++)
        {
            Environment.SetEnvironmentVariable("TEST_CHUNK", $"{chunkIndex}of{chunkTotal}");
            for (int testIndex = 0; testIndex < testCount; testIndex++)
            {
                if (TestChunkFilter.ShouldRunInChunk($"Nethermind.Tests.Fixture.Method({testIndex})"))
                {
                    runsPerChunk[chunkIndex - 1]++;
                }
            }
        }

        Assert.That(runsPerChunk.Sum(), Is.EqualTo(testCount), "every test must be claimed by exactly one chunk");
        foreach (int count in runsPerChunk)
        {
            Assert.That(count, Is.GreaterThan(testCount / chunkTotal / 2), "partitioning should not collapse all tests into one chunk");
        }
    }

    [Test]
    public void ShouldRunInChunk_IsStableAcrossInvocations()
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", "2of5");
        const string name = "Nethermind.Synchronization.Test.FastSync.SomeTest.Bar(arg=42)";

        bool first = TestChunkFilter.ShouldRunInChunk(name);
        for (int i = 0; i < 100; i++)
        {
            Assert.That(TestChunkFilter.ShouldRunInChunk(name), Is.EqualTo(first));
        }
    }

    [Test]
    public void TryGetChunkConfig_RejectsInvalidFormat([Values("0of4", "5of4", "-1of4", "1of0", "1of-1", "badformat", "1of", "of4")] string invalid)
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", invalid);

        Assert.Throws<ArgumentException>(() => TestChunkFilter.TryGetChunkConfig());
    }

    [TestCase("1of1", 1, 1)]
    [TestCase("1of4", 1, 4)]
    [TestCase("4of4", 4, 4)]
    [TestCase("3of10", 3, 10)]
    public void TryGetChunkConfig_ParsesValidFormat(string env, int expectedIndex, int expectedTotal)
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", env);

        (int Index, int Total)? config = TestChunkFilter.TryGetChunkConfig();

        Assert.That(config, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(config!.Value.Index, Is.EqualTo(expectedIndex));
            Assert.That(config.Value.Total, Is.EqualTo(expectedTotal));
        }
    }

    [Test]
    public void TryGetChunkConfig_WhenUnset_ReturnsNull()
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", null);

        Assert.That(TestChunkFilter.TryGetChunkConfig(), Is.Null);
    }

    [Test]
    public void ChunkFilterAttribute_RemovesTestsOutsideChunkAndSuitesItEmpties()
    {
        Environment.SetEnvironmentVariable("TEST_CHUNK", "2of3");
        string[] names = [.. Enumerable.Range(0, 30).Select(static i => $"Nethermind.Tests.Fixture.Method({i})")];
        string outsideChunk = names.First(static name => !TestChunkFilter.ShouldRunInChunk(name));

        TestSuite root = new("Root");
        TestSuite fixture = new("Fixture");
        TestSuite emptiedFixture = new("EmptiedFixture");
        TestSuite fixtureWithoutTests = new("FixtureWithoutTests");
        foreach (string name in names)
        {
            fixture.Add(CreateTest(name));
        }
        emptiedFixture.Add(CreateTest(outsideChunk));
        root.Add(fixture);
        root.Add(emptiedFixture);
        root.Add(fixtureWithoutTests);

        new ChunkFilterAttribute().ApplyToTest(root);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(root.Tests, Is.EqualTo(new[] { fixture, fixtureWithoutTests }));
            Assert.That(fixture.Tests.Select(static test => test.FullName), Is.EqualTo(names.Where(TestChunkFilter.ShouldRunInChunk)));
        }

        static TestMethod CreateTest(string fullName) =>
            new(new MethodWrapper(typeof(TestChunkFilterTests), nameof(TryGetChunkConfig_WhenUnset_ReturnsNull))) { FullName = fullName };
    }

    private static IEnumerable<int> CountedRange(int count, Action onEnumerated)
    {
        for (int i = 0; i < count; i++)
        {
            onEnumerated();
            yield return i;
        }
    }
}
