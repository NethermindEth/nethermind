#!/usr/bin/env dotnet
// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

#:include script-process.helpers.cs
using System.Net;
using System.Net.Sockets;

var root = new DirectoryInfo(Environment.CurrentDirectory);
while (root is not null && !File.Exists(Path.Combine(root.FullName, "scripts/bal-catchup-fixture.py"))) root = root.Parent;
var script = Path.Combine(root!.FullName, "scripts/bal-catchup-fixture.py");
var python = OperatingSystem.IsWindows() ? "python" : "python3";

// A port nothing listens on: a request fails fast, so a case that passes validation exits 1 after creating --out.
var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
var rpc = $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}";
listener.Stop();

var cases = new (string Name, string[] Range, int ExpectedCode, bool OutCreated)[]
{
    ("negative --from", ["--from", "-1", "--to", "1"], 2, false),
    ("negative --from with equals", ["--from=-1", "--to", "1"], 2, false),
    ("negative --to", ["--from", "0", "--to", "-1"], 2, false),
    ("negative range", ["--from", "-5", "--to", "-1"], 2, false),
    ("block zero", ["--from", "0", "--to", "0"], 1, true)
};
var passed = 0;
var directory = Directory.CreateTempSubdirectory("bal catchup fixture tests ");
try
{
    foreach (var item in cases)
    {
        var output = Path.Combine(directory.FullName, $"out {passed}");
        var result = await ScriptProcess.Run(python, [script, "--rpc", rpc, .. item.Range, "--out", output], CancellationToken.None);
        if (result.Code != item.ExpectedCode)
            throw new InvalidOperationException($"{item.Name}: expected exit {item.ExpectedCode}, got {result.Code}: {result.Error}");
        if (Directory.Exists(output) != item.OutCreated)
            throw new InvalidOperationException($"{item.Name}: expected --out created={item.OutCreated}");
        Console.WriteLine($"PASS {item.Name}");
        passed++;
    }
    Console.WriteLine($"Passed {passed} tests.");
}
finally
{
    directory.Delete(recursive: true);
}
