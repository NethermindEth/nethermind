using System.Buffers.Binary;
using System.Diagnostics;

/// <summary>
/// The repeatable bytes of the reference timing programs in benchmarks/native (SplitMix64). A benchmark that takes
/// its seed and messages from here signs the same messages with the same key as the reference does, so a search
/// for a randomizer or a counter takes the same number of attempts on both sides.
/// </summary>
internal sealed class ReferenceStream(ulong state)
{
    private ulong _state = state;

    internal byte[] Bytes32()
    {
        byte[] output = new byte[32];
        for (int i = 0; i < 32; i += 8)
        {
            ulong z = _state += 0x9E3779B97F4A7C15;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(i), z ^ (z >> 31));
        }
        return output;
    }
}

/// <summary>The timing loop that every benchmark file uses.</summary>
internal static class Bench
{
    /// <summary>Pins the process to one logical processor when NETHERMIND_PQ_BENCH_PROCESSOR names it.</summary>
    internal static void PinProcessor()
    {
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("NETHERMIND_PQ_BENCH_PROCESSOR") is string processor)
            Process.GetCurrentProcess().ProcessorAffinity = (nint)(1L << int.Parse(processor));
    }

    /// <summary>
    /// Returns the best time of one call in microseconds: warm-up, then the fastest of several rounds, each long
    /// enough to be measured. Returns NaN when there is nothing to call.
    /// </summary>
    internal static double Time(Action? action)
    {
        if (action is null) return double.NaN;
        // Warm up twice with a pause between: the runtime compiles the optimised code in the background a moment
        // after the first calls, and the first rows of a run would otherwise be timed on the unoptimised code.
        double warm = BenchmarkOptions.Quick ? 0.1 : 0.4;
        long start = Stopwatch.GetTimestamp();
        int calls = 0;
        do { action(); calls++; } while (Stopwatch.GetElapsedTime(start).TotalSeconds < warm || calls < 3);
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds / calls;
        if (seconds < 0.25)
        {
            Thread.Sleep(250);
            start = Stopwatch.GetTimestamp();
            calls = 0;
            do { action(); calls++; } while (Stopwatch.GetElapsedTime(start).TotalSeconds < warm / 2 || calls < 2);
            seconds = Stopwatch.GetElapsedTime(start).TotalSeconds / calls;
        }
        int count = Math.Clamp((int)(0.01 / seconds), 1, 1_000_000);
        int rounds = seconds > 0.5 ? 3 : BenchmarkOptions.Quick ? 7 : 21;
        double best = double.PositiveInfinity;
        for (int round = 0; round < rounds; round++)
        {
            long before = Stopwatch.GetTimestamp();
            for (int i = 0; i < count; i++) action();
            best = Math.Min(best, Stopwatch.GetElapsedTime(before).TotalMicroseconds / count);
        }
        return best;
    }

    /// <summary>
    /// Returns the mean time of one call in microseconds over a fixed number of calls. For operations whose cost
    /// is random (a search), where the fastest round would say nothing.
    /// </summary>
    internal static double Mean(Action? action, int calls)
    {
        if (action is null) return double.NaN;
        for (int i = 0; i < 3; i++) action();
        Thread.Sleep(250);
        action();
        long before = Stopwatch.GetTimestamp();
        for (int i = 0; i < calls; i++) action();
        return Stopwatch.GetElapsedTime(before).TotalMicroseconds / calls;
    }

    /// <summary>Like <see cref="Row"/>, with the mean over a fixed number of calls instead of the best round.</summary>
    internal static void MeanRow(string name, int calls, params Action?[] actions)
    {
        if (!BenchmarkOptions.Matches(name)) return;
        Console.WriteLine(name + "," + string.Join(",", actions.Select(a => Mean(a, calls).ToString("F3", System.Globalization.CultureInfo.InvariantCulture))));
    }

    /// <summary>Prints a table header: the operation, then one column per implementation.</summary>
    internal static void Header(string title, params string[] columns)
    {
        Console.WriteLine();
        Console.WriteLine($"## {title}");
        Console.WriteLine("operation," + string.Join(",", columns));
    }

    /// <summary>Times each implementation of one operation and prints a row. A null action prints NaN.</summary>
    internal static void Row(string name, params Action?[] actions)
    {
        if (!BenchmarkOptions.Matches(name)) return;
        Console.WriteLine(name + "," + string.Join(",", actions.Select(a => Time(a).ToString("F3", System.Globalization.CultureInfo.InvariantCulture))));
    }
}
