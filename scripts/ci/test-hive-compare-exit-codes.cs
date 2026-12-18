#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:property PublishAot=false
#:include script-process.helpers.cs

const string projectPath = "tools/HiveCompare/HiveCompare.csproj";
var root = new DirectoryInfo(Environment.CurrentDirectory);
while (root is not null && !File.Exists(Path.Combine(root.FullName, projectPath)))
    root = root.Parent;
var project = Path.Combine(root?.FullName ?? throw new DirectoryNotFoundException("Run from within the Nethermind checkout."), projectPath);
using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var directory = Directory.CreateTempSubdirectory("hive-compare-tests-");
try
{
    var build = await ScriptProcess.Run("dotnet",
        ["build", project, "--output", directory.FullName], timeout.Token);
    if (build.Code != 0)
        throw new InvalidOperationException(build.Output + build.Error);

    var executable = Path.Combine(directory.FullName, "HiveCompare.dll");
    var missingFile = Path.Combine(directory.FullName, "missing.json");
    var malformedFile = Path.Combine(directory.FullName, "malformed.json");
    var validFile = Path.Combine(directory.FullName, "valid.json");
    File.WriteAllText(malformedFile, "{");
    File.WriteAllText(validFile, """{"testCases":{}}""");

    var cases = new[]
    {
        ("Valid files", validFile, validFile, 0),
        ("Missing first file", missingFile, validFile, 2),
        ("Missing second file", validFile, missingFile, 2),
        ("Malformed first file", malformedFile, validFile, 4),
        ("Malformed second file", validFile, malformedFile, 4),
    };
    foreach (var (name, firstFile, secondFile, expectedCode) in cases)
    {
        // A completed comparison waits for a line on stdin before exiting.
        var (code, output, error) = await ScriptProcess.Run("dotnet",
            [executable, "--first-file", firstFile, "--second-file", secondFile], timeout.Token, input: "");
        if (code != expectedCode)
            throw new InvalidOperationException($"{name}: expected exit code {expectedCode}, got {code}.\n{output}{error}");

        Console.WriteLine($"PASS {name}");
    }

    Console.WriteLine($"Passed {cases.Length} tests.");
}
finally
{
    directory.Delete(recursive: true);
}
