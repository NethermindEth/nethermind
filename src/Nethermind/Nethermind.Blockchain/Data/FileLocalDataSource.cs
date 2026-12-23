// SPDX-FileCopyrightText: 2022 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System;
using System.IO;
using System.IO.Abstractions;
using System.Threading;
using System.Threading.Tasks;
using System.Timers;
using Nethermind.Logging;
using Nethermind.Serialization.Json;
using System.Text.Json;
using Polly;
using Timer = System.Timers.Timer;

namespace Nethermind.Blockchain.Data
{
    public class FileLocalDataSource<T> : ILocalDataSource<T>, IDisposable
    {
        // Volatile publication for any T: the volatile _data write orders the readonly Value store,
        // which a `volatile T` field cannot do once T may be a value type.
        private sealed class DataSnapshot(T? value)
        {
            public T? Value { get; } = value;
        }

        private readonly IJsonSerializer _jsonSerializer;
        private readonly IFileSystem _fileSystem;
        private readonly ILogger _logger;
        private volatile DataSnapshot _data = new(default);
        private Timer? _timer;
        private readonly int _interval;
        private byte[]? _loadedContent;
        private int _isLoading;
        public string? FilePath { get; private set; }

        public FileLocalDataSource(string filePath, IJsonSerializer jsonSerializer, IFileSystem fileSystem, ILogManager logManager, int interval = 500)
        {
            _jsonSerializer = jsonSerializer ?? throw new ArgumentNullException(nameof(jsonSerializer));
            _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
            _logger = logManager?.GetClassLogger<FileLocalDataSource<T>>() ?? throw new ArgumentNullException(nameof(logManager));
            _interval = interval;
            SetupWatcher(filePath.GetApplicationResourcePath());
            LoadFile();
            StartWatching();
        }

        protected virtual T? DefaultValue => default;

        public T? Data => _data.Value;

        public event EventHandler? Changed;

        public void Dispose() => _timer?.Dispose();

        private void SetupWatcher(string filePath)
        {
            _data = new DataSnapshot(DefaultValue);
            try
            {
                _fileSystem.FileInfo.New(filePath);
            }
            catch (Exception e) when (e is ArgumentException or PathTooLongException or NotSupportedException)
            {
                // file name is not valid
                if (_logger.IsError) _logger.Error($"Invalid file path to watch: {filePath:hide}.", SensitiveLogMasking.Enabled ? null : e);
                return;
            }

            // file name is valid
            FilePath = filePath;
            if (_logger.IsInfo) _logger.Info($"Watching file for changes: {filePath:hide}.");
        }

        // Started only once the initial load has run, so polling cannot race it.
        private void StartWatching()
        {
            if (FilePath is null) return;

            Timer timer = _timer = new Timer(_interval);
            timer.Elapsed += TimerOnElapsed;
            timer.Start();
        }

        // System.Timers requires a void handler; LoadFileAsync observes and logs all errors.
        private void TimerOnElapsed(object? sender, ElapsedEventArgs e) => _ = LoadFileAsync();

        private async Task LoadFileAsync()
        {
            try
            {
                await Policy.Handle<JsonException>()
                    .Or<IOException>()
                    .WaitAndRetryAsync(3, CalcRetryIntervals, (exception, i) => ReportRetry(exception))
                    .ExecuteAsync(() =>
                    {
                        LoadFileCore();
                        return Task.CompletedTask;
                    });
            }
            catch (JsonException e)
            {
                ReportJsonError(e);
            }
            catch (IOException e)
            {
                ReportIOError(e);
            }
            catch (Exception e)
            {
                if (_logger.IsError) _logger.Error($"Unexpected error while reloading {typeof(T)} from {FilePath:hide}.", SensitiveLogMasking.Enabled ? null : e);
            }
        }

        private void LoadFile()
        {
            try
            {
                Policy.Handle<JsonException>()
                    .Or<IOException>()
                    .WaitAndRetry(2, CalcRetryIntervals, (exception, i) => ReportRetry(exception))
                    .Execute(() => LoadFileCore());
            }
            catch (JsonException e)
            {
                ReportJsonError(e);
            }
            catch (IOException e)
            {
                ReportIOError(e);
            }
        }

        private static TimeSpan CalcRetryIntervals(int i) => TimeSpan.FromMilliseconds(Math.Pow(10, i - 1));

        private void LoadFileCore()
        {
            // The reload timer does not serialise its callbacks. Overlapping loads could publish
            // the data of one and the content of the other, pairing stale data with the current
            // content, which then reads as unchanged. Skip instead of queueing: the file
            // is polled again on the next tick anyway.
            if (Interlocked.CompareExchange(ref _isLoading, 1, 0) != 0) return;

            bool changed = false;
            try
            {
                if (_fileSystem.File.Exists(FilePath))
                {
                    // Compare the content, not the write time: writes within the file system's
                    // timestamp granularity, one scheduler tick on Linux before 6.13, share a write
                    // time, and an atomic replace, as from a restore that preserves timestamps, can
                    // carry an older one.
                    byte[] content = _fileSystem.File.ReadAllBytes(FilePath);
                    if (_loadedContent is null || !content.AsSpan().SequenceEqual(_loadedContent))
                    {
                        if (_logger.IsTrace) _logger.Trace($"Trying to load local data from file: {FilePath:hide}.");
                        using MemoryStream stream = new(content, writable: false);
                        _data = new DataSnapshot(_jsonSerializer.Deserialize<T>(stream));
                        if (_logger.IsDebug) _logger.Debug($"Loaded and deserialized {typeof(T)} from {FilePath:hide}.");
                        _loadedContent = content;
                        changed = true;
                    }
                }
                else if (_loadedContent is not null)
                {
                    _loadedContent = null;
                    _data = new DataSnapshot(DefaultValue);
                    changed = true;
                }
            }
            finally
            {
                Volatile.Write(ref _isLoading, 0);
            }

            // Raised after the guard is released: subscribers read the current Data rather than a
            // snapshot, so event order does not matter, and their work must not block a reload.
            if (changed)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }

        private void ReportJsonError(JsonException e)
        {
            if (_logger.IsError) _logger.Error($"Couldn't deserialize {typeof(T)} from {FilePath:hide}. Will not retry any more.", SensitiveLogMasking.Enabled ? null : e);
        }

        private void ReportRetry(Exception exception)
        {
            if (_logger.IsError) _logger.Error($"Couldn't load and deserialize {typeof(T)} from {FilePath:hide}. Retrying...", SensitiveLogMasking.Enabled ? null : exception);
        }

        private void ReportIOError(IOException e)
        {
            if (_logger.IsError) _logger.Error($"Couldn't load {typeof(T)} from {FilePath:hide}. Will not retry any more.", SensitiveLogMasking.Enabled ? null : e);
        }
    }
}
