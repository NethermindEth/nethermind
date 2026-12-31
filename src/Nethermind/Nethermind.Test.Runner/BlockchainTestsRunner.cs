// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Ethereum.Test.Base;
using Nethermind.Config;
using Nethermind.Core.Specs;
using Nethermind.Logging;
using Nethermind.Serialization.Json;

namespace Nethermind.Test.Runner;

public readonly record struct BlockchainTestsRunnerOptions(
    Regex? Filter = null,
    ulong ChainId = 0,
    bool Trace = false,
    bool TraceMemory = false,
    bool ExcludeStack = false,
    bool JsonOutput = false,
    bool SuppressOutput = false,
    bool? ParallelExecution = null,
    bool? ParallelExecutionBatchRead = null,
    bool WithholdBlockAccessLists = false,
    bool MatchExpectedExceptions = false,
    PreWarmMode? PreWarming = null,
    IBlockAccessListExecutionReport? BlockAccessListExecutionObserver = null,
    Func<bool, string?>? ProgressUpdateFactory = null);

public class BlockchainTestsRunner(in BlockchainTestsRunnerOptions options, ITestSourceLoader? testsSource = null) : BlockchainTestBase, IBlockchainTestRunner
{
    // Component logs write to stderr, which a traced run reserves for the JSONL trace.
    protected override ILogManager? ComponentLogManagerOverride =>
        _trace ? LimboLogs.Instance : _suppressOutput ? new TestLogManager(LogLevel.Error) : null;
    protected override bool? ParallelExecutionOverride => _parallelExecution;
    protected override bool? ParallelExecutionBatchReadOverride => _parallelExecutionBatchRead;
    protected override bool WithholdBlockAccessLists => _withholdBlockAccessLists;
    protected override PreWarmMode? PreWarmingOverride => _preWarming;
    protected override IBlockAccessListExecutionReport? BlockAccessListExecutionObserver => _blockAccessListExecutionObserver;
    // A rejection's reason is the consumer's to judge, from the client error each result reports, unless --match-exceptions asks for the reason check.
    protected override bool MatchExpectedExceptions => _matchExpectedExceptions;
    private readonly ConsoleColor _defaultColor = Console.ForegroundColor;
    private readonly ITestSourceLoader? _testsSource = testsSource;
    private static readonly IJsonSerializer _serializer = new EthereumJsonSerializer();
    // Compiled once by the caller and shared across the per-file runner instances.
    private readonly Regex? _filterRegex = options.Filter;
    private readonly ulong _chainId = options.ChainId;
    private readonly bool _trace = options.Trace;
    private readonly bool _traceMemory = options.TraceMemory;
    private readonly bool _excludeStack = options.ExcludeStack;
    private readonly bool _jsonOutput = options.JsonOutput;
    private readonly bool _suppressOutput = options.SuppressOutput;
    private readonly bool? _parallelExecution = options.ParallelExecution;
    private readonly bool? _parallelExecutionBatchRead = options.ParallelExecutionBatchRead;
    private readonly bool _withholdBlockAccessLists = options.WithholdBlockAccessLists;
    private readonly bool _matchExpectedExceptions = options.MatchExpectedExceptions;
    private readonly PreWarmMode? _preWarming = options.PreWarming;
    private readonly IBlockAccessListExecutionReport? _blockAccessListExecutionObserver = options.BlockAccessListExecutionObserver;
    private readonly Func<bool, string?>? _progressUpdateFactory = options.ProgressUpdateFactory;

    public BlockchainTestsRunner(ITestSourceLoader testsSource, in BlockchainTestsRunnerOptions options)
        : this(options, testsSource ?? throw new ArgumentNullException(nameof(testsSource)))
    {
    }

    /// <summary>
    /// Whether <see cref="RunTestsAsync"/> met a fixture file it could not load, which it reports on stderr and leaves out
    /// of the results, or <see cref="RunEngineXGroupAsync"/> met a test it could not load.
    /// </summary>
    internal bool LoadFailed { get; private set; }

    public async Task<IEnumerable<EthereumTestResult>> RunTestsAsync()
    {
        if (_testsSource is null)
            throw new InvalidOperationException("RunTestsAsync requires a test source; use the constructor that accepts ITestSourceLoader.");

        List<EthereumTestResult> testResults = [];
        IEnumerable<EthereumTest> tests = _testsSource.LoadTests<EthereumTest>();
        foreach (EthereumTest loadedTest in tests)
        {
            EthereumTestResult? result = await ExecuteTestAsync(loadedTest);
            if (result is null)
                continue;

            // Short names repeat across modules, so each result is reported under its fixture's full key.
            if (loadedTest is BlockchainTest { FixtureId: not null } blockchainTest)
                result.Name = blockchainTest.FixtureId;

            testResults.Add(result);
            ReportResult(result);
        }

        if (_jsonOutput && !_suppressOutput)
        {
            Console.Out.Write(_serializer.Serialize(testResults, true));
        }

        return testResults;
    }

    /// <summary>Runs the tests of <paramref name="group"/> that the filter selects, and reports each result.</summary>
    /// <remarks>
    /// Tests are parsed one at a time as they run. A test that cannot be loaded is reported as failed, and a group whose
    /// client cannot start fails each of its tests.
    /// </remarks>
    internal async Task<List<EthereumTestResult>> RunEngineXGroupAsync(EngineXGroup group)
    {
        List<EthereumTestResult> loadFailures = [];
        List<(string Name, string? ForkName)> started = [];
        List<EthereumTestResult> results = [];
        using IEnumerator<BlockchainTest> tests = LoadEngineXTests(group, loadFailures, started).GetEnumerator();
        if (tests.MoveNext())
        {
            BlockchainTest first = tests.Current;
            try
            {
                results.AddRange(await RunEngineXGroup(EngineXFixtures.CreateGroupTest(group, first), Remaining(first, tests)));
            }
            catch (Exception ex)
            {
                while (tests.MoveNext())
                {
                }

                results.Clear();
                foreach ((string name, string? forkName) in started)
                    results.Add(new EthereumTestResult(name, forkName, $"pre-allocation group {group.PreHash}: {ex}") { Rejections = [] });
            }
        }

        results.AddRange(loadFailures);
        foreach (EthereumTestResult result in results)
            ReportResult(result);
        return results;

        static IEnumerable<BlockchainTest> Remaining(BlockchainTest first, IEnumerator<BlockchainTest> rest)
        {
            yield return first;
            while (rest.MoveNext())
                yield return rest.Current;
        }
    }

    private IEnumerable<BlockchainTest> LoadEngineXTests(EngineXGroup group, List<EthereumTestResult> loadFailures, List<(string Name, string? ForkName)> started)
    {
        foreach (EngineXTestRef testRef in group.Tests)
        {
            foreach (EthereumTest loadedTest in EngineXFixtures.LoadTests(testRef))
            {
                if (loadedTest is FailedToLoadTest)
                {
                    LoadFailed = true;
                    loadFailures.Add(new EthereumTestResult(loadedTest.Name, loadedTest.LoadFailure) { Rejections = [] });
                }
                else if (loadedTest is BlockchainTest test && (_filterRegex is null || test.Name is null || _filterRegex.IsMatch(test.Name)))
                {
                    test.ChainId = _chainId;
                    started.Add(((test.FixtureId ?? test.Name)!, test.ForkName));
                    yield return test;
                }
            }
        }
    }

    public async Task<EthereumTestResult> RunSingleTestAsync(BlockchainTest test)
    {
        test.ChainId = _chainId;
        return await RunTest(test);
    }

    private async Task<EthereumTestResult?> ExecuteTestAsync(EthereumTest loadedTest)
    {
        if (loadedTest is FailedToLoadTest)
        {
            LoadFailed = true;
            ReportResult(new EthereumTestResult(loadedTest.Name, loadedTest.LoadFailure) { Rejections = [] });
            return null;
        }

        if (loadedTest is not BlockchainTest test)
            return null;

        if (_filterRegex is not null && test.Name is not null && !_filterRegex.IsMatch(test.Name))
            return null;

        if (test.LoadFailure is not null)
            return new EthereumTestResult(test.Name, test.LoadFailure) { Rejections = [] };

        test.ChainId = _chainId;
        // Kept outside the run so a test that throws still reports what was rejected before it did.
        List<BlockRejection> rejections = [];

        try
        {
            if (test is EngineReorgTest engineReorgTest)
                return await RunEngineReorgTest(engineReorgTest);

            if (!_trace)
                return await RunTest(test, rejections: rejections);

            ISpecProvider specProvider = CreateSpecProvider(test);
            // Intentionally created per test: each test emits an independent JSONL trace,
            // so the tracer's block counter resetting between tests is by design.
            using BlockchainTestStreamingTracer tracer = new(
                new() { EnableMemory = _traceMemory, DisableStack = _excludeStack },
                specProvider);

            return await RunTest(test, tracer: tracer, specProvider: specProvider, rejections: rejections);
        }
        catch (Exception ex)
        {
            return new EthereumTestResult(test.Name, test.ForkName, ex.ToString()) { Rejections = rejections };
        }
    }

    private void ReportResult(EthereumTestResult result)
    {
        // A traced run reserves stderr for the JSONL trace that consumers parse line by line;
        // the result itself still lands in the results document.
        if (_trace)
            return;

        if (_suppressOutput)
        {
            ReportSuppressedResult(result);
            return;
        }

        if (_jsonOutput)
            return;

        Console.Write($"{result.Name,-120} ");
        if (result.Pass)
            WriteGreen("PASS");
        else if (result.LoadFailure is not null)
            WriteRed(result.LoadFailure);
        else if (result.Error is not null)
            WriteRed($"EXCEPTION: {result.Error}");
        else
            WriteRed("FAIL");
    }

    private void ReportSuppressedResult(EthereumTestResult result)
    {
        string? progress = _progressUpdateFactory?.Invoke(!result.Pass);
        if (result.Pass)
        {
            WriteProgress(progress);
            return;
        }

        // Always lead with the failing test's name, then the reason, so a failure line
        // identifies *which* test failed instead of only printing the exception/error.
        string status = result.LoadFailure is not null ? "EXCEPTION" : "FAIL";
        string? reason = result.LoadFailure ?? result.Error;
        string message = reason is null ? result.Name : $"{result.Name} - {reason}";
        WriteStatus(status, progress, message, false);
    }

    private void WriteRed(string text)
    {
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine(text);
        Console.ForegroundColor = _defaultColor;
    }

    private void WriteGreen(string text)
    {
        Console.ForegroundColor = ConsoleColor.Green;
        Console.WriteLine(text);
        Console.ForegroundColor = _defaultColor;
    }

    private static void WriteProgress(string? progress)
    {
        if (progress is null)
            return;

        Console.Error.WriteLine($"PROGRESS {progress}");
        Console.Error.Flush();
    }

    private static void WriteStatus(string prefix, string? progress, string message, bool pass)
    {
        string color = pass ? "\x1b[32m" : "\x1b[31m";
        string progressPart = string.IsNullOrEmpty(progress) ? "" : $"{progress} ";
        Console.Error.WriteLine($"{color}{prefix}\x1b[0m {progressPart}{message}");
        Console.Error.Flush();
    }
}
