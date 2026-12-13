// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using NUnit.Framework;

namespace Nethermind.Logging.NLog.Test;

public class PathUtilsTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory().FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Executing_directory_follows_command_aliases_to_the_package()
    {
        string package = Directory.CreateDirectory(Path.Combine(_root, "package")).FullName;
        string links = Directory.CreateDirectory(Path.Combine(_root, "links")).FullName;
        string executable = Path.Combine(package, "nethermind");
        File.WriteAllText(executable, string.Empty);
        // A package manager alias, and an alias of that alias, as Environment.ProcessPath reports them on Windows
        string alias = Path.Combine(links, "nethermind");
        string chained = Path.Combine(_root, "nethermind");
        CreateSymbolicLink(alias, executable);
        CreateSymbolicLink(chained, alias);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PathUtils.GetExecutingDirectory(executable), Is.EqualTo(package));
            Assert.That(PathUtils.GetExecutingDirectory(alias), Is.EqualTo(package));
            Assert.That(PathUtils.GetExecutingDirectory(chained), Is.EqualTo(package));
        }
    }

    [Test]
    public void Executing_directory_falls_back_when_links_cannot_be_followed()
    {
        string missing = Path.Combine(_root, "missing", "nethermind");
        string cycle = Path.Combine(_root, "cycle");
        string cycleEnd = Path.Combine(_root, "cycle-end");
        CreateSymbolicLink(cycle, cycleEnd);
        CreateSymbolicLink(cycleEnd, cycle);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(PathUtils.GetExecutingDirectory(missing), Is.EqualTo(Path.GetDirectoryName(missing)));
            Assert.That(PathUtils.GetExecutingDirectory(cycle), Is.EqualTo(_root));
            Assert.That(PathUtils.GetExecutingDirectory(null), Is.EqualTo(AppContext.BaseDirectory));
        }
    }

    private static void CreateSymbolicLink(string path, string target)
    {
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            // Windows allows symbolic links only with Developer Mode enabled or elevation
            Assert.Ignore($"Symbolic links are not permitted: {e.Message}");
        }
    }
}
