#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:property PublishAot=false
#:include script-process.helpers.cs

using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var directory = Directory.CreateTempSubdirectory("hive-compare-tests-");
try
{
    var build = await ScriptProcess.Run("dotnet",
        ["build", "tools/HiveCompare/HiveCompare.csproj", "--output", directory.FullName], timeout.Token);
    if (build.Code != 0)
        throw new InvalidOperationException(build.Output + build.Error);

    var executable = Path.Combine(directory.FullName, "HiveCompare.dll");
    var missingFile = Path.Combine(directory.FullName, "missing.json");
    var malformedFile = Path.Combine(directory.FullName, "malformed.json");
    var validFile = Path.Combine(directory.FullName, "valid.json");
    File.WriteAllText(malformedFile, "{");
    File.WriteAllText(validFile, """{"testCases":{}}""");

    var cases = new[] { ("Missing input file", missingFile, 2), ("Malformed JSON", malformedFile, 4) };
    foreach (var (name, firstFile, expectedCode) in cases)
    {
        var (code, output, error) = await ScriptProcess.Run("dotnet",
            [executable, "--first-file", firstFile, "--second-file", validFile], timeout.Token);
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
