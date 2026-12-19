#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only
#:property PublishAot=false
#:include ../../../scripts/ci/script-process.helpers.cs

using System.Text.Json;

using CancellationTokenSource timeout = new(TimeSpan.FromMinutes(2));
DirectoryInfo temp = Directory.CreateTempSubdirectory("rpc-test-source-lines-");
try
{
    string first = Path.Combine(temp.FullName, "first.jsonl");
    string second = Path.Combine(temp.FullName, "second.jsonl");
    await File.WriteAllTextAsync(first, """
        {"jsonrpc":"2.0","id":1,"method":"eth_blockNumber","params":[]}
        {"jsonrpc":"2.0","id":6,"method":"eth_blockNumber","params":[]}
        [{"jsonrpc":"2.0","id":2,"method":"eth_blockNumber","params":[]},{"jsonrpc":"2.0","id":3,"method":"eth_blockNumber","params":[]}]

        {"jsonrpc":"2.0","id":4,"method":"eth_blockNumber","params":[]}
        [{"response":{"jsonrpc":"2.0","id":1,"result":"0x1"}},{"response":{"jsonrpc":"2.0","id":6,"result":"0x6"}},{"response":{"jsonrpc":"2.0","id":2,"result":"0x2"}},{"response":{"jsonrpc":"2.0","id":3,"result":"0x3"}},{"response":{"jsonrpc":"2.0","id":4,"result":"0x4"}}]
        """, timeout.Token);
    await File.WriteAllTextAsync(second, """
        {"jsonrpc":"2.0","id":5,"method":"eth_blockNumber","params":[]}
        {"response":{"jsonrpc":"2.0","id":5,"result":"0x5"}}
        """, timeout.Token);

    (int exitCode, string output, string error) = await ScriptProcess.Run("dotnet",
        ["run", "--project", "tools/RpcTests/RpcTests.Generator", "--",
            "-r", $"{first}:3", second, "-o", "{FileDir}/{FileName}_{Pos.LineNumber}.json"], timeout.Token);
    if (exitCode != 0)
        throw new InvalidOperationException($"Generator exited with code {exitCode}.{Environment.NewLine}{output}{error}");

    string[] expected = ["first_3.json", "first_5.json", "second_1.json"];
    string?[] actual = [.. Directory.GetFiles(temp.FullName, "*.json").Select(Path.GetFileName).Order(StringComparer.Ordinal)];
    if (!actual.SequenceEqual(expected))
        throw new InvalidOperationException($"Expected {string.Join(", ", expected)}, got {string.Join(", ", actual)}.");

    using JsonDocument batch = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(temp.FullName, expected[0]), timeout.Token));
    if (batch.RootElement.GetArrayLength() != 2)
        throw new InvalidOperationException("Expected both requests from line 3 in the same output file.");

    Console.WriteLine("Generated filenames use one-based source line numbers.");
    Console.WriteLine("Passed 1 tests.");
}
finally
{
    temp.Delete(recursive: true);
}
