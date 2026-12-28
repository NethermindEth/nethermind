// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO;
using Nethermind.Core.Test.IO;
using NUnit.Framework;

namespace Nethermind.Runner.Test;

public class PluginsDirectoryTests
{
    private const string Plugins = "custom-plugins";

    private TempPath _root = null!;

    private string ExecutingDirectory => Path.Combine(_root.Path, "package");
    private string WorkingDirectory => Path.Combine(_root.Path, "work");

    [SetUp]
    public void SetUp() => _root = TempPath.GetTempDirectory();

    [TearDown]
    public void TearDown() => _root.Dispose();

    [Test]
    public void Defaults_to_the_bundled_directory() =>
        Assert.That(PluginsDirectory.Resolve(null, ExecutingDirectory, WorkingDirectory), Is.EqualTo("plugins"));

    [Test]
    public void Keeps_the_previous_location_unless_the_working_directory_one_holds_assemblies([Values] bool assemblies)
    {
        // Earlier versions resolved the path against the executable directory
        CreateFile(Path.Combine(ExecutingDirectory, Plugins, "Plugin.dll"));
        CreateFile(Path.Combine(WorkingDirectory, Plugins, assemblies ? "Plugin.dll" : "README.md"));

        Assert.That(PluginsDirectory.Resolve(Plugins, ExecutingDirectory, WorkingDirectory),
            Is.EqualTo(Path.Combine(assemblies ? WorkingDirectory : ExecutingDirectory, Plugins)));
    }

    private static void CreateFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? string.Empty);
        File.WriteAllText(path, string.Empty);
    }
}
