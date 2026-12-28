// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using Nethermind.Core.Exceptions;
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
    public void Relative_path_resolves_against_the_working_directory_unless_the_previous_location_is_not_empty([Values] PreviousLocation previous)
    {
        // Earlier versions resolved the path against the executable directory
        string previousPath = Path.Combine(ExecutingDirectory, Data);
        if (previous != PreviousLocation.Missing) Directory.CreateDirectory(previousPath);
        if (previous == PreviousLocation.NotEmpty) Directory.CreateDirectory(Path.Combine(previousPath, "entry"));

        if (previous == PreviousLocation.NotEmpty)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(() => Resolve(Data, WorkingDirectory), Throws.InstanceOf<InvalidConfigurationException>().With.Message.Contains("ambiguous"));
                Assert.That(_logger.LogList, Has.One.Contains(previousPath));
            }
        }
        else
        {
            Assert.That(Resolve(Data, WorkingDirectory), Is.EqualTo(Path.Combine(WorkingDirectory, Data)));
        }
    }

    [Test]
    public void Rooted_and_explicitly_relative_paths_are_kept_as_they_are([Values] IndependentPath kind)
    {
        // Earlier versions resolved these paths the same way, so everything downstream keeps treating them as before
        if (kind == IndependentPath.DriveRelative) Assume.That(OperatingSystem.IsWindows(), "Drive-relative paths exist only on Windows");
        Directory.CreateDirectory(Path.Combine(ExecutingDirectory, Data, "entry"));
        string path = kind switch
        {
            IndependentPath.Rooted => Path.Combine(_root.Path, Data),
            IndependentPath.ExplicitlyRelative => $".{Path.DirectorySeparatorChar}{Data}",
            // Relative to the current directory of a drive, such as D:data
            _ => $"{_root.Path[..2]}{Data}"
        };

        Assert.That(Resolve(path, WorkingDirectory), Is.EqualTo(path));
    }

    [Test]
    public void Working_directory_that_is_the_executable_directory_is_not_ambiguous()
    {
        Directory.CreateDirectory(Path.Combine(ExecutingDirectory, Data, "entry"));
        // The same directory may be spelled in another case where the file system ignores it
        string workingDirectory = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? ExecutingDirectory.ToUpperInvariant() : ExecutingDirectory;

        Assert.That(Resolve(Data, workingDirectory), Is.EqualTo(Path.Combine(workingDirectory, Data)));
    }

    public enum PreviousLocation { Missing, Empty, NotEmpty }

    public enum IndependentPath { Rooted, ExplicitlyRelative, DriveRelative }

    private string Resolve(string path, string workingDirectory) =>
        UserPath.Resolve(path, "--data-dir", ExecutingDirectory, workingDirectory, new ILogger(_logger));
}
