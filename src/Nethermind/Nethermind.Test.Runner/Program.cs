// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Invocation;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Ethereum.Test.Base;
using Nethermind.Config;
using Nethermind.Core;
using Nethermind.Core.Test;
using Nethermind.Crypto;
using Nethermind.Serialization.Json;
using Nethermind.Specs;

namespace Nethermind.Test.Runner;

internal class Program
{
    private const int ProgressReportTestInterval = 100;
    private static readonly TimeSpan ProgressReportTimeInterval = TimeSpan.FromMinutes(1);

    public class Options
    {
        public static Argument<string[]> Paths { get; } =
            new("path") { Description = "Test input files or directories, run together as one batch.", Arity = ArgumentArity.ZeroOrMore };

        public static Option<string> Input { get; } =
            new("--input", "-i") { Description = "Set the test input file or directory; runs together with any <path> arguments." };

        public static Option<string> Filter { get; } =
            new("--run", "--filter", "-f") { Description = "Run only those tests matching the regular expression." };

        public static Option<bool> StateTest { get; } =
            new("--stateTest") { Description = "Run as state test." };

        public static Option<bool> BlockTest { get; } =
            new("--blockTest", "-b") { Description = "Run as blockchain test." };

        public static Option<bool> EngineTest { get; } =
            new("--engineTest", "-e") { Description = "Run as engine test (blockchain_test_engine fixtures)." };

        public static Option<bool> EngineXTest { get; } =
            new("--engineXTest") { Description = "Run as engine X test (blockchain_test_engine_x fixtures: the tests of each pre-allocation group in turn on one client)." };

        public static Option<bool> EngineReorgTest { get; } =
            new("--engineReorgTest") { Description = "Run as engine reorg test (blockchain_test_engine_reorg fixtures: a payload DAG driven by a branching script of Engine API and JSON-RPC steps)." };

        public static Option<bool> TxTest { get; } =
            new("--txTest") { Description = "Run as transaction test (transaction_tests fixtures: raw tx decoding + validation)." };

        public static Option<bool> ZkEvmTest { get; } =
            new("--zkevmTest") { Description = "Run as zkEVM stateless-execution test (tests-zkevm fixtures: witness input through StatelessExecutor vs expected output)." };

        public static Option<bool> TraceAlways { get; } =
            new("--trace", "-t") { Description = "Set to always trace (by default traces are only generated for failing tests). Stderr then carries only the trace, without progress or failure lines." };

        public static Option<bool> TraceNever { get; } =
            new("--neverTrace", "-n") { Description = "Set to never trace (by default traces are only generated for failing tests). [Only for State Test]" };

        public static Option<bool> ExcludeMemory { get; } =
            new("--memory", "-m") { Description = "Exclude memory trace." };

        public static Option<bool> ExcludeStack { get; } =
            new("--stack", "-s") { Description = "Exclude stack trace." };

        public static Option<bool> Wait { get; } =
            new("--wait", "-w") { Description = "Wait for input after the test run." };

        public static Option<bool> Stdin { get; } =
            new("--stdin", "-x") { Description = "If stdin is used, the runner will read inputs (filenames) from stdin, and continue executing until empty line is read." };

        public static Option<bool> GnosisTest { get; } =
            new("--gnosisTest", "-g") { Description = "Set test as gnosisTest. if not, it will be by default assumed a mainnet test." };

        public static Option<bool> EnableWarmup { get; } =
            new("--warmup", "-wu") { Description = "Enable warmup for benchmarking purposes." };

        public static Option<bool> JsonOutput { get; } =
            new("--jsonout", "-j") { Description = "Output results as JSON array instead of human-readable format." };

        public static Option<int> Workers { get; } =
            new("--workers", "-p") { Description = "Number of parallel workers for processing fixture files.", DefaultValueFactory = _ => 1 };

        public static Option<string> Chunk { get; } =
            new("--chunk", "-c") { Description = "Run only the Nth of M interleaved chunks of the collected fixture files, e.g. '2of8'. Used to split a large fixture set across CI jobs." };

        public static Option<bool> TrieDb { get; } =
            new("--triedb") { Description = "Run with the patricia-trie state layout." };

        public static Option<bool> BalSequential { get; } =
            new("--bal-sequential") { Description = "Run every block on the sequential executor instead of the BAL parallel one, which runs by default. [Only for Blockchain/Engine Test]" };

        public static Option<bool> BalWithhold { get; } =
            new("--bal-withhold") { Description = "Never deliver a fixture's block access list, so every block executes without one, as a block received without its list does. [Only for Blockchain Test]" };

        public static Option<bool?> BatchRead { get; } =
            new("--batchRead") { Description = "Force BAL batch-read prewarming on or off; when omitted, the client config default is used. [Only for Blockchain/Engine Test]" };

        public static Option<PreWarmMode?> PreWarming { get; } =
            new Option<PreWarmMode?>("--preWarming") { Description = "Run the block prewarmer, and the precompile and state caches it brings, which nodes run by default (Block), or leave it off (None); when omitted, it is off. [Only for Blockchain/Engine Test]" }
                .AcceptOnlyFromAmong(nameof(PreWarmMode.None), nameof(PreWarmMode.Block));

        public static Option<bool> MatchExceptions { get; } =
            new("--match-exceptions") { Description = "Also fail an engine test whose payload is rejected with an error that does not match the fixture's expected exception; by default a rejected payload passes whenever a rejection was expected. [Only for Engine Test]" };

        public static Option<bool> BalReport { get; } =
            new("--bal-report") { Description = "Print a JSON line on stderr naming the executor (parallel or sequential) that ran each block, and one when a block the parallel executor rejected is re-run sequentially. Ignored with --trace, which keeps stderr for the trace. [Only for Blockchain/Engine Test]" };

        public static Option<string[]> ForkAlias { get; } =
            new("--forkAlias") { Description = "Resolve a fixture's declared fork name as another fork, e.g. 'Bogota=Eip8141Prototype'. Repeat the option for more than one alias; needed where separate fixture releases give one fork name incompatible meanings." };
    }

    private static readonly IJsonSerializer _serializer = new EthereumJsonSerializer();

    public static async Task<int> Main(params string[] args)
    {
        RootCommand rootCommand =
        [
            Options.Input,
            Options.Filter,
            Options.StateTest,
            Options.BlockTest,
            Options.EngineTest,
            Options.EngineXTest,
            Options.EngineReorgTest,
            Options.TxTest,
            Options.ZkEvmTest,
            Options.TraceAlways,
            Options.TraceNever,
            Options.ExcludeMemory,
            Options.ExcludeStack,
            Options.Wait,
            Options.Stdin,
            Options.GnosisTest,
            Options.EnableWarmup,
            Options.JsonOutput,
            Options.Workers,
            Options.Chunk,
            Options.TrieDb,
            Options.BalSequential,
            Options.BalWithhold,
            Options.BatchRead,
            Options.PreWarming,
            Options.BalReport,
            Options.MatchExceptions,
            Options.ForkAlias,
        ];
        rootCommand.SetAction((parseResult, cancellationToken) => Run(parseResult, null, cancellationToken));

        // The names other clients' runners answer to, each the same as its option: `nethtest blocktest <path>...`.
        foreach ((string name, Option<bool> testType) in StandardCommands)
        {
            Command command = new(name, testType.Description) { Options.Paths };
            command.SetAction((parseResult, cancellationToken) => Run(parseResult, testType, cancellationToken));
            rootCommand.Subcommands.Add(command);
        }

        foreach (Option option in rootCommand.Options)
        {
            if (option is VersionOption versionOption) versionOption.Action = new VersionAction();
            else if (option is not HelpOption) option.Recursive = true;
        }

        return await rootCommand.Parse(args).InvokeAsync();
    }

    /// <summary>Prints one line naming the client, the tool and the build, so a harness can record which build ran.</summary>
    private sealed class VersionAction : SynchronousCommandLineAction
    {
        public override int Invoke(ParseResult parseResult)
        {
            parseResult.InvocationConfiguration.Output.WriteLine($"{ProductInfo.Name} nethtest {ProductInfo.Version}");
            return 0;
        }
    }

    /// <summary>
    /// The exit status of a block or engine test run that could not run all of its input: a path that does not exist
    /// or cannot be read, or a fixture file that cannot be loaded, which still leaves the other files to run.
    /// </summary>
    /// <remarks>A fixture that runs and fails still exits 0, which the nethtest workflow relies on.</remarks>
    private const int IncompleteInputExitCode = 2;

    private static readonly (string Name, Option<bool> TestType)[] StandardCommands =
    [
        ("blocktest", Options.BlockTest),
        ("enginetest", Options.EngineTest),
    ];

    private static async Task<int> Run(ParseResult parseResult, Option<bool>? command, CancellationToken cancellationToken)
    {
        bool trace = parseResult.GetValue(Options.TraceAlways);

        // stdout carries only the results document, so every other writer goes to stderr. A traced run
        // reserves stderr for the trace, which consumers parse line by line as JSON, so other writes are dropped.
        TextWriter resultsOut = Console.Out;
        Console.SetOut(trace ? TextWriter.Null : Console.Error);

        bool isStateTest = parseResult.GetValue(Options.StateTest);
        bool isBlockTest = parseResult.GetValue(Options.BlockTest) || command == Options.BlockTest;
        bool isEngineTest = parseResult.GetValue(Options.EngineTest) || command == Options.EngineTest;
        bool isEngineXTest = parseResult.GetValue(Options.EngineXTest);
        bool isEngineReorgTest = parseResult.GetValue(Options.EngineReorgTest);
        bool isTxTest = parseResult.GetValue(Options.TxTest);
        bool isZkEvmTest = parseResult.GetValue(Options.ZkEvmTest);

        int testTypeCount = (isStateTest ? 1 : 0) + (isBlockTest ? 1 : 0) + (isEngineTest ? 1 : 0) + (isEngineXTest ? 1 : 0) + (isEngineReorgTest ? 1 : 0) + (isTxTest ? 1 : 0) + (isZkEvmTest ? 1 : 0);
        if (testTypeCount != 1)
        {
            Console.Error.WriteLine("Please specify one of: blocktest, enginetest, --stateTest, --blockTest, --engineTest, --engineXTest, --engineReorgTest, --txTest, or --zkevmTest");
            return 1;
        }

        if (isEngineXTest && trace)
        {
            Console.Error.WriteLine("--trace is not supported with --engineXTest");
            return 1;
        }

        WhenTrace whenTrace = WhenTrace.WhenFailing;
        if (parseResult.GetValue(Options.TraceNever)) whenTrace = WhenTrace.Never;
        if (trace) whenTrace = WhenTrace.Always;

        List<string> inputs = [];
        if (parseResult.GetValue(Options.Input) is { } inputOption && !string.IsNullOrWhiteSpace(inputOption)) inputs.Add(inputOption);
        inputs.AddRange(parseResult.GetValue(Options.Paths) ?? []);
        bool readStdin = parseResult.GetValue(Options.Stdin);
        if (readStdin) inputs = NextStdinInput();

        ulong chainId = parseResult.GetValue(Options.GnosisTest) ? GnosisSpecProvider.Instance.ChainId : MainnetSpecProvider.Instance.ChainId;
        bool jsonOutput = parseResult.GetValue(Options.JsonOutput);
        int workers = Math.Max(1, parseResult.GetValue(Options.Workers));
        string? filter = parseResult.GetValue(Options.Filter);
        string? chunk = parseResult.GetValue(Options.Chunk);
        bool traceMemory = !parseResult.GetValue(Options.ExcludeMemory);
        bool excludeStack = parseResult.GetValue(Options.ExcludeStack);
        bool enableWarmup = parseResult.GetValue(Options.EnableWarmup);
        bool? parallelExecution = parseResult.GetValue(Options.BalSequential) ? false : null;
        bool? batchRead = parseResult.GetValue(Options.BatchRead);
        PreWarmMode? preWarming = parseResult.GetValue(Options.PreWarming);
        bool balReport = parseResult.GetValue(Options.BalReport);

        // Set before any fixture is loaded: the parse workers only ever read the table.
        ForkAliases.Set(parseResult.GetValue(Options.ForkAlias) ?? []);

        if (parseResult.GetValue(Options.TrieDb))
        {
            Environment.SetEnvironmentVariable("TEST_USE_TRIE", "1");
        }

        // Pre-warm the thread pool to avoid ramp-up delay (default adds 1 thread/500ms).
        // Cap at processor count to avoid thermal throttling on laptops.
        if (workers > 1)
        {
            ThreadPool.GetMinThreads(out int currentMinWorker, out int currentMinIO);
            int cpuCap = Environment.ProcessorCount;
            int desiredMin = Math.Min(Math.Max(currentMinWorker, workers * 2), cpuCap);
            int desiredMinIO = Math.Min(Math.Max(currentMinIO, workers), cpuCap);
            ThreadPool.SetMinThreads(desiredMin, desiredMinIO);
        }

        int exitCode = 0;
        while (inputs.Count > 0)
        {
            List<string>? files = CollectFiles(inputs, chunk, failOnUnreadablePath: isBlockTest || isEngineTest || isEngineXTest || isEngineReorgTest, skipPreAlloc: isEngineXTest);
            if (files is null)
            {
                // Each stdin line is its own batch, so a bad path fails only its line and the session reads on.
                if (!readStdin) return IncompleteInputExitCode;
                exitCode = IncompleteInputExitCode;
                files = [];
            }

            if (isEngineTest || isBlockTest || isEngineXTest || isEngineReorgTest)
            {
                // Compiled once and shared by the per-file runner instances.
                Regex? filterRegex = filter is not null ? new Regex($"^({filter})", RegexOptions.Compiled) : null;
                BlockchainTestsRunnerOptions runnerOptions = new(
                    Filter: filterRegex,
                    ChainId: chainId,
                    Trace: trace,
                    TraceMemory: traceMemory,
                    ExcludeStack: excludeStack,
                    JsonOutput: true,
                    SuppressOutput: true,
                    ParallelExecution: parallelExecution,
                    ParallelExecutionBatchRead: batchRead,
                    WithholdBlockAccessLists: parseResult.GetValue(Options.BalWithhold),
                    MatchExpectedExceptions: parseResult.GetValue(Options.MatchExceptions),
                    PreWarming: preWarming,
                    BlockAccessListExecutionObserver: balReport && !trace ? new BlockAccessListExecutionReport(Console.Error) : null);
                (List<EthereumTestResult> results, bool allFilesLoaded) = isEngineXTest
                    ? await RunEngineXTestFiles(files, runnerOptions, workers)
                    : await RunBlockTestFiles(files, runnerOptions, workers, isEngineReorgTest ? TestType.EngineReorg : TestType.Blockchain);
                resultsOut.Write(_serializer.Serialize(results, true));
                if (!allFilesLoaded) exitCode = IncompleteInputExitCode;
            }
            else if (isStateTest)
            {
                List<EthereumTestResult> results = await RunStateTestFiles(files, whenTrace, traceMemory, !excludeStack, chainId, filter, enableWarmup, workers);
                resultsOut.Write(_serializer.Serialize(results, true));
            }
            else if (isTxTest)
            {
                List<EthereumTestResult> results = RunTransactionTestFiles(files, filter, workers);
                resultsOut.Write(_serializer.Serialize(results, true));
            }
            else if (isZkEvmTest)
            {
                List<EthereumTestResult> results = RunZkEvmTestFiles(files, filter, workers);
                resultsOut.Write(_serializer.Serialize(results, true));
            }

            if (!readStdin) break;
            inputs = NextStdinInput();
        }

        if (parseResult.GetValue(Options.Wait)) Console.ReadLine();

        return exitCode;
    }

    /// <summary>Reads the next path from stdin; an empty list once stdin ends or yields a blank line.</summary>
    private static List<string> NextStdinInput() =>
        Console.ReadLine() is { } line && !string.IsNullOrWhiteSpace(line) ? [line] : [];

    /// <summary>
    /// Expands the paths to their fixture files. For block and engine tests, null when any path does not exist or
    /// cannot be read, or any file found under a directory cannot be read, after naming each on stderr; other test
    /// types skip a missing path.
    /// </summary>
    private static List<string>? CollectFiles(List<string> paths, string? chunk, bool failOnUnreadablePath, bool skipPreAlloc)
    {
        List<string> result = [];
        bool allReadable = true;
        foreach (string path in paths)
        {
            if (!failOnUnreadablePath)
            {
                result.AddRange(FixtureFiles(path, skipPreAlloc));
                continue;
            }

            if (!File.Exists(path) && !Directory.Exists(path))
            {
                Console.Error.WriteLine($"Fixture path does not exist: {path}");
                allReadable = false;
                continue;
            }

            try
            {
                // A file found under a directory counts like a named one, so every file is opened before any runs.
                foreach (string file in FixtureFiles(path, skipPreAlloc))
                {
                    if (CanRead(file)) result.Add(file);
                    else allReadable = false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Fixture path cannot be read: {path} - {ex.Message}");
                allReadable = false;
            }
        }

        if (!allReadable) return null;
        return string.IsNullOrEmpty(chunk) ? result : [.. TestChunkFilter.FilterByChunk(result, chunk)];
    }

    /// <summary>Whether the fixture file can be opened; when it cannot, names it on stderr.</summary>
    private static bool CanRead(string file)
    {
        try
        {
            File.OpenRead(file).Dispose();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Fixture path cannot be read: {file} - {ex.Message}");
            return false;
        }
    }

    private static List<string> FixtureFiles(string path, bool skipPreAlloc)
    {
        List<string> result = [];
        if (File.Exists(path))
        {
            result.Add(path);
        }
        else if (Directory.Exists(path))
        {
            foreach (string file in Directory.GetFiles(path, "*.json", SearchOption.AllDirectories))
            {
                // blockchain_tests_engine_x pre-allocation groups are read through the tests that name them.
                if (!file.Contains("/.meta/") && !file.Contains("\\.meta\\")
                    && !(skipPreAlloc && (file.Contains($"/{EngineXFixtures.PreAllocDirectory}/") || file.Contains($"\\{EngineXFixtures.PreAllocDirectory}\\"))))
                    result.Add(file);
            }

            // Sorted before chunking so every chunk job sees the same order and the
            // interleaved NofM partition is deterministic across CI jobs.
            result.Sort(StringComparer.Ordinal);
        }

        return result;
    }

    /// <summary>Counts finished tests, returning the count to report when <c>forceReport</c> is set, a minute has passed or a hundred more have finished.</summary>
    private static Func<bool, string?> CreateProgressUpdate()
    {
        int completedTests = 0;
        long lastProgressReportTicks = DateTime.UtcNow.Ticks;
        return forceReport =>
        {
            int completed = Interlocked.Increment(ref completedTests);
            long nowTicks = DateTime.UtcNow.Ticks;
            bool timeToReport = nowTicks - Volatile.Read(ref lastProgressReportTicks) >= ProgressReportTimeInterval.Ticks;
            if (forceReport || timeToReport || completed % ProgressReportTestInterval == 0)
            {
                Interlocked.Exchange(ref lastProgressReportTicks, nowTicks);
                return $"[{completed}]";
            }

            return null;
        };
    }

    /// <summary>Runs the tests of each <c>blockchain_tests_engine_x</c> pre-allocation group in the files, a client per group.</summary>
    /// <returns>The results, and whether every file could be loaded; one that could not is reported on stderr instead.</returns>
    /// <remarks>A group whose tests a chunk splits runs the chunk's share of them on its own client.</remarks>
    private static async Task<(List<EthereumTestResult> Results, bool AllFilesLoaded)> RunEngineXTestFiles(
        List<string> files, BlockchainTestsRunnerOptions baseOptions, int workers)
    {
        await KzgPolynomialCommitments.InitializeAsync();
        Func<bool, string?> updateProgress = CreateProgressUpdate();
        (List<EngineXGroup> groups, List<FailedToLoadTest> failures) = EngineXFixtures.Index(files);
        foreach (FailedToLoadTest failure in failures)
            Console.Error.WriteLine($"\x1b[31mEXCEPTION\x1b[0m {updateProgress(true)} {failure.Name} - {failure.LoadFailure}");

        BlockchainTestsRunnerOptions runnerOptions = baseOptions with { ProgressUpdateFactory = updateProgress };
        List<EthereumTestResult>[] resultsByGroup = new List<EthereumTestResult>[groups.Count];
        int groupsWithUnloadedTests = 0;
        await Parallel.ForEachAsync(
            Enumerable.Range(0, groups.Count),
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            async (index, _) =>
            {
                BlockchainTestsRunner runner = new(runnerOptions);
                resultsByGroup[index] = await runner.RunEngineXGroupAsync(groups[index]);
                if (runner.LoadFailed) Interlocked.Increment(ref groupsWithUnloadedTests);
            });

        return ([.. resultsByGroup.SelectMany(static results => results)], failures.Count == 0 && groupsWithUnloadedTests == 0);
    }

    /// <summary>Runs every file's block, engine or engine reorg tests.</summary>
    /// <returns>The results, and whether every file could be loaded; one that could not is reported on stderr instead.</returns>
    private static async Task<(List<EthereumTestResult> Results, bool AllFilesLoaded)> RunBlockTestFiles(
        List<string> files, BlockchainTestsRunnerOptions baseOptions, int workers, TestType testType)
    {
        await KzgPolynomialCommitments.InitializeAsync();
        int effectiveWorkers = baseOptions.Trace ? 1 : workers;
        int unloadedFiles = 0;
        Func<bool, string?> UpdateProgress = CreateProgressUpdate();

        void WriteFileExceptionStatus(string file, Exception ex)
        {
            // A traced run reserves stderr for the JSONL trace, so there the failure shows only in the exit status.
            if (baseOptions.Trace)
                return;

            Console.Error.WriteLine($"\x1b[31mEXCEPTION\x1b[0m {UpdateProgress(true)} {file} - {ex.Message}");
            Console.Error.Flush();
        }

        BlockchainTestsRunnerOptions runnerOptions = baseOptions with { ProgressUpdateFactory = UpdateProgress };

        if (effectiveWorkers <= 1)
        {
            List<EthereumTestResult> allResults = [];
            foreach (string file in files)
            {
                try
                {
                    TestsSourceLoader source = new(new LoadBlockchainTestFileStrategy(testType), file);
                    BlockchainTestsRunner runner = new(source, runnerOptions);
                    IEnumerable<EthereumTestResult> results = await runner.RunTestsAsync();
                    allResults.AddRange(results);
                    if (runner.LoadFailed) unloadedFiles++;
                }
                catch (Exception ex)
                {
                    unloadedFiles++;
                    WriteFileExceptionStatus(file, ex);
                }
            }
            return (allResults, unloadedFiles == 0);
        }

        List<(string file, int index)> workItems = [];
        for (int index = 0; index < files.Count; index++)
        {
            workItems.Add((files[index], index));
        }

        IEnumerable<EthereumTestResult>[] resultsByFile = new IEnumerable<EthereumTestResult>[files.Count];
        await Parallel.ForEachAsync(
            workItems,
            new ParallelOptions { MaxDegreeOfParallelism = effectiveWorkers },
            async (item, ct) =>
            {
                try
                {
                    TestsSourceLoader source = new(new LoadBlockchainTestFileStrategy(testType), item.file);
                    BlockchainTestsRunner runner = new(source, runnerOptions);
                    IEnumerable<EthereumTestResult> results = await runner.RunTestsAsync();
                    resultsByFile[item.index] = results;
                    if (runner.LoadFailed) Interlocked.Increment(ref unloadedFiles);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref unloadedFiles);
                    WriteFileExceptionStatus(item.file, ex);
                    resultsByFile[item.index] = [];
                }
            });

        List<EthereumTestResult> combinedResults = [];
        foreach (IEnumerable<EthereumTestResult> results in resultsByFile)
        {
            combinedResults.AddRange(results);
        }

        return (combinedResults, unloadedFiles == 0);
    }

    private static async Task<List<EthereumTestResult>> RunStateTestFiles(
        List<string> files, WhenTrace whenTrace, bool traceMemory, bool traceStack,
        ulong chainId, string? filter, bool enableWarmup, int workers)
    {
        // Compile filter regex once
        Regex? filterRegex = filter is not null ? new Regex($"^({filter})", RegexOptions.Compiled) : null;

        // Phase 1: Parse files in parallel
        int parseWorkers = Math.Min(workers, files.Count);
        List<GeneralStateTest>[] perFileResults = new List<GeneralStateTest>[files.Count];

        if (parseWorkers > 1 && files.Count > 1)
        {
            Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = parseWorkers }, i =>
            {
                perFileResults[i] = ParseStateTestFile(files[i], filterRegex);
            });
        }
        else
        {
            for (int i = 0; i < files.Count; i++)
            {
                perFileResults[i] = ParseStateTestFile(files[i], filterRegex);
            }
        }

        List<(int index, GeneralStateTest test)> testCases = [];
        int idx = 0;
        for (int i = 0; i < perFileResults.Length; i++)
        {
            foreach (GeneralStateTest test in perFileResults[i])
            {
                testCases.Add((idx++, test));
            }
        }

        int completedTests = 0;
        // With --trace, stderr is the EIP-3155 trace stream that differential fuzzers (e.g. goevmlab --nethbatch)
        // parse line by line as JSON, so status lines are left out; failures are still in the results document.
        bool reportProgress = whenTrace != WhenTrace.Always;
        // Keeps stderr alive for CI idle watchdogs; also streams failures as they happen.
        void ReportProgress(EthereumTestResult result)
        {
            if (!reportProgress)
                return;

            int completed = Interlocked.Increment(ref completedTests);
            if (!result.Pass)
            {
                Console.Error.WriteLine($"\x1b[31mFAIL\x1b[0m [{completed}/{testCases.Count}] {result.Name} - {result.Error}");
                Console.Error.Flush();
            }
            else if (completed % ProgressReportTestInterval == 0 || completed == testCases.Count)
            {
                Console.Error.WriteLine($"PROGRESS [{completed}/{testCases.Count}]");
                Console.Error.Flush();
            }
        }

        if (workers <= 1 || whenTrace != WhenTrace.Never || enableWarmup)
        {
            List<EthereumTestResult> allResults = [];
            foreach ((int index, GeneralStateTest test) in testCases)
            {
                StateTestsRunner runner = new(whenTrace, traceMemory, traceStack, chainId, filter, enableWarmup, suppressOutput: true);
                EthereumTestResult result = await runner.RunSingleTestAsync(test);
                ReportProgress(result);
                allResults.Add(result);
            }
            return allResults;
        }

        EthereumTestResult[] results = new EthereumTestResult[testCases.Count];
        await Parallel.ForEachAsync(
            testCases,
            new ParallelOptions { MaxDegreeOfParallelism = workers },
            async (item, _) =>
            {
                StateTestsRunner runner = new(WhenTrace.Never, traceMemory, traceStack, chainId, filter, enableWarmup: false, suppressOutput: true);
                EthereumTestResult result = await runner.RunSingleTestAsync(item.test);
                results[item.index] = result;
                ReportProgress(result);
            });

        return [.. results];
    }

    private static List<EthereumTestResult> RunTransactionTestFiles(List<string> files, string? filter, int workers)
    {
        Regex? filterRegex = filter is not null ? new Regex($"^({filter})", RegexOptions.Compiled) : null;

        List<TransactionTest> tests = [];
        foreach (string file in files)
        {
            TestsSourceLoader source = new(new LoadTransactionTestFileStrategy(), file);
            foreach (TransactionTest test in source.LoadTests<TransactionTest>())
            {
                if (filterRegex is not null && test.Name is not null && !filterRegex.IsMatch(test.Name))
                    continue;
                tests.Add(test);
            }
        }

        int completedTests = 0;
        void ReportResult(EthereumTestResult result)
        {
            int completed = Interlocked.Increment(ref completedTests);
            if (!result.Pass)
            {
                Console.Error.WriteLine($"\x1b[31mFAIL\x1b[0m [{completed}/{tests.Count}] {result.Name} - {result.Error}");
                Console.Error.Flush();
            }
            else if (completed % ProgressReportTestInterval == 0 || completed == tests.Count)
            {
                Console.Error.WriteLine($"PROGRESS [{completed}/{tests.Count}]");
                Console.Error.Flush();
            }
        }

        TransactionTestsRunner runner = new();
        EthereumTestResult[] results = new EthereumTestResult[tests.Count];
        if (workers <= 1)
        {
            for (int i = 0; i < tests.Count; i++)
            {
                results[i] = runner.RunSingleTest(tests[i]);
                ReportResult(results[i]);
            }
        }
        else
        {
            Parallel.For(0, tests.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
            {
                results[i] = runner.RunSingleTest(tests[i]);
                ReportResult(results[i]);
            });
        }

        return [.. results];
    }

    private static List<EthereumTestResult> RunZkEvmTestFiles(List<string> files, string? filter, int workers)
    {
        Regex? filterRegex = filter is not null ? new Regex($"^({filter})", RegexOptions.Compiled) : null;

        int CountFile(int index)
        {
            try
            {
                int count = 0;
                TestsSourceLoader source = new(new LoadBlockchainTestFileStrategy(), files[index]);
                foreach (BlockchainTest test in source.LoadTests<BlockchainTest>())
                {
                    if (filterRegex is not null && test.Name is not null && !filterRegex.IsMatch(test.Name))
                        continue;

                    count += ZkEvmTestsRunner.CountCases(test);
                }

                return count;
            }
            catch (Exception)
            {
                return 1;
            }
        }

        int[] casesPerFile = new int[files.Count];
        if (workers <= 1)
        {
            for (int i = 0; i < files.Count; i++)
            {
                casesPerFile[i] = CountFile(i);
            }
        }
        else
        {
            Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, i =>
            {
                casesPerFile[i] = CountFile(i);
            });
        }

        int totalCases = 0;
        foreach (int cases in casesPerFile)
        {
            totalCases += cases;
        }

        int completedCases = 0;
        List<EthereumTestResult>[] resultsByFile = new List<EthereumTestResult>[files.Count];

        // Witness fixtures are large, so each file is parsed, executed, and released before
        // the next one instead of materializing the whole set up front.
        void ProcessFile(int index)
        {
            List<EthereumTestResult> fileResults = [];
            try
            {
                TestsSourceLoader source = new(new LoadBlockchainTestFileStrategy(), files[index]);
                foreach (BlockchainTest test in source.LoadTests<BlockchainTest>())
                {
                    if (filterRegex is not null && test.Name is not null && !filterRegex.IsMatch(test.Name))
                        continue;

                    fileResults.AddRange(ZkEvmTestsRunner.RunTest(test));
                }
            }
            catch (Exception ex)
            {
                string name = Path.GetFileNameWithoutExtension(files[index]);
                Console.Error.WriteLine($"\x1b[31mEXCEPTION\x1b[0m {name} - {ex.Message}");
                Console.Error.Flush();
                fileResults.Add(new EthereumTestResult(name, ex.ToString()));
            }

            resultsByFile[index] = fileResults;

            if (fileResults.Count == 0)
                return;

            int done = Interlocked.Add(ref completedCases, fileResults.Count);
            foreach (EthereumTestResult result in fileResults)
            {
                if (!result.Pass)
                {
                    Console.Error.WriteLine($"\x1b[31mFAIL\x1b[0m [{done}/{totalCases}] {result.Name} - {result.Error}");
                    Console.Error.Flush();
                }
            }

            int previousDone = done - fileResults.Count;
            if (done == totalCases || done / ProgressReportTestInterval != previousDone / ProgressReportTestInterval)
            {
                Console.Error.WriteLine($"PROGRESS [{done}/{totalCases}]");
                Console.Error.Flush();
            }
        }

        if (workers <= 1)
        {
            for (int i = 0; i < files.Count; i++)
            {
                ProcessFile(i);
            }
        }
        else
        {
            Parallel.For(0, files.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, ProcessFile);
        }

        List<EthereumTestResult> combinedResults = [];
        foreach (List<EthereumTestResult> fileResults in resultsByFile)
        {
            combinedResults.AddRange(fileResults);
        }

        return combinedResults;
    }

    private static List<GeneralStateTest> ParseStateTestFile(string file, Regex? filterRegex)
    {
        List<GeneralStateTest> tests = [];
        TestsSourceLoader source = new(new LoadGeneralStateTestFileStrategy(), file);
        foreach (GeneralStateTest test in source.LoadTests<GeneralStateTest>())
        {
            if (filterRegex is not null && !filterRegex.IsMatch(test.Name!))
                continue;
            tests.Add(test);
        }
        return tests;
    }
}
