// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Stateless.AotGenerator;
using Nethermind.Stateless.Execution;

namespace Nethermind.GuestProfile;

/// <summary>Measures how much of what blocks run a guest profile covers, on blocks outside it.</summary>
internal static class Coverage
{
    public static int Run(string profilePath, string inputs)
    {
        Dictionary<ValueHash256, (ProfiledCode Code, HashSet<int> Covered, HashSet<int> Starts)> profile = [];
        foreach (ProfiledCode code in Stateless.AotGenerator.GuestProfile.Read(profilePath))
        {
            CodeMap map = new(code.Code);
            HashSet<int> covered = [], starts = [];
            foreach (TraceSpec spec in code.Traces)
            {
                starts.Add(spec.Start);
                foreach (Op op in spec.Build(map).Ops) covered.Add(op.Pc);
            }

            profile[new ValueHash256(code.Hash)] = (code, covered, starts);
        }

        long all = 0, inProfiled = 0, inTraces = 0, entries = 0;
        foreach (string file in Directory.GetFiles(inputs, "*.ssz").Order())
        {
            byte[] framed = File.ReadAllBytes(file);
            byte[] input = framed.AsSpan(8, (int)BitConverter.ToUInt64(framed, 0)).ToArray();
            PcCensus census = new();
            StatelessExecutor.Trace(input, census);
            ProfileStats stats = new();
            census.AddTo(stats);

            long blockAll = 0, blockProfiled = 0, blockTraces = 0, blockEntries = 0;
            foreach ((ValueHash256 hash, CodeStats code) in stats.Codes)
            {
                long[] counts = code.Counts!;
                long sum = counts.Sum();
                blockAll += sum;
                if (!profile.TryGetValue(hash, out (ProfiledCode Code, HashSet<int> Covered, HashSet<int> Starts) p) || p.Covered.Count == 0) continue;
                blockProfiled += sum;
                foreach (int pc in p.Covered) blockTraces += counts[pc];
                foreach (int pc in p.Starts) blockEntries += counts[pc];
            }

            Console.WriteLine($"{Path.GetFileName(file)}: {blockAll:N0} instructions, {100.0 * blockProfiled / blockAll:F1}% in traced codes, " +
                $"{100.0 * blockTraces / blockAll:F1}% at traced positions, {blockEntries:N0} trace starts run");
            all += blockAll; inProfiled += blockProfiled; inTraces += blockTraces; entries += blockEntries;
        }

        Console.WriteLine($"all: {all:N0} instructions, {100.0 * inProfiled / all:F1}% in traced codes, {100.0 * inTraces / all:F1}% at traced positions, " +
            $"{entries:N0} trace starts run, {(double)(inTraces - entries) / Math.Max(1, all) * 100:F1}% of instructions at most no longer dispatched");
        return 0;
    }
}
