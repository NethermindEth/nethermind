// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Frozen;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Ethereum.Test.Base;
using Nethermind.Core;
using Nethermind.Core.Test;
using NUnit.Framework;

// Bound concurrent execution while fixture conversion and test bodies hold large object graphs.
[assembly: LevelOfParallelism(4)]

namespace Ethereum.Blockchain.Pyspec.Test;

// Common base for pyspec blockchain fixtures. `heavy` toggles the skip policy:
// false (default) = skip only in CI on non-Linux-x64 (allows local macOS/Win runs);
// true            = also honor TEST_SKIP_HEAVY=1 for engine/sync/Amsterdam variants.
// Each derived class declares its own [TestCaseSource(nameof(LoadTests))] Test body because
// NUnit resolves the source on the test method's declaring type and rejects non-static sources.
[TestFixture]
[Parallelizable(ParallelScope.All)]
public abstract class PyspecBlockchainFixtureBase(bool parallel, bool batchRead, bool heavy) : BlockchainTestBase
{
    protected override bool? ParallelExecutionOverride => parallel;
    protected override bool? ParallelExecutionBatchReadOverride => batchRead;

    [SetUp]
    public void SkipUnsupportedRunners()
    {
        if (heavy) CiRunnerGuard.SkipIfNotLinuxX64();
        else CiRunnerGuard.SkipIfNotLinuxX64Ci();
    }
}

// Standard pre/post-merge blockchain tests. Fixture dir derived from class name (strip "BlockchainTests").
public abstract class PyspecBlockchainTestFixture<TSelf>() : PyspecBlockchainFixtureBase(parallel: false, batchRead: false, heavy: false)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadTest<BlockchainTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<BlockchainTest, TSelf>("blockchain_tests", "BlockchainTests");
}

// Heavy/Linux-x64-only blockchain fixtures: engine payloads, sync-mode payloads, and the
// EIP-7928 (Amsterdam) parallel-BAL / batch-read prewarm matrix.
public abstract class PyspecLinuxX64BlockchainFixture(bool parallel, bool batchRead) : PyspecBlockchainFixtureBase(parallel, batchRead, heavy: true);

// Engine-payload variant. Linux x64 only - heavy job-time budget.
public abstract class PyspecEngineBlockchainTestFixture<TSelf>() : PyspecLinuxX64BlockchainFixture(parallel: false, batchRead: false)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadTest<BlockchainTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<BlockchainTest, TSelf>("blockchain_tests_engine", "EngineBlockchainTests");
}

// Sync fixtures share the engine-payload format and additionally ship a `syncPayload` field
// exercising sync-mode validation; we run the engine payload through the standard harness
// here and leave the sync-specific payload for a follow-up.
public abstract class PyspecSyncBlockchainTestFixture<TSelf>() : PyspecLinuxX64BlockchainFixture(parallel: false, batchRead: false)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadTest<BlockchainTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<BlockchainTest, TSelf>("blockchain_tests_sync", "SyncBlockchainTests");
}

// Engine X fixtures: one case per pre-allocation group, whose tests run in turn on one client. Linux x64 only.
public abstract class PyspecEngineXBlockchainTestFixture<TSelf>() : PyspecLinuxX64BlockchainFixture(parallel: false, batchRead: false)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(EngineXGroup group)
    {
        List<string> failures = [];
        // Tests are parsed as the group runs them, so a large group never holds all of its payloads at once.
        using IEnumerator<BlockchainTest> tests = LoadGroupTests(group, failures).GetEnumerator();
        if (tests.MoveNext())
        {
            foreach (EthereumTestResult result in await RunEngineXGroup(EngineXFixtures.CreateGroupTest(group, tests.Current), Remaining(tests)))
            {
                if (!result.Pass)
                    failures.Add($"{result.Name}: {result.LoadFailure ?? result.Error}");
            }
        }

        Assert.That(failures, Is.Empty);
    }

    private static IEnumerable<BlockchainTest> LoadGroupTests(EngineXGroup group, List<string> failures)
    {
        foreach (EthereumTest test in group.Tests.SelectMany(EngineXFixtures.LoadTests))
        {
            if (test is BlockchainTest blockchainTest)
                yield return blockchainTest;
            else
                failures.Add($"{test.Name}: {test.LoadFailure}");
        }
    }

    private static IEnumerable<BlockchainTest> Remaining(IEnumerator<BlockchainTest> tests)
    {
        do
            yield return tests.Current;
        while (tests.MoveNext());
    }

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadEngineXCases($"fixtures/blockchain_tests_engine_x/for_{TestDirectoryHelper.GetDirectoryByConvention<TSelf>("EngineXBlockchainTests")}");
}

// Engine reorg fixtures: a payload DAG driven by a branching script of Engine API and JSON-RPC steps.
public abstract class PyspecEngineReorgBlockchainTestFixture<TSelf>() : PyspecLinuxX64BlockchainFixture(parallel: false, batchRead: false)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunEngineReorgTest(PyspecLoader.LoadTest<EngineReorgTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<EngineReorgTest, TSelf>("blockchain_tests_engine_reorg", "EngineReorgBlockchainTests");
}

// Bogota engine-payload fixtures ship in their own release archive, hence the override below.
public abstract class PyspecBogotaEngineBlockchainTestFixture() : PyspecLinuxX64BlockchainFixture(parallel: false, batchRead: false)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadTest<BlockchainTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        LoadFocilTests();

    private static IEnumerable<TestCaseData> LoadFocilTests()
    {
        return PyspecLoader.LoadCases<BlockchainTest>(
            new LoadPyspecTestsStrategy
            {
                ArchiveVersion = Constants.FOCIL_ARCHIVE_VERSION,
                ArchiveName = Constants.FOCIL_ARCHIVE_NAME,
            },
            "fixtures/blockchain_tests_engine/for_bogota",
            new Dictionary<string, string> { ["Bogota"] = "Eip7805Prototype" }.ToFrozenDictionary());
    }
}

// Loads only `for_amsterdam` because parallel-BAL execution is gated on EIP-7928.
public abstract class PyspecAmsterdamBlockchainTestFixture(bool parallel, bool batchRead) : PyspecLinuxX64BlockchainFixture(parallel, batchRead)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadTest<BlockchainTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<BlockchainTest>(new LoadPyspecTestsStrategy(), "fixtures/blockchain_tests/for_amsterdam");
}

// Engine-payload variant of the Amsterdam fixture; loads from `for_amsterdam` engine tree.
public abstract class PyspecAmsterdamEngineBlockchainTestFixture(bool parallel, bool batchRead) : PyspecLinuxX64BlockchainFixture(parallel, batchRead)
{
    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadTest<BlockchainTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<BlockchainTest>(new LoadPyspecTestsStrategy(), "fixtures/blockchain_tests_engine/for_amsterdam");
}

[TestFixture]
[Parallelizable(ParallelScope.All)]
public abstract class PyspecStateTestFixture<TSelf> : GeneralStateTestBase
{
    [SetUp]
    public void SkipInCiOnUnsupportedRunners() => CiRunnerGuard.SkipIfNotLinuxX64Ci();

    [TestCaseSource(nameof(LoadTests))]
    public async Task Test(PyspecTestRef testRef) => Assert.That((await RunTest(PyspecLoader.LoadTest<GeneralStateTest>(testRef))).Pass, Is.True);

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<GeneralStateTest, TSelf>("state_tests", "StateTests");
}

// Tx-validation fixtures: decode raw txbytes, run TxValidator, compare against per-fork expected exception.
[TestFixture]
[Parallelizable(ParallelScope.All)]
public abstract class PyspecTransactionTestFixture<TSelf> : TransactionTestBase
{
    [SetUp]
    public void SkipInCiOnUnsupportedRunners() => CiRunnerGuard.SkipIfNotLinuxX64Ci();

    [TestCaseSource(nameof(LoadTests))]
    public void Test(PyspecTestRef testRef)
    {
        Result result = RunTest(PyspecLoader.LoadTest<TransactionTest>(testRef));
        Assert.That((bool)result, Is.True, result.Error);
    }

    public static IEnumerable<TestCaseData> LoadTests() =>
        PyspecLoader.LoadCases<TransactionTest, TSelf>("transaction_tests", "TransactionTests");
}

/// <summary>
/// NUnit-retained handle to a single fixture case. The full test object is materialized
/// on demand inside the test body via <see cref="PyspecLoader.LoadTest{T}"/>, so discovery
/// only retains these small handles instead of every parsed fixture for the whole run.
/// </summary>
#nullable enable
public sealed record PyspecTestRef(string File, long Offset, int Length, int Index, TestType TestType, FrozenDictionary<string, string>? ForkAliases = null);
#nullable restore

/// <summary>
/// NUnit-retained handle to a single zkEVM stateless case (one block of one fixture).
/// </summary>
public sealed record PyspecStatelessRef(string File, long Offset, int Length, int Index, int BlockIndex);

internal static class PyspecLoader
{
    private static readonly ConcurrentDictionary<DiscoveryKey, Lazy<IReadOnlyList<RefEntry>>> s_refsCache = new();
    private static readonly ConcurrentDictionary<string, Lazy<IReadOnlyList<StatelessEntry>>> s_statelessCache = new();

    // Bounded parallel expansion over fixture files, concatenated in file order so chunking
    // and test names match a sequential pass. Parallelism is capped well below ProcessorCount:
    // each in-flight file transiently holds its raw JSON plus the expanded object graph, and
    // single fixture files reach hundreds of megabytes.
    private static readonly int s_discoveryParallelism = Math.Max(1, Math.Min(4, Environment.ProcessorCount));

    private sealed record RefEntry(PyspecTestRef Ref, string Name, string Category);
    private sealed record StatelessEntry(PyspecStatelessRef Ref, string DisplayName);
#nullable enable
    private readonly record struct DiscoveryKey(string? ArchiveVersion, string? ArchiveName, string TestsDir, string? TestType, FrozenDictionary<string, string> Aliases);
#nullable restore

    public static IEnumerable<TestCaseData> LoadCases<T, TSelf>(string root, string suffix) where T : EthereumTest =>
        LoadCases<T>(new LoadPyspecTestsStrategy(),
            $"fixtures/{root}/for_{TestDirectoryHelper.GetDirectoryByConvention<TSelf>(suffix)}");

    public static IEnumerable<TestCaseData> LoadCases<T>(LoadPyspecTestsStrategy strategy, string testsDir, FrozenDictionary<string, string>? forkAliases = null) where T : EthereumTest
    {
        int index = 0;
        foreach (RefEntry entry in TestChunkFilter.FilterByChunk(GetRefs<T>(strategy, testsDir, forkAliases)))
        {
            yield return new TestCaseData(entry.Ref).SetName(GetTestCaseName(entry.Name, entry.Category, index++));
        }
    }

    /// <summary>
    /// Materializes the fixture case referenced by <paramref name="testRef"/> from its
    /// top-level JSON property. The converted object is released after the test finishes.
    /// </summary>
    public static T LoadTest<T>(PyspecTestRef testRef) where T : EthereumTest
    {
        if (testRef.Length == 0)
        {
            ThrowIfFileFails(testRef.File, testRef.TestType);
            throw new InvalidDataException($"Pyspec fixture '{testRef.File}' could not be loaded during discovery.");
        }

        try
        {
            using FileStream stream = File.OpenRead(testRef.File);
            stream.Seek(testRef.Offset, SeekOrigin.Begin);
            byte[] property = new byte[testRef.Length];
            stream.ReadExactly(property);
            List<T> tests = ConvertProperty<T>(testRef.File, Path.GetDirectoryName(testRef.File) ?? string.Empty, testRef.TestType, property, testRef.ForkAliases ?? FrozenDictionary<string, string>.Empty);
            if ((uint)testRef.Index >= (uint)tests.Count)
                throw new InvalidOperationException($"Pyspec fixture '{testRef.File}' property holds {tests.Count} tests but case #{testRef.Index} was requested.");
            T result = tests[testRef.Index];
            return result;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            // A changed file can invalidate a saved byte range; re-read only on failure to report the fixture's load error.
            ThrowIfFileFails(testRef.File, testRef.TestType);
            throw new InvalidDataException($"Pyspec fixture '{testRef.File}': {e}", e);
        }
    }

    /// <summary>Yields a case per <c>blockchain_tests_engine_x</c> pre-allocation group of <paramref name="testsDir"/>.</summary>
    /// <exception cref="InvalidDataException">A fixture file cannot be indexed or names a missing group.</exception>
    public static IEnumerable<TestCaseData> LoadEngineXCases(string testsDir)
    {
        string rootDir = new LoadPyspecTestsStrategy().ResolveTestsRoot(testsDir);
        if (!Directory.Exists(rootDir))
            yield break;

        (List<EngineXGroup> groups, List<FailedToLoadTest> failures) =
            EngineXFixtures.Index(LoadPyspecTestsStrategy.EnumerateTestFiles(rootDir).Select(static entry => entry.File));
        if (failures.Count > 0)
            throw new InvalidDataException(string.Join(Environment.NewLine, failures.Select(static failure => $"{failure.Name}: {failure.LoadFailure}")));

        foreach (EngineXGroup group in TestChunkFilter.FilterByChunk(groups))
        {
            yield return new TestCaseData(group).SetName($"{group.PreHash}_{group.Tests.Count}_tests");
        }
    }

    public static IEnumerable<TestCaseData> LoadZkEvmStatelessCases(LoadPyspecTestsStrategy strategy, string testsDir)
    {
        foreach (StatelessEntry entry in TestChunkFilter.FilterByChunk(GetStatelessRefs(strategy, testsDir)))
        {
            yield return new TestCaseData(entry.Ref).SetName(entry.DisplayName);
        }
    }

    public static (string InputBytes, string OutputBytes) LoadZkEvmStatelessBytes(PyspecStatelessRef statelessRef)
    {
        BlockchainTest test = LoadTest<BlockchainTest>(new PyspecTestRef(statelessRef.File, statelessRef.Offset, statelessRef.Length, statelessRef.Index, TestType.Blockchain));
        if (test.Blocks is not { Length: > 0 } blocks || (uint)statelessRef.BlockIndex >= (uint)blocks.Length)
            throw new InvalidOperationException($"Pyspec fixture '{statelessRef.File}' case #{statelessRef.Index} has no block #{statelessRef.BlockIndex}.");
        TestBlockJson block = blocks[statelessRef.BlockIndex];
        if (block.StatelessInputBytes is null || block.StatelessOutputBytes is null)
            throw new InvalidDataException($"Incomplete stateless fixture data in {test.Name}, block {statelessRef.BlockIndex}.");
        return (block.StatelessInputBytes, block.StatelessOutputBytes);
    }

    public static BlockchainTest LoadZkEvmTest(PyspecTestRef testRef) =>
        ZkEvmFixtures.ZkEvmMutatedWitnessIndex.StampMutatedBlocks([LoadTest<BlockchainTest>(testRef)]).First();

    private static IReadOnlyList<RefEntry> GetRefs<T>(LoadPyspecTestsStrategy strategy, string testsDir, FrozenDictionary<string, string>? forkAliases = null) where T : EthereumTest
    {
        FrozenDictionary<string, string> aliases = forkAliases ?? ForkAliases.Capture();
        DiscoveryKey key = new(strategy.ArchiveVersion, strategy.ArchiveName, testsDir, typeof(T).FullName, aliases);
        return s_refsCache.GetOrAdd(key, _ => new(() => BuildRefs<T>(strategy, testsDir, aliases), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    // One pass over the fixture set: parse each file, record a small handle per case,
    // then drop the parsed objects. Only the handles are retained, so discovery holds
    // megabytes instead of the whole parsed set, and fixture variants sharing a
    // directory share the cached result.
    private static IReadOnlyList<RefEntry> BuildRefs<T>(LoadPyspecTestsStrategy strategy, string testsDir, FrozenDictionary<string, string> aliases) where T : EthereumTest
    {
        string rootDir = strategy.ResolveTestsRoot(testsDir);
        if (!Directory.Exists(rootDir))
            return [];

        TestType testType = LoadPyspecTestsStrategy.GetTestType(testsDir);
        return ExpandFiles(rootDir, testType, (file, directory, type) =>
        {
            if (!TryLoadSlicedTests<T>(file, directory, type, aliases, out List<SlicedTest<T>> tests))
                return [new RefEntry(new PyspecTestRef(file, 0, 0, 0, type), UnloadableCaseName(rootDir, file), string.Empty)];

            List<RefEntry> refs = [];
            foreach (SlicedTest<T> sliced in tests)
            {
                T test = sliced.Test;
                string name = test.Name ?? test.ToString() ?? test.GetType().Name;
                refs.Add(new RefEntry(new PyspecTestRef(file, sliced.Offset, sliced.Length, sliced.Index, type, aliases), name, test.Category ?? string.Empty));
            }

            return refs;
        });
    }

    private static IReadOnlyList<StatelessEntry> GetStatelessRefs(LoadPyspecTestsStrategy strategy, string testsDir)
    {
        string key = $"{strategy.ArchiveVersion}\0{strategy.ArchiveName}\0{testsDir}\0stateless";
        return s_statelessCache.GetOrAdd(key, _ => new(() => BuildStatelessRefs(strategy, testsDir), LazyThreadSafetyMode.ExecutionAndPublication)).Value;
    }

    private static IReadOnlyList<StatelessEntry> BuildStatelessRefs(LoadPyspecTestsStrategy strategy, string testsDir)
    {
        string rootDir = strategy.ResolveTestsRoot(testsDir);
        if (!Directory.Exists(rootDir))
            return [];

        TestType testType = LoadPyspecTestsStrategy.GetTestType(testsDir);
        return ExpandFiles(rootDir, testType, (file, directory, type) =>
        {
            if (!TryLoadSlicedTests<BlockchainTest>(file, directory, type, FrozenDictionary<string, string>.Empty, out List<SlicedTest<BlockchainTest>> tests))
                return [new StatelessEntry(new PyspecStatelessRef(file, 0, 0, 0, 0), UnloadableCaseName(rootDir, file))];

            List<StatelessEntry> refs = [];
            foreach (SlicedTest<BlockchainTest> sliced in tests)
            {
                BlockchainTest test = sliced.Test;
                if (test.Blocks is { Length: > 0 } blocks)
                {
                    for (int i = 0; i < blocks.Length; i++)
                    {
                        TestBlockJson block = blocks[i];
                        if (block.StatelessInputBytes is null && block.StatelessOutputBytes is null)
                            continue;
                        if (block.StatelessInputBytes is null || block.StatelessOutputBytes is null)
                            throw new InvalidDataException($"Incomplete stateless fixture data in {test.Name}, block {i}.");
                        refs.Add(new StatelessEntry(new PyspecStatelessRef(file, sliced.Offset, sliced.Length, sliced.Index, i), $"{test.Name}_stateless_block_{i}"));
                    }
                }
            }

            return refs;
        });
    }

    private static List<TOut> ExpandFiles<TOut>(string rootDir, TestType testType, Func<string, string, TestType, List<TOut>> expandFile)
    {
        List<(string File, string Directory)> files = [.. LoadPyspecTestsStrategy.EnumerateTestFiles(rootDir)];
        if (files.Count == 0)
            return [];
        if (files.Count == 1)
            return expandFile(files[0].File, files[0].Directory, testType);

        List<TOut>[] perFile = new List<TOut>[files.Count];
        ExceptionDispatchInfo[] failures = new ExceptionDispatchInfo[files.Count];
        Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = s_discoveryParallelism }, i =>
        {
            try
            {
                perFile[i] = expandFile(files[i].File, files[i].Directory, testType);
            }
            catch (Exception e)
            {
                perFile[i] = [];
                failures[i] = ExceptionDispatchInfo.Capture(e);
            }
        });

        for (int i = 0; i < failures.Length; i++)
            failures[i]?.Throw();

        List<TOut> result = [];
        foreach (List<TOut> list in perFile)
            result.AddRange(list);
        return result;
    }

    // Re-reads the whole file only to surface FileTestsSource's original load error.
    private static void ThrowIfFileFails(string file, TestType testType)
    {
        foreach (EthereumTest test in new FileTestsSource(file).LoadTests(testType))
        {
            if (test is FailedToLoadTest failed)
                throw new InvalidDataException($"Pyspec fixture '{file}': {failed.LoadFailure}");
        }
    }

    private sealed record SlicedTest<T>(T Test, long Offset, int Length, int Index) where T : EthereumTest;

    private static bool TryLoadSlicedTests<T>(string file, string directory, TestType testType, FrozenDictionary<string, string> aliases, out List<SlicedTest<T>> tests) where T : EthereumTest
    {
        tests = [];
        if (Path.GetFileName(file).StartsWith('.'))
            return true;

        try
        {
            byte[] json = File.ReadAllBytes(file);
            Utf8JsonReader reader = new(json);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
                throw new JsonException("Expected a fixture object.");

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                long offset = reader.TokenStartIndex;
                if (!reader.Read())
                    throw new JsonException("Missing fixture value.");
                reader.Skip();
                int length = checked((int)(reader.BytesConsumed - offset));
                List<T> propertyTests = ConvertProperty<T>(file, directory, testType, json.AsSpan((int)offset, length), aliases);
                for (int index = 0; index < propertyTests.Count; index++)
                    tests.Add(new SlicedTest<T>(propertyTests[index], offset, length, index));
            }

            if (reader.TokenType != JsonTokenType.EndObject || reader.Read())
                throw new JsonException("Invalid fixture object.");
            return true;
        }
        catch (Exception)
        {
            tests = [];
            return false;
        }
    }

    // Same per-file pipeline as TestLoadStrategy.LoadTestsFromDirectories: parse, apply
    // fixture exclusions (inside FileTestsSource), then default the category to the directory.
    private static List<T> ConvertProperty<T>(string file, string directory, TestType testType, ReadOnlySpan<byte> property, FrozenDictionary<string, string> aliases) where T : EthereumTest
    {
        byte[] json = new byte[property.Length + 2];
        json[0] = (byte)'{';
        property.CopyTo(json.AsSpan(1));
        json[^1] = (byte)'}';

        List<T> tests = [];
        foreach (EthereumTest test in new FileTestsSource(file).LoadTests(json, testType, aliases))
        {
            if (test is T typed)
            {
                typed.Category ??= directory;
                tests.Add(typed);
            }
        }
        return tests;
    }

    private static string UnloadableCaseName(string rootDir, string file) =>
        $"{Path.GetRelativePath(rootDir, file).Replace('\\', '/')}_failed_to_load";

    private static string GetTestCaseName(string name, string category, int index) =>
        string.IsNullOrEmpty(category) ? $"{name}#{index}" : $"{category}/{name}#{index}";
}

// Skips heavy tests in CI on runners that are too slow or running variant builds.
// Local runs always execute. Set TEST_SKIP_HEAVY=1 in CI for checked/no-intrinsics variants.
internal static class CiRunnerGuard
{
    private static readonly bool s_isCi = IsCi();
    private static readonly bool s_isLinuxX64 = OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    private static readonly bool s_skipHeavy = Environment.GetEnvironmentVariable("TEST_SKIP_HEAVY") == "1";

    public static void SkipIfNotLinuxX64Ci()
    {
        if (s_isCi && !s_isLinuxX64)
            Assert.Ignore("Skipped in CI - Pyspec generated fixture shards only run on Linux x64 runners");
    }

    public static void SkipIfNotLinuxX64()
    {
        if (s_isCi && s_skipHeavy)
            Assert.Ignore("Skipped - TEST_SKIP_HEAVY is set");
        if (s_isCi && !s_isLinuxX64)
            Assert.Ignore("Skipped in CI - engine/Amsterdam tests only run on Linux x64");
    }

    private static bool IsCi() =>
        string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);
}
