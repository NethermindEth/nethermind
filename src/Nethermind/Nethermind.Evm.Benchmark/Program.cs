// SPDX-FileCopyrightText: 2025 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.Diagnostics;
using System.Linq;
using BenchmarkDotNet.Running;

namespace Nethermind.Evm.Benchmark;

public static class Program
{
    public static void Main(string[] args)
    {
        if (args.Any(arg => arg.Contains("FrameTxNodeBench", StringComparison.Ordinal)))
        {
            using Process script = Process.Start("bash", "tools/FrameTxBaseCostBench/ci.sh")!;
            script.WaitForExit();
            Environment.Exit(script.ExitCode);
        }

        BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
    }
}
