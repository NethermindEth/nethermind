// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nethermind.Blockchain.Data;
using Nethermind.Core.Test.IO;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using NSubstitute;
using NUnit.Framework;
using Testably.Abstractions;

namespace Nethermind.Blockchain.Test.Data;

[Parallelizable(ParallelScope.All)]
public class FileLocalDataSourceTests
{
    // Reloads run on timer ticks from the thread pool, which a parallel test run can starve for well over a second.
    private const int ReloadWaitTime = 5_000;

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void correctly_reads_existing_file()
    {
        using TempPath tempFile = TempPath.GetTempFile();
        File.WriteAllText(tempFile.Path, GenerateStringJson("A", "B", "C"));
        // var x = new EthereumJsonSerializer().Serialize(new string []{"A", "B", "C"});
        using FileLocalDataSource<string[]> fileLocalDataSource = new(tempFile.Path, new EthereumJsonSerializer(), new RealFileSystem(), LimboLogs.Instance);
        Assert.That(fileLocalDataSource.Data, Is.EqualTo(new[] { "A", "B", "C" }));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void correctly_reads_existing_value_type_file()
    {
        using TempPath tempFile = TempPath.GetTempFile();
        File.WriteAllText(tempFile.Path, "42");
        using FileLocalDataSource<int> fileLocalDataSource = new(tempFile.Path, new EthereumJsonSerializer(), new RealFileSystem(), LimboLogs.Instance);
        Assert.That(fileLocalDataSource.Data, Is.EqualTo(42));
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task correctly_updates_from_existing_file()
    {
        using TempPath tempFile = TempPath.GetTempFile();
        await File.WriteAllTextAsync(tempFile.Path, GenerateStringJson("A"));
        int interval = 30;
        SemaphoreSlim handle = new(0);
        using FileLocalDataSource<string[]> fileLocalDataSource = new(tempFile.Path, new EthereumJsonSerializer(), new RealFileSystem(), LimboLogs.Instance, interval);
        int changedRaised = 0;
        fileLocalDataSource.Changed += (sender, args) =>
        {
            Interlocked.Increment(ref changedRaised);
            handle.Release();
        };
        await File.WriteAllTextAsync(tempFile.Path, GenerateStringJson("C", "B"));
        await WaitForData(fileLocalDataSource, ["C", "B"], handle, () => Volatile.Read(ref changedRaised) >= 1);

        int afterFirst = Volatile.Read(ref changedRaised);
        await File.WriteAllTextAsync(tempFile.Path, GenerateStringJson("E", "F"));
        await WaitForData(fileLocalDataSource, ["E", "F"], handle, () => Volatile.Read(ref changedRaised) > afterFirst);
    }

    // Data is published before Changed is raised, so converged data alone does not mean the event has fired yet.
    private static async Task WaitForData(FileLocalDataSource<string[]> source, string[] expected, SemaphoreSlim handle, Func<bool>? changedRaised = null)
    {
        if (!await WaitForCondition(handle, () => source.Data is { } data && data.SequenceEqual(expected) && (changedRaised is null || changedRaised())))
            Assert.Fail($"Data did not converge to expected value with Changed raised within {ReloadWaitTime}ms");
    }

    private static async Task<bool> WaitForCondition(SemaphoreSlim handle, Func<bool> predicate)
    {
        TimeSpan slice = TimeSpan.FromMilliseconds(100);
        TimeSpan budget = TimeSpan.FromMilliseconds(ReloadWaitTime);
        while (budget > TimeSpan.Zero)
        {
            await handle.WaitAsync(slice);
            if (predicate()) return true;
            budget -= slice;
        }
        return false;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task correctly_updates_from_new_file()
    {
        using TempPath tempFile = TempPath.GetTempFile();
        SemaphoreSlim handle = new(0);
        using FileLocalDataSource<string[]> fileLocalDataSource = new(tempFile.Path, new EthereumJsonSerializer(), new RealFileSystem(), LimboLogs.Instance, 10);
        int changedRaised = 0;
        fileLocalDataSource.Changed += (sender, args) =>
        {
            Interlocked.Increment(ref changedRaised);
            handle.Release();
        };
        await File.WriteAllTextAsync(tempFile.Path, GenerateStringJson("A", "B"));
        await WaitForData(fileLocalDataSource, ["A", "B"], handle, () => Volatile.Read(ref changedRaised) >= 1);
    }

    private static string GenerateStringJson(params string[] items) => $"[{string.Join(", ", items.Select(static i => $"\"{i}\""))}]";

    [Test, MaxTime(Timeout.MaxTestTime)]
    public void loads_default_when_failed_loading_file()
    {
        using TempPath tempFile = TempPath.GetTempFile();
        using (File.Open(tempFile.Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            using FileLocalDataSource<string[]> fileLocalDataSource = new(tempFile.Path, new EthereumJsonSerializer(), new RealFileSystem(), LimboLogs.Instance);
            Assert.That(fileLocalDataSource.Data, Is.Null);
        }
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task retries_loading_file()
    {
        DateTime utcT0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        MockFileState state = new(new MockFile(Exists: true, GenerateStringJson("A", "B", "C"), utcT0, utcT0));
        SemaphoreSlim readFailed = new(0);
        int locked = 0;
        int failedReads = 0;
        IFileSystem fileSystem = CreateFileSystem(state, onRead: () =>
        {
            if (Volatile.Read(ref locked) == 0) return;
            Interlocked.Increment(ref failedReads);
            readFailed.Release();
            throw new IOException("The file is locked by another process.");
        });
        using FileLocalDataSource<string[]> fileLocalDataSource = new("file", new EthereumJsonSerializer(), fileSystem, LimboLogs.Instance, 10);
        SemaphoreSlim handle = new(0);
        fileLocalDataSource.Changed += (sender, args) => handle.Release();

        Volatile.Write(ref locked, 1);
        state.File = state.File with { Json = GenerateStringJson("A", "B", "C", "D"), UtcWriteTime = utcT0.AddSeconds(1) };
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(await WaitForCondition(readFailed, () => Volatile.Read(ref failedReads) >= 2), Is.True, "the locked file was not retried");
#pragma warning restore NUnit2045
        Assert.That(fileLocalDataSource.Data, Is.EqualTo(new[] { "A", "B", "C" }), "a failed read must keep the previous data");

        Volatile.Write(ref locked, 0);
        await WaitForData(fileLocalDataSource, ["A", "B", "C", "D"], handle);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task reloads_file_when_distinct_utc_write_times_have_the_same_local_time()
    {
        // A DST fold maps two UTC instants onto one local time, so only a local-time collision
        // distinguishes reading the write time in UTC from reading it in local time.
        DateTime utcT0 = new(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc);
        DateTime localFoldTime = new(2026, 10, 25, 1, 30, 0, DateTimeKind.Local);
        MockFileState state = new(new MockFile(Exists: true, GenerateStringJson("A"), utcT0, localFoldTime));
        SemaphoreSlim handle = new(0);
        using FileLocalDataSource<string[]> fileLocalDataSource = new("file", new EthereumJsonSerializer(), CreateFileSystem(state), LimboLogs.Instance, 10);
        fileLocalDataSource.Changed += (sender, args) => handle.Release();
        Assert.That(fileLocalDataSource.Data, Is.EqualTo(new[] { "A" }));

        state.File = state.File with { Json = GenerateStringJson("B"), UtcWriteTime = utcT0.AddHours(1) };

        await WaitForData(fileLocalDataSource, ["B"], handle);
    }

    [TestCase(false, TestName = "reloads_recreated_file_with_unchanged_write_time")]
    [TestCase(true, TestName = "reloads_recreated_default_value_with_unchanged_write_time")]
    [MaxTime(Timeout.MaxTestTime)]
    public async Task reloads_recreated_file_with_unchanged_write_time(bool initialValueIsDefault)
    {
        DateTime utcT0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        string initialJson = initialValueIsDefault ? "null" : GenerateStringJson("A");
        MockFileState state = new(new MockFile(Exists: true, initialJson, utcT0, utcT0));
        SemaphoreSlim handle = new(0);
        using FileLocalDataSource<string[]> fileLocalDataSource = new("file", new EthereumJsonSerializer(), CreateFileSystem(state), LimboLogs.Instance, 10);
        fileLocalDataSource.Changed += (sender, args) => handle.Release();
        Assert.That(fileLocalDataSource.Data, Is.EqualTo(initialValueIsDefault ? null : new[] { "A" }));

        state.File = state.File with { Exists = false };
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(await handle.WaitAsync(ReloadWaitTime), Is.True, "the deletion was not observed");
#pragma warning restore NUnit2045
        Assert.That(fileLocalDataSource.Data, Is.Null, "the deleted file must reset the data");

        state.File = state.File with { Json = GenerateStringJson("B"), Exists = true };

        await WaitForData(fileLocalDataSource, ["B"], handle);
    }

    [TestCase(-1, TestName = "reloads_atomically_replaced_file_with_older_write_time")]
    // Two writes within the file system's timestamp granularity share a write time.
    [TestCase(0, TestName = "reloads_file_rewritten_with_unchanged_write_time")]
    [MaxTime(Timeout.MaxTestTime)]
    public async Task reloads_replaced_file_regardless_of_write_time(int writeTimeShiftHours)
    {
        DateTime utcT0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        MockFileState state = new(new MockFile(Exists: true, GenerateStringJson("A"), utcT0, utcT0));
        SemaphoreSlim handle = new(0);
        using FileLocalDataSource<string[]> fileLocalDataSource = new("file", new EthereumJsonSerializer(), CreateFileSystem(state), LimboLogs.Instance, 10);
        fileLocalDataSource.Changed += (sender, args) => handle.Release();
        Assert.That(fileLocalDataSource.Data, Is.EqualTo(new[] { "A" }));

        state.File = state.File with
        {
            Json = GenerateStringJson("B"),
            UtcWriteTime = utcT0.AddHours(writeTimeShiftHours),
            LocalWriteTime = utcT0.AddHours(writeTimeShiftHours),
        };

        await WaitForData(fileLocalDataSource, ["B"], handle);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task skips_a_reload_while_another_one_is_in_progress()
    {
        // Overlapping reloads would publish each other's content and write time. A reload in
        // progress must make the ticks behind it skip the file entirely, not queue up on it.
        const int interval = 10;
        DateTime utcT0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        MockFileState state = new(new MockFile(Exists: false, GenerateStringJson("A"), utcT0, utcT0));
        TaskCompletionSource finishRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SemaphoreSlim readStarted = new(0);
        int reads = 0;
        IFileSystem fileSystem = CreateFileSystem(state, onRead: () =>
        {
            Interlocked.Increment(ref reads);
            readStarted.Release();
            finishRead.Task.GetAwaiter().GetResult();
        });

        // The file appears only after construction, so the blocking read happens on a tick.
        using FileLocalDataSource<string[]> fileLocalDataSource = new("file", new EthereumJsonSerializer(), fileSystem, LimboLogs.Instance, interval);
        SemaphoreSlim handle = new(0);
        fileLocalDataSource.Changed += (sender, args) => handle.Release();
        try
        {
            state.File = state.File with { Exists = true };
            Assert.That(await readStarted.WaitAsync(ReloadWaitTime), Is.True, "the reload never started");

            // The read must stay blocked while the count is taken, so this cannot move earlier.
            await Task.Delay(20 * interval);
            Assert.That(Volatile.Read(ref reads), Is.EqualTo(1), "the ticks behind the reload must skip it");
        }
        finally
        {
            // A failing assert would otherwise leave the blocked reload parked for the whole run.
            finishRead.TrySetResult();
        }

        await WaitForData(fileLocalDataSource, ["A"], handle);
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task continues_watching_when_a_changed_subscriber_throws()
    {
        DateTime utcT0 = new(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        MockFileState state = new(new MockFile(Exists: false, GenerateStringJson("A"), utcT0, utcT0));
        SemaphoreSlim firstChanged = new(0);
        SemaphoreSlim handle = new(0);
        using FileLocalDataSource<string[]> fileLocalDataSource = new("file", new EthereumJsonSerializer(), CreateFileSystem(state), LimboLogs.Instance, 10);
        int changes = 0;
        fileLocalDataSource.Changed += (sender, args) =>
        {
            if (Interlocked.Increment(ref changes) == 1)
            {
                firstChanged.Release();
                throw new InvalidOperationException("subscriber failure");
            }

            handle.Release();
        };

        state.File = state.File with { Exists = true };
        Assert.That(await firstChanged.WaitAsync(ReloadWaitTime), Is.True, "the first change was not published");
        state.File = state.File with { Json = GenerateStringJson("B"), UtcWriteTime = utcT0.AddSeconds(1) };

        await WaitForData(fileLocalDataSource, ["B"], handle);
    }

    private sealed class AllocatingDefaultFileLocalDataSource(
        string filePath,
        IJsonSerializer jsonSerializer,
        IFileSystem fileSystem,
        ILogManager logManager,
        int interval) : FileLocalDataSource<object>(filePath, jsonSerializer, fileSystem, logManager, interval)
    {
        protected override object DefaultValue => new();
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task does_not_report_changes_repeatedly_when_an_allocating_default_file_is_absent()
    {
        MockFileState state = new(new MockFile(Exists: false, Json: "{}"));
        SemaphoreSlim existsChecked = new(0);
        int existsChecks = 0;
        IFileSystem fileSystem = CreateFileSystem(state, () =>
        {
            Interlocked.Increment(ref existsChecks);
            existsChecked.Release();
        });
        using AllocatingDefaultFileLocalDataSource fileLocalDataSource = new("file", new EthereumJsonSerializer(), fileSystem, LimboLogs.Instance, 10);
        object initialData = fileLocalDataSource.Data
            ?? throw new AssertionException("Allocating default data source returned null.");
        SemaphoreSlim handle = new(0);
        int changedRaised = 0;
        fileLocalDataSource.Changed += (sender, args) =>
        {
            Interlocked.Increment(ref changedRaised);
            handle.Release();
        };
        int initialExistsChecks = Volatile.Read(ref existsChecks);

#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(await WaitForCondition(existsChecked, () => Volatile.Read(ref existsChecks) >= initialExistsChecks + 2), Is.True);
#pragma warning restore NUnit2045
        Assert.That(fileLocalDataSource.Data, Is.SameAs(initialData), "an absent file must not replace the data");

        // Corroborating only: the guard is released before Changed is raised, so a stale event
        // could still be in flight. The identity assert above is what catches the regression.
        // The count cannot drift, because an absent file never reports a change here.
        state.File = state.File with { Exists = true };
#pragma warning disable NUnit2045 // Completion is required before checking the resulting state.
        Assert.That(await WaitForCondition(handle, () => Volatile.Read(ref changedRaised) > 0), Is.True);
#pragma warning restore NUnit2045
        Assert.That(Volatile.Read(ref changedRaised), Is.EqualTo(1), "only the load may report a change");
    }

    private sealed record MockFile(bool Exists, string Json, DateTime UtcWriteTime = default, DateTime LocalWriteTime = default);

    private sealed class MockFileState(MockFile file)
    {
        // The test thread swaps the snapshot whole, so a reload never reads a half-applied change.
        private volatile MockFile _file = file;

        public MockFile File { get => _file; set => _file = value; }
    }

    private static IFileSystem CreateFileSystem(MockFileState state, Action? onExists = null, Action? onRead = null)
    {
        IFileSystem fileSystem = Substitute.For<IFileSystem>();
        fileSystem.File.Exists(Arg.Any<string>()).Returns(_ =>
        {
            onExists?.Invoke();
            return state.File.Exists;
        });
        fileSystem.File.GetLastWriteTime(Arg.Any<string>()).Returns(_ => state.File.LocalWriteTime);
        fileSystem.File.GetLastWriteTimeUtc(Arg.Any<string>()).Returns(_ => state.File.UtcWriteTime);
        fileSystem.File.ReadAllBytes(Arg.Any<string>()).Returns(_ =>
        {
            onRead?.Invoke();
            return Encoding.UTF8.GetBytes(state.File.Json);
        });
        return fileSystem;
    }

    [Test, MaxTime(Timeout.MaxTestTime)]
    public async Task loads_default_when_deleted_file()
    {
        using TempPath tempFile = TempPath.GetTempFile();
        await File.WriteAllTextAsync(tempFile.Path, GenerateStringJson("A"));
        SemaphoreSlim handle = new(0);
        using FileLocalDataSource<string[]> fileLocalDataSource = new(tempFile.Path, new EthereumJsonSerializer(), new RealFileSystem(), LimboLogs.Instance, 50);
        int changedRaised = 0;
        fileLocalDataSource.Changed += (sender, args) =>
        {
            Interlocked.Increment(ref changedRaised);
            handle.Release();
        };
        await File.WriteAllTextAsync(tempFile.Path, GenerateStringJson("C", "B"));
        await WaitForData(fileLocalDataSource, ["C", "B"], handle, () => Volatile.Read(ref changedRaised) >= 1);

        int afterFirst = Volatile.Read(ref changedRaised);
        File.Delete(tempFile.Path);
        await WaitForCondition(handle, () => fileLocalDataSource.Data is null && Volatile.Read(ref changedRaised) > afterFirst);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fileLocalDataSource.Data, Is.Null);
            Assert.That(Volatile.Read(ref changedRaised), Is.GreaterThan(afterFirst));
        }
    }
}
