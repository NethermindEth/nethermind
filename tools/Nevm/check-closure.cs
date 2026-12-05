#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false

// Guards the nevm dependency closure: publishes tools/Nevm/Nevm.Spike for linux-x64 (framework-dependent) and
// diffs the shipped files against tools/Nevm/closure.txt. Run from anywhere inside the repository.
// Counted: managed assemblies (*.dll) and native libraries (*.so, *.so.*); pdb, json, xml and data files are not.
// Entries are paths relative to the publish directory with '/' separators. A RID-specific publish flattens
// runtimes/<rid>/native/* into the root, so natives appear as bare file names; anything left under runtimes/
// keeps its relative path, so a RID change shows up as a diff.
// Exit codes: 0 closure matches, 1 additions or removals (both listed), 2 setup or publish failure.

using System.Diagnostics;

var root = FindRepoRoot(Directory.GetCurrentDirectory());
if (root is null)
{
    Console.Error.WriteLine("check-closure: run from inside the repository (no tools/Nevm/closure.txt above the working directory)");
    return 2;
}

var closurePath = Path.Combine(root, "tools", "Nevm", "closure.txt");
var project = Path.Combine(root, "tools", "Nevm", "Nevm.Spike", "Nevm.Spike.csproj");
var publishDir = Directory.CreateTempSubdirectory("nevm-closure-");
try
{
    var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = root };
    foreach (var arg in new[] { "publish", project, "-c", "release", "-r", "linux-x64", "--self-contained", "false", "-o", publishDir.FullName, "-nologo", "-v", "quiet" })
        psi.ArgumentList.Add(arg);
    using (var publish = Process.Start(psi) ?? throw new InvalidOperationException("failed to start dotnet publish"))
    {
        await publish.WaitForExitAsync();
        if (publish.ExitCode != 0)
        {
            Console.Error.WriteLine($"check-closure: dotnet publish failed with exit code {publish.ExitCode}");
            return 2;
        }
    }

    var actual = Directory.EnumerateFiles(publishDir.FullName, "*", SearchOption.AllDirectories)
        .Select(path => Path.GetRelativePath(publishDir.FullName, path).Replace('\\', '/'))
        .Where(IsCounted)
        .ToHashSet(StringComparer.Ordinal);
    var expected = File.ReadLines(closurePath)
        .Select(line => line.Trim())
        .Where(line => line.Length > 0 && !line.StartsWith('#'))
        .ToHashSet(StringComparer.Ordinal);

    var added = actual.Except(expected).Order(StringComparer.Ordinal).ToArray();
    var removed = expected.Except(actual).Order(StringComparer.Ordinal).ToArray();
    if (added.Length > 0)
    {
        Console.Error.WriteLine($"check-closure: {added.Length} file(s) entered the nevm closure; drop the dependency or add these lines to tools/Nevm/closure.txt:");
        foreach (var name in added)
            Console.Error.WriteLine($"  + {name}");
    }

    if (removed.Length > 0)
    {
        Console.Error.WriteLine($"check-closure: {removed.Length} file(s) left the nevm closure; remove these lines from tools/Nevm/closure.txt:");
        foreach (var name in removed)
            Console.Error.WriteLine($"  - {name}");
    }

    if (added.Length > 0 || removed.Length > 0)
        return 1;

    Console.WriteLine($"check-closure: ok ({actual.Count(name => name.EndsWith(".dll", StringComparison.Ordinal))} managed, {actual.Count(name => !name.EndsWith(".dll", StringComparison.Ordinal))} native)");
    return 0;
}
finally
{
    try
    {
        publishDir.Delete(recursive: true);
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"check-closure: could not delete {publishDir.FullName}: {exception.Message}");
    }
}

static bool IsCounted(string path)
{
    var name = Path.GetFileName(path);
    return name.EndsWith(".dll", StringComparison.Ordinal) || name.EndsWith(".so", StringComparison.Ordinal) || name.Contains(".so.", StringComparison.Ordinal);
}

static string? FindRepoRoot(string start)
{
    for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
    {
        if (File.Exists(Path.Combine(dir.FullName, "tools", "Nevm", "closure.txt")))
            return dir.FullName;
    }

    return null;
}
