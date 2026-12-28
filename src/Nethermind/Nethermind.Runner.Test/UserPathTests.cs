// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.Core.Test;
using Nethermind.Core.Test.IO;
using Nethermind.Logging;
using NUnit.Framework;

namespace Nethermind.Runner.Test;

public class UserPathTests
{
    private const string Data = "data";

    private TempPath _root = null!;
    private TestLogger _logger = null!;

    private string ExecutingDirectory => Path.Combine(_root.Path, "package");
    private string WorkingDirectory => Path.Combine(_root.Path, "work");

    [SetUp]
    public void SetUp()
    {
        _root = TempPath.GetTempDirectory();
        _logger = new TestLogger();
    }

    [TearDown]
    public void TearDown() => _root.Dispose();

    [Test]
    public void Relative_path_resolves_against_the_working_directory_unless_only_the_previous_location_is_in_use(
        [Values] bool previousInUse, [Values] bool inUse)
    {
        string previous = Path.Combine(ExecutingDirectory, Data);
        string current = Path.Combine(WorkingDirectory, Data);
        if (previousInUse) CreateEntry(previous);
        if (inUse) CreateEntry(current);
        bool keepsPrevious = previousInUse && !inUse;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Resolve(Data), Is.EqualTo(keepsPrevious ? previous : current));
            Assert.That(_logger.LogList, keepsPrevious ? Has.One.Contains("now resolves against the working directory") : Is.Empty);
        }
    }

    [Test]
    public void Rooted_and_explicitly_relative_paths_ignore_the_previous_location([Values] bool rooted)
    {
        // Earlier versions resolved these paths the same way
        CreateEntry(Path.Combine(ExecutingDirectory, Data));
        string path = rooted ? Path.Combine(_root.Path, Data) : $".{Path.DirectorySeparatorChar}{Data}";

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Resolve(path), Is.EqualTo(rooted ? path : Path.Combine(WorkingDirectory, Data)));
            Assert.That(_logger.LogList, Is.Empty);
        }
    }

    private string Resolve(string path) =>
        UserPath.Resolve(path, "--data-dir", DatabaseDirectory.HasEntries, ExecutingDirectory, WorkingDirectory, new ILogger(_logger));

    private static void CreateEntry(string path) => Directory.CreateDirectory(Path.Combine(path, "entry"));
}
