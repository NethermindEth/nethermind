// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using Nethermind.Core.Crypto;
using Nethermind.Stateless.AotGenerator;

namespace Nethermind.GuestProfile;

/// <summary>Chooses from the statistics what the guest profile holds.</summary>
internal static class Selector
{
    /// <summary>Codes shorter than this hash in one or two permutations: not worth a place in the guest.</summary>
    private const int MinKnownCodeLength = 64;

    /// <summary>The bytes one Keccak permutation absorbs.</summary>
    private const int KeccakRate = 136;

    /// <summary>A trace ends where fewer than this share of the runs that enter it would still be on it.</summary>
    private const double MinFlow = 0.05;

    /// <summary>Starts entered fewer times than this over all the profiled blocks are not worth a trace.</summary>
    private const long MinEntries = 64;

    /// <summary>A rough count of the guest's ROM rows a trace takes: per instruction, per way out of it, and per handler.</summary>
    private static long Rows(int ops, int exits) => 7L * ops + 24L * exits + 24;

    private sealed class Candidate(int code, int start, Segment trace)
    {
        public int Code { get; } = code;
        public int Start { get; } = start;
        public Segment Trace { get; } = trace;
        public int Length;
        public double Saved;
        public long Rows;
        public double[] Flows = [];
    }

    public static int Run(string statsPath, string output, int maxTraces, long maxKnownBytes, int minBlocks, long maxRows)
    {
        ProfileStats stats = ProfileStats.Load(statsPath);
        if (stats.Blocks == 0)
        {
            Console.Error.WriteLine($"{statsPath} holds no profiled blocks");
            return 1;
        }

        // Traces: from every start where dispatch enters a code, the path the profile ran most, until few runs are left on it.
        List<(ValueHash256 Hash, CodeStats Stats, CodeMap Map)> codes = [];
        List<Dictionary<int, double>> residual = [];
        List<Candidate> candidates = [];
        long allDispatches = 0;
        foreach ((ValueHash256 hash, CodeStats code) in stats.Codes)
        {
            if (code.Counts is not { } counts || code.ExecutedBlocks < minBlocks) continue;
            allDispatches += counts.Sum();
            CodeMap map = new(code.Code);
            int index = codes.Count;
            codes.Add((hash, code, map));
            Dictionary<int, double> entries = [];
            residual.Add(entries);
            foreach (int start in Segments.TraceStarts(code.Code))
            {
                if (counts[start] < MinEntries || entries.ContainsKey(start)) continue;
                entries[start] = counts[start];
                Segment trace = Segments.Trace(map, start, Segments.MaxTraceOps, pc => Hotter(map, counts, pc));
                if (trace.Ops.Length >= 2) candidates.Add(new Candidate(index, start, trace));
            }
        }

        PriorityQueue<Candidate, double> queue = new();
        foreach (Candidate candidate in candidates)
        {
            Evaluate(candidate, codes[candidate.Code].Stats.Counts!, codes[candidate.Code].Map, residual[candidate.Code]);
            queue.Enqueue(candidate, -Score(candidate));
        }

        Dictionary<ValueHash256, List<TraceSpec>> chosen = [];
        long rows = 0;
        double saved = 0;
        int traces = 0, ops = 0;
        while (traces < maxTraces && queue.TryDequeue(out Candidate? best, out double priority))
        {
            long[] counts = codes[best.Code].Stats.Counts!;
            CodeMap map = codes[best.Code].Map;
            Dictionary<int, double> entries = residual[best.Code];
            Evaluate(best, counts, map, entries);
            if (best.Length < 2 || best.Saved <= 0) continue;

            // What earlier choices took from this one makes it worth less: put it back if it no longer leads.
            if (queue.TryPeek(out _, out double next) && -Score(best) > next + 1e-9 && -Score(best) > priority + 1e-9)
            {
                queue.Enqueue(best, -Score(best));
                continue;
            }

            if (rows + best.Rows > maxRows) continue;
            rows += best.Rows;
            saved += best.Saved;
            ops += best.Length;
            traces++;

            Segment trace = best.Trace;
            List<bool> branches = [];
            for (int i = 0; i < best.Length; i++)
            {
                Op op = trace.Ops[i];
                bool last = i == trace.Ops.Length - 1;
                if (op.Opcode == Opcodes.JumpI && !(last && trace.End == SegmentEnd.JumpI)) branches.Add(trace.Follow[i]);

                // Runs that stay on this trace no longer enter the starts it passes.
                if (i > 0 && entries.TryGetValue(op.Pc, out double left)) entries[op.Pc] = Math.Max(0, left - best.Flows[i]);
            }

            ValueHash256 hash = codes[best.Code].Hash;
            if (!chosen.TryGetValue(hash, out List<TraceSpec>? list)) chosen[hash] = list = [];
            list.Add(new TraceSpec(best.Start, best.Length, branches.ToArray()));
        }

        // Known codes: the most permutations saved per byte the guest holds.
        HashSet<ValueHash256> known = [];
        long knownBytes = 0;
        foreach ((ValueHash256 hash, CodeStats code) in stats.Codes
            .Where(c => c.Value.WitnessBlocks >= minBlocks && c.Value.Code.Length >= MinKnownCodeLength)
            .OrderByDescending(c => (double)c.Value.WitnessBlocks * (c.Value.Code.Length / KeccakRate + 1) / c.Value.Code.Length))
        {
            if (knownBytes + code.Code.Length > maxKnownBytes) continue;
            known.Add(hash);
            knownBytes += code.Code.Length;
        }

        List<ProfiledCode> profile = [];
        foreach (ValueHash256 hash in chosen.Keys.Union(known))
        {
            TraceSpec[] specs = chosen.TryGetValue(hash, out List<TraceSpec>? list) ? list.OrderBy(t => t.Start).ToArray() : [];
            profile.Add(new ProfiledCode(hash.ToByteArray(), stats.Codes[hash].Code, known.Contains(hash), specs));
        }

        Stateless.AotGenerator.GuestProfile.Write(output, profile);
        Console.WriteLine($"{stats.Blocks} blocks profiled; {traces} of {candidates.Count} traces in {chosen.Count} codes, {ops} instructions, " +
            $"~{rows:N0} ROM rows, saving {100.0 * saved / Math.Max(1, allDispatches):F1}% of the dispatches; " +
            $"{known.Count} known codes, {knownBytes:N0} bytes; written to {output}");
        return 0;
    }

    private static double Score(Candidate c) => c.Rows == 0 ? 0 : c.Saved / c.Rows;

    /// <summary>Which way the conditional jump at <paramref name="pc"/> went more often: <see langword="true"/> when it
    /// jumped. A fall-through position that is no jump destination is reached only by falling through.</summary>
    private static bool? Hotter(CodeMap map, long[] counts, int pc)
    {
        long runs = counts[pc];
        if (runs == 0) return null;
        int fall = pc + 1;
        long fell = fall < counts.Length ? counts[fall] : 0;
        if (map.Destinations.Contains(fall)) fell = Math.Min(fell, runs);
        return runs - fell >= fell;
    }

    /// <summary>Sets how far the trace is worth taking and what it saves, from the runs still entering its start.</summary>
    private static void Evaluate(Candidate c, long[] counts, CodeMap map, Dictionary<int, double> entries)
    {
        Segment trace = c.Trace;
        double flow = entries.TryGetValue(c.Start, out double e) ? e : 0;
        double entering = flow;
        double[] flows = new double[trace.Ops.Length];
        int length = 0;
        int exits = 0;
        double saved = 0;
        for (int i = 0; i < trace.Ops.Length; i++)
        {
            Op op = trace.Ops[i];
            flow = Math.Min(flow, counts[op.Pc]);
            if (flow < MinFlow * entering || flow <= 0) break;
            flows[i] = flow;
            length = i + 1;
            if (i > 0) saved += flow;
            bool last = i == trace.Ops.Length - 1;
            if (op.Opcode is Opcodes.MLoad or Opcodes.MStore or Opcodes.CallDataLoad) exits++;
            if (op.Opcode == Opcodes.JumpI && !(last && trace.End == SegmentEnd.JumpI))
            {
                exits++;
                long runs = counts[op.Pc];
                int fall = op.Pc + 1;
                long fell = fall < counts.Length ? counts[fall] : 0;
                if (map.Destinations.Contains(fall)) fell = Math.Min(fell, runs);
                double share = runs == 0 ? 0 : (trace.Follow[i] ? runs - fell : fell) / (double)runs;
                flow *= share;
            }
        }

        c.Length = length;
        c.Flows = flows;
        c.Saved = saved;
        c.Rows = Rows(length, exits);
    }
}
