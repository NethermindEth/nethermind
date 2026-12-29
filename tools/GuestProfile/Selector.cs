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

        /// <summary>Per instruction of the first <see cref="Length"/>: the runs still on the trace there.</summary>
        public double[] Flows { get; } = new double[trace.Ops.Length];

        /// <summary>Per instruction of the first <see cref="Length"/>: the dispatches the trace saves there.</summary>
        public double[] Gains { get; } = new double[trace.Ops.Length];
    }

    /// <summary>What the chosen traces of one code leave to choose from.</summary>
    /// <param name="Entries">By trace start: the runs that still enter it by dispatch.</param>
    /// <param name="Skipped">By position: the runs that no longer dispatch there, as a chosen trace runs through it.</param>
    /// <param name="Chosen">The starts of the chosen traces.</param>
    private sealed record Left(Dictionary<int, double> Entries, Dictionary<int, double> Skipped, HashSet<int> Chosen);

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
        List<Left> left = [];
        List<Candidate> candidates = [];
        long allDispatches = stats.InitCodeRuns;
        foreach ((ValueHash256 hash, CodeStats code) in stats.Codes)
        {
            if (code.Counts is not { } counts) continue;
            // Every code counts towards the whole, the ones too rare to trace too.
            allDispatches += ProfileStats.Total(counts);
            // Statistics from before version 3 count init code too, which no witness carries and no trace can run in.
            if (code.ExecutedBlocks < minBlocks || code.WitnessBlocks == 0) continue;
            CodeMap map = new(code.Code);
            int index = codes.Count;
            codes.Add((hash, code, map));
            Left open = new([], [], []);
            left.Add(open);
            foreach (int start in Segments.TraceStarts(code.Code))
            {
                if (counts[start] < MinEntries || open.Entries.ContainsKey(start)) continue;
                open.Entries[start] = counts[start];
                Segment trace = Segments.Trace(map, start, Segments.MaxTraceOps, pc => Hotter(map, counts, pc));
                if (trace.Ops.Length >= 2) candidates.Add(new Candidate(index, start, trace));
            }
        }

        // In a fixed order, as the statistics hold the codes in the order their blocks arrived: where the budget cuts
        // through equal scores, the queue's order decides which traces make it.
        candidates.Sort((a, b) =>
        {
            int order = codes[a.Code].Hash.CompareTo(codes[b.Code].Hash);
            return order != 0 ? order : a.Start.CompareTo(b.Start);
        });

        PriorityQueue<Candidate, double> queue = new();
        foreach (Candidate candidate in candidates)
        {
            Evaluate(candidate, codes[candidate.Code].Stats.Counts!, codes[candidate.Code].Map, left[candidate.Code]);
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
            Left open = left[best.Code];
            Evaluate(best, counts, map, open);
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
                if (i == 0) continue;

                // Runs that stay on this trace no longer enter the starts it passes, nor dispatch where it runs.
                if (open.Entries.TryGetValue(op.Pc, out double entering)) open.Entries[op.Pc] = Math.Max(0, entering - best.Flows[i]);
                open.Skipped[op.Pc] = open.Skipped.GetValueOrDefault(op.Pc) + best.Gains[i];
            }

            open.Chosen.Add(best.Start);
            ValueHash256 hash = codes[best.Code].Hash;
            if (!chosen.TryGetValue(hash, out List<TraceSpec>? list)) chosen[hash] = list = [];
            list.Add(new TraceSpec(best.Start, best.Length, branches.ToArray()));
        }

        // Known codes: the most permutations saved per byte the guest holds.
        List<(ValueHash256 Hash, int Length, double Worth)> knowable = [];
        foreach ((ValueHash256 hash, CodeStats code) in stats.Codes)
        {
            if (code.WitnessBlocks < minBlocks || code.Code.Length < MinKnownCodeLength) continue;
            knowable.Add((hash, code.Code.Length, (double)code.WitnessBlocks * (code.Code.Length / KeccakRate + 1) / code.Code.Length));
        }

        knowable.Sort(static (a, b) => b.Worth != a.Worth ? b.Worth.CompareTo(a.Worth) : a.Hash.CompareTo(b.Hash));
        HashSet<ValueHash256> known = [];
        long knownBytes = 0;
        foreach ((ValueHash256 hash, int length, _) in knowable)
        {
            if (knownBytes + length > maxKnownBytes) continue;
            known.Add(hash);
            knownBytes += length;
        }

        List<ProfiledCode> profile = [];
        foreach ((ValueHash256 hash, List<TraceSpec> list) in chosen)
        {
            list.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            profile.Add(new ProfiledCode(hash.ToByteArray(), stats.Codes[hash].Code, known.Contains(hash), list.ToArray()));
        }

        foreach (ValueHash256 hash in known)
        {
            if (!chosen.ContainsKey(hash)) profile.Add(new ProfiledCode(hash.ToByteArray(), stats.Codes[hash].Code, true, []));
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

    /// <summary>Sets how far the trace is worth taking and what it saves, from the runs still entering its start and
    /// what the traces chosen before it already save.</summary>
    /// <remarks>
    /// <para>
    /// The trace ends before the start of a trace chosen earlier: the runs it carries there enter that trace by dispatch,
    /// so what that trace saves stays as counted, and its instructions are not compiled again. Running on through it would
    /// take those runs off it, and the trace would have to save again all that the other one saved for them.
    /// </para>
    /// <para>
    /// A position counts only the runs that still dispatch there, as a trace chosen earlier that runs through it saved
    /// the rest. The trace also ends after its last instruction that saves anything, as the ones past it would take rows
    /// for nothing.
    /// </para>
    /// </remarks>
    private static void Evaluate(Candidate c, long[] counts, CodeMap map, Left open)
    {
        Segment trace = c.Trace;
        double flow = open.Entries.TryGetValue(c.Start, out double e) ? e : 0;
        double entering = flow;
        int length = 0, exits = 0, usedExits = 0;
        double saved = 0;
        for (int i = 0; i < trace.Ops.Length; i++)
        {
            Op op = trace.Ops[i];
            if (i > 0 && open.Chosen.Contains(op.Pc)) break;
            flow = Math.Min(flow, counts[op.Pc]);
            if (flow < MinFlow * entering || flow <= 0) break;
            c.Flows[i] = flow;
            double gain = i == 0 ? 0 : Math.Min(flow, Math.Max(0, counts[op.Pc] - open.Skipped.GetValueOrDefault(op.Pc)));
            c.Gains[i] = gain;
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

            if (i == 0 || gain > 0)
            {
                saved += gain;
                length = i + 1;
                usedExits = exits;
            }
        }

        c.Length = length;
        c.Saved = saved;
        c.Rows = Rows(length, usedExits);
    }
}
