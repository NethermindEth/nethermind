// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using Microsoft.Diagnostics.NETCore.Client;
using Nethermind.Tools.ProfilingMcp.Analysis;
using Nethermind.Tools.ProfilingMcp.EventPipe;
using Nethermind.Tools.ProfilingMcp.Native;
using NUnit.Framework;

namespace Nethermind.Tools.ProfilingMcp.Test;

public class NativeSamplerTests
{
    private const string PerfScript = """
        .NET TP Worker   19855
        	    7f0000001010 [unknown] (/memfd:doublemapper (deleted))
        	    7f0000002020 rocksdb::DBImpl::GetImpl(rocksdb::ReadOptions const&, rocksdb::Slice const&) (/nethermind/librocksdb.so)
        	    7f0000003030 [unknown] (/usr/share/dotnet/libcoreclr.so)
        	    7f0000003040 [unknown] (/usr/share/dotnet/libcoreclr.so)
        	    ffffffffaa1ff0f8 [unknown] ([unknown])

        .NET TP Worker   19856
        	    7f0000001010 instance void [Nethermind.Db.Rocks] Nethermind.Db.Rocks.DbOnTheRocks::GetNativeSlice()[OptimizedTier1] (/tmp/perf-19855.map)
        	    7f0000002020 rocksdb::DBImpl::GetImpl(rocksdb::ReadOptions const&, rocksdb::Slice const&) (/nethermind/librocksdb.so)
        	    7f0000003030 [unknown] (/usr/share/dotnet/libcoreclr.so)
        	    7f0000003040 [unknown] (/usr/share/dotnet/libcoreclr.so)
        	    ffffffffaa1ff0f8 [unknown] ([unknown])

        rocksdb:low 300
        	    7f0000009000 [unknown] (/memfd:doublemapper (deleted))

        """;

    [Test]
    public void Folds_perf_script_samples_outermost_first_with_jit_names()
    {
        JitMap jit = JitMap.Parse(["0x7f0000001000 100 instance void [Nethermind.Db.Rocks] Nethermind.Db.Rocks.DbOnTheRocks::GetNativeSlice()[OptimizedTier1]"]);
        PerfScriptFolder folder = new(jit);
        foreach (string line in PerfScript.Split('\n'))
            folder.Add(line.TrimEnd('\r'));

        Assert.That(folder.Fold(), Is.EqualTo(new[]
        {
            "[thread .NET TP Worker];[kernel];[libcoreclr.so];librocksdb.so!rocksdb::DBImpl::GetImpl;Nethermind.Db.Rocks.DbOnTheRocks.GetNativeSlice 2",
            "[thread rocksdb:low];[memfd:doublemapper] 1",
        }));
    }

    [Test]
    public void Finds_the_jit_range_containing_an_address()
    {
        JitMap jit = JitMap.Parse(["0x1000 10 void [A] A::M1()", "0x1004 fffffffffffffff0 void [W] Wraps::M()", "2000 10 void [B] B::M2()", "not a line", "0x3000 0 void [E] Empty::M()"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(jit.Count, Is.EqualTo(2));
            Assert.That(jit.Find(0x1000), Is.EqualTo("A.M1"));
            Assert.That(jit.Find(0x1008), Is.EqualTo("A.M1"));
            Assert.That(jit.Find(0x200f), Is.EqualTo("B.M2"));
            Assert.That(jit.Find(0x2010), Is.Null);
            Assert.That(jit.Find(0x0fff), Is.Null);
        }
    }

    [TestCase(JitMap.MaxFileBytes, JitMap.MaxRanges, null)]
    [TestCase(50L, JitMap.MaxRanges, "bytes")]
    [TestCase(JitMap.MaxFileBytes, 2, "entries")]
    public void Reads_a_perf_map_only_within_its_limits(long maxBytes, int maxRanges, string? refusal)
    {
        string map = Path.Combine(Path.GetTempPath(), $"perf-{Guid.NewGuid():N}.map");
        File.WriteAllLines(map, ["0x1000 10 void [A] A::M1()", "0x2000 10 void [B] B::M2()", "0x3000 10 void [C] C::M3()"]);
        try
        {
            if (refusal is null)
                Assert.That(JitMap.Load(map, maxBytes, maxRanges).Count, Is.EqualTo(3));
            else
                Assert.That(() => JitMap.Load(map, maxBytes, maxRanges), Throws.InstanceOf<InvalidDataException>().With.Message.Contains(refusal));
        }
        finally
        {
            File.Delete(map);
        }
    }

    [Test]
    public void Reads_folded_stacks_as_cpu_time_per_method()
    {
        IReadOnlyList<FunctionStat> functions = FoldedStacks.Read(["[thread a];Main;Work 30", "[thread a];Main 10", "[thread b];Work 5", "malformed"]);
        Dictionary<string, (double Total, double Own)> times = functions.ToDictionary(static f => f.Name, static f => (f.TotalTime, f.OwnTime));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(times["Work"], Is.EqualTo((35d, 35d)));
            Assert.That(times["Main"], Is.EqualTo((40d, 10d)));
            Assert.That(times["[thread a]"], Is.EqualTo((40d, 0d)));
            Assert.That(functions.Single(static f => f.Name == "Work").CallStacks.Select(static s => string.Join(";", s.Frames)),
                Is.EquivalentTo(new[] { "[thread a];Main;Work", "[thread b];Work" }));
        }
    }

    [TestCase("instance void [Nethermind.Db.Rocks] Nethermind.Db.Rocks.DbOnTheRocks+RocksDbWriteBatch::PutSpan(valuetype [System.Runtime]System.ReadOnlySpan`1<uint8>)[OptimizedTier1]",
        ExpectedResult = "Nethermind.Db.Rocks.DbOnTheRocks+RocksDbWriteBatch.PutSpan")]
    [TestCase("instance valuetype System.ReadOnlySpan`1<!0> [System.Private.CoreLib] System.ReadOnlySpan`1[Nethermind.Core.Crypto.ValueHash256]::Slice(int32,int32)[OptimizedTier1]",
        ExpectedResult = "System.ReadOnlySpan`1.Slice")]
    [TestCase("instance void [Nethermind.Consensus] Scheduler.Activity`1+<Do>d__14[System.Int32]::MoveNext()[Optimized]",
        ExpectedResult = "Scheduler.Activity`1+<Do>d__14.MoveNext")]
    public string Names_jit_compiled_methods_as_eventpipe_does(string perfMapName) => JitMap.CleanMethodName(perfMapName);

    [TestCase("rocksdb::DB::Get(rocksdb::ReadOptions const&)", ExpectedResult = "rocksdb::DB::Get")]
    [TestCase("std::function<void ()>::operator()() const", ExpectedResult = "std::function<void ()>::operator()")]
    [TestCase("Foo::operator()(int)", ExpectedResult = "Foo::operator()")]
    [TestCase("memcpy", ExpectedResult = "memcpy")]
    public string Drops_native_parameter_lists(string symbol) => PerfScriptFolder.NativeName(symbol);

    [TestCase(null, null, false, ExpectedResult = false)]
    [TestCase("DOTNET_PerfMapEnabled", "1", false, ExpectedResult = true)]
    [TestCase("COMPlus_PerfMapEnabled", "3", false, ExpectedResult = true)]
    [TestCase("DOTNET_PerfMapEnabled", "0", false, ExpectedResult = false)]
    [TestCase("DOTNET_PerfMapEnabled", "2", false, ExpectedResult = false)]
    [TestCase(null, null, true, ExpectedResult = true)]
    public bool Leaves_a_perf_map_alone_that_was_on_before(string? variable, string? value, bool mapWritten) =>
        NativeSampler.PerfMapAlreadyOn(variable is null ? [] : new Dictionary<string, string> { [variable] = value! }, mapWritten);

    [TestCase(null, null, false, ExpectedResult = false)]
    [TestCase("DOTNET_PerfMapEnabled", "2", false, ExpectedResult = true)]
    [TestCase("COMPlus_PerfMapEnabled", "1", false, ExpectedResult = true)]
    [TestCase("DOTNET_PerfMapEnabled", "3", false, ExpectedResult = false)]
    [TestCase(null, null, true, ExpectedResult = true)]
    public bool Leaves_the_map_on_for_a_process_that_writes_jit_dumps(string? variable, string? value, bool jitDumpWritten) =>
        NativeSampler.WritesJitDumps(variable is null ? [] : new Dictionary<string, string> { [variable] = value! }, jitDumpWritten);

    [TestCase(-300.0, ExpectedResult = false)]
    [TestCase(-0.5, ExpectedResult = false)]
    [TestCase(0.5, ExpectedResult = false, Description = "the start time is known to within a second, so this may be an earlier process's map")]
    [TestCase(300.0, ExpectedResult = true)]
    [TestCase(null, ExpectedResult = false)]
    public bool Tells_a_map_of_the_running_process_from_one_an_earlier_process_left(double? writtenSecondsAfterStart)
    {
        DateTime started = DateTime.UtcNow;
        string map = Path.Combine(Path.GetTempPath(), $"perf-{Guid.NewGuid():N}.map");
        try
        {
            if (writtenSecondsAfterStart is { } seconds)
            {
                File.WriteAllText(map, "");
                File.SetLastWriteTimeUtc(map, started.AddSeconds(seconds));
            }

            return NativeSampler.WrittenSince(map, started);
        }
        finally
        {
            File.Delete(map);
        }
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task Refuses_a_fifo_at_the_perf_map_path_without_waiting_on_it(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Makes the FIFO with mkfifo, on Linux.");

        string fifo = Path.Combine(Path.GetTempPath(), $"perf-{Guid.NewGuid():N}.map");
        using (Process mkfifo = Process.Start("mkfifo", [fifo])!)
            await mkfifo.WaitForExitAsync(cancellationToken);
        try
        {
            // Opening it as a plain file would wait for a writer that never comes.
            Task load = Task.Run(() => JitMap.Load(fifo), CancellationToken.None);

            Assert.That(async () => await load.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken), Throws.InstanceOf<InvalidDataException>());
        }
        finally
        {
            File.Delete(fifo);
        }
    }

    [Test]
    public void Deletes_a_recording_with_the_copy_perf_kept_of_a_failed_one()
    {
        string data = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.perf.data");
        File.WriteAllText(data, "");
        File.WriteAllText(data + ".old", "");

        NativeSampler.DeleteRecording(data);

        Assert.That(File.Exists(data) || File.Exists(data + ".old"), Is.False);
    }

    [TestCase(null, ExpectedResult = "/proc/7/root/tmp/perf-7.map")]
    [TestCase("/data/maps/", ExpectedResult = "/proc/7/root/data/maps/perf-7.map")]
    [TestCase("/", ExpectedResult = "/proc/7/root/perf-7.map")]
    [TestCase("maps", ExpectedResult = "/proc/7/cwd/maps/perf-7.map")]
    public string Finds_the_perf_map_where_the_runtime_writes_it(string? jitDumpPath) =>
        NativeSampler.PerfMapPath(7, jitDumpPath is null
            ? new Dictionary<string, string> { ["TMPDIR"] = "/elsewhere" }
            : new Dictionary<string, string> { ["TMPDIR"] = "/elsewhere", ["DOTNET_PerfMapJitDumpPath"] = jitDumpPath });

    [Test]
    [CancelAfter(120_000)]
    public async Task Keeps_a_perf_map_that_was_on_before_the_sample(CancellationToken cancellationToken)
    {
        RequirePerf();

        DiagnosticsClient runtime = new(Environment.ProcessId);
        runtime.EnablePerfMap(PerfMapType.PerfMap);
        string output = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}{NativeSampler.Extension}");
        string? perfMap = null;
        try
        {
            (string PerfMap, int Methods, bool LeftOn)? jit = await NativeSampler.CollectAsync(Environment.ProcessId, TimeSpan.FromSeconds(1), output, cancellationToken);
            perfMap = jit?.PerfMap;

            using (Assert.EnterMultipleScope())
            {
                Assert.That(jit?.Methods, Is.GreaterThan(0));
                Assert.That(perfMap, Does.Exist);
            }
        }
        finally
        {
            runtime.DisablePerfMap();
            File.Delete(output);
            if (perfMap is not null)
                File.Delete(perfMap);
        }
    }

    [Test]
    [CancelAfter(120_000)]
    public async Task Leaves_out_children_the_process_starts_during_the_sample(CancellationToken cancellationToken)
    {
        RequirePerf();

        // A busy parent that starts a busy child of another name once told to, after perf has attached.
        string started = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using Process parent = Process.Start("sh", ["-c", "while [ ! -e \"$0\" ]; do :; done; yes >/dev/null & while :; do :; done", started]);
        string output = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}{NativeSampler.Extension}");
        try
        {
            Task sampling = NativeSampler.CollectAsync(parent.Id, TimeSpan.FromSeconds(3), output, cancellationToken);
            // perf record -p of the parent, which starts sampling once it has attached.
            string target = $"\0-p\0{parent.Id.ToString(CultureInfo.InvariantCulture)}\0";
            while (!Directory.EnumerateDirectories("/proc").Any(process => ReadCommandLine(process) is { } line && line.Contains("perf\0record\0", StringComparison.Ordinal) && line.Contains(target, StringComparison.Ordinal)))
            {
                if (sampling.IsCompleted)
                {
                    await sampling;
                    Assert.Fail("Recording finished before the child workload started.");
                }
                await Task.Delay(50, cancellationToken);
            }
            await Task.Delay(500, cancellationToken);
            await File.WriteAllTextAsync(started, "", cancellationToken);
            await sampling;

            Dictionary<string, long> byThread = [];
            foreach (string line in File.ReadLines(output))
            {
                string thread = line[..line.IndexOf(']')];
                byThread[thread] = byThread.GetValueOrDefault(thread) + long.Parse(line[(line.LastIndexOf(' ') + 1)..], CultureInfo.InvariantCulture);
            }

            using (Assert.EnterMultipleScope())
            {
                Assert.That(byThread.GetValueOrDefault("[thread sh"), Is.Positive, "the parent's own samples were lost");
                Assert.That(byThread.GetValueOrDefault("[thread yes"), Is.Zero, "the child's samples were charged to its parent");
            }
        }
        finally
        {
            parent.Kill(entireProcessTree: true);
            File.Delete(output);
            File.Delete(started);
        }

        static string? ReadCommandLine(string process)
        {
            try
            {
                return File.ReadAllText(Path.Combine(process, "cmdline"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    [Test]
    public void Reads_libraries_through_the_root_of_the_process_it_samples()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Ignore("Needs /proc.");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(NativeSampler.ScriptArguments(Environment.ProcessId, "data"), Is.SupersetOf(new[] { "--pid", "--symfs", $"/proc/{Environment.ProcessId}/root" }));
            Assert.That(NativeSampler.ScriptArguments(int.MaxValue, "data"), Does.Not.Contain("--symfs"));
        }
    }

    private static void RequirePerf()
    {
        string? path = Environment.GetEnvironmentVariable("PATH");
        if (!OperatingSystem.IsLinux() || path is null || !path.Split(':').Any(static folder => File.Exists(Path.Combine(folder, "perf"))))
            Assert.Ignore("perf runs on Linux only and is not installed here.");
        // Above 2, only root, or a process with CAP_PERFMON, may record even its own processes.
        if (Environment.UserName != "root" && int.Parse(File.ReadAllText("/proc/sys/kernel/perf_event_paranoid")) > 2)
            Assert.Ignore("perf_event_paranoid does not allow this user to record.");
    }

    private const string KernelSymbolWarning = "Couldn't record kernel reference relocation symbol\nSymbol resolution may be skewed if relocation was used (e.g. kexec).\nCheck /proc/kallsyms permission or run as root.";

    [TestCase(0, 255, KernelSymbolWarning, 1)]
    [TestCase(NativeSampler.RecordAttempts - 1, 255, KernelSymbolWarning, NativeSampler.RecordAttempts)]
    [TestCase(NativeSampler.RecordAttempts, 255, KernelSymbolWarning, NativeSampler.RecordAttempts)]
    [TestCase(1, 255, "", 2)]
    [TestCase(1, 255, "Error:\nNo permission to enable cpu-clock event.", 1)]
    [TestCase(1, 129, KernelSymbolWarning, 1)]
    public async Task Starts_perf_again_only_when_it_failed_to_attach(int failures, int exitCode, string error, int expectedAttempts)
    {
        int attempts = 0;
        Task Record() => ++attempts <= failures ? throw new PerfFailedException($"perf record failed with exit code {exitCode}: {error}", exitCode, error) : Task.CompletedTask;

        Task recording = NativeSampler.RecordAsync(Record, TimeSpan.MaxValue, TimeSpan.Zero, CancellationToken.None);

        if (failures < expectedAttempts)
            await recording;
        else if (NativeSampler.FailedToAttach(exitCode, error))
            Assert.That(async () => await recording, Throws.InvalidOperationException.With.Message.Contains($"failed {failures} times"));
        else
            Assert.That(async () => await recording, Throws.InstanceOf<PerfFailedException>());
        Assert.That(attempts, Is.EqualTo(expectedAttempts));
    }

    [Test]
    public void Reports_a_failure_late_in_the_window_without_recording_again()
    {
        int attempts = 0;
        Task Record()
        {
            attempts++;
            throw new PerfFailedException("perf record failed with exit code 255", 255, KernelSymbolWarning);
        }

        Assert.That(async () => await NativeSampler.RecordAsync(Record, TimeSpan.Zero, TimeSpan.Zero, CancellationToken.None), Throws.InstanceOf<PerfFailedException>());
        Assert.That(attempts, Is.EqualTo(1));
    }

    [Test]
    public void Hides_lock_and_gc_waits_from_hotspots_but_names_them()
    {
        string root = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}");
        string stacks = Path.Combine(root, $"waits{NativeSampler.Extension}");
        Directory.CreateDirectory(root);
        File.WriteAllLines(stacks,
        [
            "[thread a];Main;System.Threading.Monitor.Enter_Slowpath 20",
            "[thread b];Main;System.Threading.Lock.TryEnterSlow 5",
            "[thread c];Main;System.Threading.Thread.<PollGC>g__PollGCWorker|67_0 35",
            "[thread d];Main;Work 40",
        ]);
        try
        {
            string hotspots = new TraceTools(new NetTraceReader(), WorkspacePaths.At(root)).Hotspots(stacks, exclude: @"^\[thread ");

            using (Assert.EnterMultipleScope())
            {
                Assert.That(hotspots, Does.Contain("Hidden: 60.0 ms").And.Contain("25.0 ms waiting for locks").And.Contain("35.0 ms waiting for GCs"));
                Assert.That(hotspots, Does.Not.Contain("Enter_Slowpath").And.Not.Contain("TryEnterSlow").And.Not.Contain("PollGCWorker"));
                Assert.That(hotspots, Does.Contain("100.0 %").And.Contain("Work"), "the only remaining own time is the work");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task Leaves_no_report_behind_when_cancelled()
    {
        string root = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}");
        string stacks = Path.Combine(root, $"work{NativeSampler.Extension}");
        Directory.CreateDirectory(root);
        File.WriteAllLines(stacks, ["[thread a];Main;Work 40"]);
        TraceTools tools = new(new NetTraceReader(), WorkspacePaths.At(root));
        try
        {
            using CancellationTokenSource cancelled = new();
            await cancelled.CancelAsync();

            Assert.That(async () => await tools.ReportAsync(stacks, "report.html", cancellationToken: cancelled.Token), Throws.InstanceOf<OperationCanceledException>());
            using (Assert.EnterMultipleScope())
            {
                Assert.That(Directory.GetFiles(root, "report.html*", SearchOption.AllDirectories), Is.Empty);
                Assert.That(await tools.ReportAsync(stacks, "report.html"), Does.StartWith("Report written"), "a retry with the same name");
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public void Keeps_the_innermost_frames_of_a_deep_stack()
    {
        string stack = string.Join(";", Enumerable.Range(0, FoldedStacks.MaxFrames + 100).Select(static i => $"f{i}"));

        IReadOnlyList<FunctionStat> functions = FoldedStacks.Read([$"{stack} 3"]);
        CallStackStat inner = functions.Single(static f => f.Name == $"f{FoldedStacks.MaxFrames + 99}").CallStacks.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(inner.Frames, Has.Count.EqualTo(FoldedStacks.MaxFrames));
            Assert.That(inner.Frames[0], Is.EqualTo("[101 outer frames]"));
            Assert.That(inner.OwnTime, Is.EqualTo(3));
        }
    }

    [TestCase("6.6.87.2-microsoft-standard-WSL2", ExpectedResult = true)]
    [TestCase("5.8.0", ExpectedResult = true)]
    [TestCase("5.4.0-150-generic", ExpectedResult = false)]
    [TestCase("", ExpectedResult = false)]
    public bool Grants_perfmon_from_kernel_5_8(string kernelVersion) => ContainerSidecar.HasPerfmon(kernelVersion);
}
