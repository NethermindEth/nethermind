// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Stateless.AotGenerator;
using Nethermind.Stateless.Execution;
using Nethermind.StatelessInputGen;

namespace Nethermind.GuestProfile;

/// <summary>Measures how much of what blocks run a guest profile covers, on blocks outside it.</summary>
internal static class Coverage
{
    /// <summary>The positions of one profiled code's traces.</summary>
    /// <param name="Covered">Every position a trace holds.</param>
    /// <param name="Inside">The positions a trace holds after its start: those a run on it no longer dispatches.</param>
    private sealed record Traced(HashSet<int> Covered, HashSet<int> Inside);

    public static int Run(string profilePath, string inputs)
    {
        Dictionary<ValueHash256, Traced> profile = [];
        foreach (ProfiledCode code in Stateless.AotGenerator.GuestProfile.Read(profilePath))
        {
            if (code.Traces.Length == 0) continue;
            CodeMap map = new(code.Code);
            Traced traced = new([], []);
            foreach (TraceSpec spec in code.Traces)
            {
                Op[] ops = spec.Build(map).Ops;
                for (int i = 0; i < ops.Length; i++)
                {
                    traced.Covered.Add(ops[i].Pc);
                    if (i > 0) traced.Inside.Add(ops[i].Pc);
                }
            }

            profile[new ValueHash256(code.Hash)] = traced;
        }

        string[] files = Directory.GetFiles(inputs, "*.ssz");
        Array.Sort(files, StringComparer.Ordinal);
        List<string> rejected = [];
        long all = 0, inProfiled = 0, inTraces = 0, inside = 0;
        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            PcCensus census = new();
            try
            {
                byte[] framed = File.ReadAllBytes(file);
                if (!StatelessExecutor.Trace(ZiskFrame.Unwrap(framed), census))
                {
                    Console.WriteLine($"{name}: the guest finds the block invalid; left out");
                    rejected.Add(name);
                    continue;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"{name}: failed to run: {ex.Message}; left out");
                rejected.Add(name);
                continue;
            }

            ProfileStats stats = new();
            census.AddTo(stats);

            long blockAll = 0, blockProfiled = 0, blockTraces = 0, blockInside = 0;
            foreach ((ValueHash256 hash, CodeStats code) in stats.Codes)
            {
                long[] counts = code.Counts!;
                long sum = ProfileStats.Total(counts);
                blockAll += sum;
                if (!profile.TryGetValue(hash, out Traced? traced)) continue;
                blockProfiled += sum;
                foreach (int pc in traced.Covered) blockTraces += counts[pc];
                foreach (int pc in traced.Inside) blockInside += counts[pc];
            }

            if (blockAll == 0)
            {
                Console.WriteLine($"{name}: runs no instructions");
                continue;
            }

            Console.WriteLine($"{name}: {blockAll:N0} instructions, {Share(blockProfiled, blockAll)} in traced codes, " +
                $"{Share(blockTraces, blockAll)} at traced positions, {Share(blockInside, blockAll)} at most no longer dispatched");
            all += blockAll; inProfiled += blockProfiled; inTraces += blockTraces; inside += blockInside;
        }

        if (rejected.Count > 0)
            Console.WriteLine($"{rejected.Count} of {files.Length} inputs left out: {string.Join(", ", rejected)}");

        if (all == 0)
        {
            Console.Error.WriteLine($"No input in {inputs} ran any instruction, so there is no coverage to report");
            return 1;
        }

        // A run on a trace skips dispatch at every later position of it, including where another trace starts, so
        // the positions inside traces bound what no longer dispatches; a trace's own start always dispatches.
        Console.WriteLine($"all: {all:N0} instructions, {Share(inProfiled, all)} in traced codes, {Share(inTraces, all)} at traced positions, " +
            $"{Share(inside, all)} of instructions at most no longer dispatched");
        return 0;
    }

    private static string Share(long part, long whole) => $"{100.0 * part / whole:F1}%";
}
