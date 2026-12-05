// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.Generic;
using System.IO;
using Ethereum.Blockchain.Pyspec.Test;
using Ethereum.Test.Base;
using NUnit.Framework;

namespace Nevm.StateTests;

// Fixture directory derived from the class name, as for the node's pyspec state tests: strip "StateTests", lowercase.
public class PragueStateTests : NevmStateTestFixture<PragueStateTests>;
public class OsakaStateTests : NevmStateTestFixture<OsakaStateTests>;
public class AmsterdamStateTests : NevmStateTestFixture<AmsterdamStateTests>;

/// <summary>Runs the EEST state tests of one fork through <see cref="NevmEngine"/>.</summary>
/// <remarks>
/// Fixtures come from the release the node's pyspec state tests use and load through <see cref="FileTestsSource"/>,
/// which applies the node's fixture exclusions, so both suites run the same cases. A fixture's cases run in order on
/// one instance, which keeps only the current file's tests in memory.
/// </remarks>
[TestFixture]
[Parallelizable(ParallelScope.Self)]
public abstract class NevmStateTestFixture<TSelf>
{
    private string? _loadedFile;
    private List<GeneralStateTest> _loadedTests = [];

    [TestCaseSource(nameof(LoadTests))]
    public void Test(StateTestRef testRef)
    {
        GeneralStateTest test = Load(testRef);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(test.LoadFailure, Is.Null, "test data loading failure");
            Assert.That(test.Transaction, Is.Not.Null, "there is no transaction in the test");
        }

        Assert.That(NevmStateTestRunner.Run(test), Is.Empty);
    }

    public static IEnumerable<TestCaseData> LoadTests()
    {
        string root = Path.Combine(
            TestFixtureDownloader.EnsureDownloaded("PyTests", Constants.ARCHIVE_URL_TEMPLATE, Constants.DEFAULT_ARCHIVE_VERSION, Constants.DEFAULT_ARCHIVE_NAME),
            "fixtures", "state_tests", $"for_{TestDirectoryHelper.GetDirectoryByConvention<TSelf>("StateTests")}");

        int index = 0;
        foreach (string directory in Directory.EnumerateDirectories(root, "*", new EnumerationOptions { RecurseSubdirectories = true }))
        {
            foreach (string file in Directory.EnumerateFiles(directory))
            {
                List<GeneralStateTest> tests = LoadFile(file, directory);
                for (int i = 0; i < tests.Count; i++)
                {
                    GeneralStateTest test = tests[i];
                    string name = string.IsNullOrEmpty(test.Category) ? test.Name! : $"{test.Category}/{test.Name}";
                    yield return new TestCaseData(new StateTestRef(file, directory, i)).SetName($"{name}#{index++}");
                }
            }
        }
    }

    private GeneralStateTest Load(StateTestRef testRef)
    {
        if (_loadedFile != testRef.File)
        {
            _loadedTests = LoadFile(testRef.File, testRef.Directory);
            _loadedFile = testRef.File;
        }

        return _loadedTests[testRef.Index];
    }

    private static List<GeneralStateTest> LoadFile(string file, string directory)
    {
        List<GeneralStateTest> tests = [];
        foreach (EthereumTest test in new FileTestsSource(file).LoadTests(TestType.State))
        {
            test.Category ??= directory;
            tests.Add(test as GeneralStateTest ?? new GeneralStateTest { Name = test.Name, Category = test.Category, LoadFailure = test.LoadFailure });
        }

        return tests;
    }
}

/// <summary>A state test by its fixture file and its position among the file's tests.</summary>
public sealed record StateTestRef(string File, string Directory, int Index);
