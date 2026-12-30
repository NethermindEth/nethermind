// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Abstractions;
using Nethermind.Db;
using Nethermind.Logging;

namespace Nethermind.Init.Snapshot;

internal sealed class StreamingSnapshotInitializer(
    ISnapshotConfig config,
    string url,
    string dbPath,
    IDriveInfo[] drives,
    SnapshotStreamSettings settings,
    ILogManager logManager)
{
    private readonly ILogger _logger = logManager.GetClassLogger<StreamingSnapshotInitializer>();

    public async Task InitializeAsync(SnapshotCheckpoint checkpoint, CancellationToken cancellationToken)
    {
        EnsureStreamableArchive(config.SnapshotFileName);
        DeleteStaleArchive();
        using SnapshotHttpClient client = new();

        SnapshotRemoteInfo remoteInfo = await ProbeWithRetryAsync(client, cancellationToken).ConfigureAwait(false);
        EnsureIntegrityDetectable(remoteInfo);
        LogMode(remoteInfo);
        CheckDiskSpace(remoteInfo.Length);

        // Before the first byte lands, and outside the try: a marker that cannot be written leaves no extraction behind,
        // and a stop requested by now leaves no marker.
        cancellationToken.ThrowIfCancellationRequested();
        SnapshotDatabase.BeginExtraction(dbPath);

        bool verified;
        try
        {
            verified = await StreamAndExtractAsync(client, remoteInfo, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Neither deleted nor retried over, also when the source changed: the operator empties the database directory.
            if (_logger.IsError)
                _logger.Error($"Snapshot streaming did not finish. {SnapshotExtractionMarker.Description(dbPath)}");
            throw;
        }

        if (!verified)
            throw new IOException($"The streamed snapshot did not pass its checksum verification. {SnapshotExtractionMarker.Description(dbPath)}");

        // The marker goes first: a stop or a failed checkpoint write after it leaves a complete database, which the next
        // start keeps, rather than a complete database that every later start refuses.
        SnapshotDatabase.CompleteExtraction(dbPath);
        checkpoint.Advance(SnapshotStage.Completed);
        if (_logger.IsInfo)
            _logger.Info("Database successfully initialized from streamed snapshot.");
    }

    private async Task<bool> StreamAndExtractAsync(
        SnapshotHttpClient client, SnapshotRemoteInfo remoteInfo, CancellationToken cancellationToken)
    {
        string? expectedChecksum = config.Checksum;
        byte[]? checksum;
        await using (SnapshotHttpStream stream = new(
            client, url, remoteInfo, settings with { ComputeChecksum = expectedChecksum is not null }, logManager, cancellationToken))
        {
            SnapshotExtractor extractor = new(logManager);
            string extension = Path.GetExtension(config.SnapshotFileName).ToLowerInvariant();
            await extractor.ExtractTarStreamAsync(stream, dbPath, extension, config.StripComponents, cancellationToken).ConfigureAwait(false);
            checksum = await stream.FinishAsync(cancellationToken).ConfigureAwait(false);
        }

        if (expectedChecksum is null)
        {
            if (_logger.IsWarn)
                _logger.Warn("Snapshot checksum is not configured.");
        }
        else if (checksum is null
                 || !SnapshotChecksum.Verify(checksum, expectedChecksum, "The extracted database is kept for the operator.", _logger))
        {
            return false;
        }

        return true;
    }

    private async Task<SnapshotRemoteInfo> ProbeWithRetryAsync(SnapshotHttpClient client, CancellationToken cancellationToken)
    {
        TimeSpan retryDelay = settings.InitialRetryDelay;
        int attempts = 0;
        while (true)
        {
            try
            {
                return await client.ProbeAsync(url, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException e) when (SnapshotHttpClient.IsPermanentHttpError(e))
            {
                throw;
            }
            catch (Exception e) when (e is IOException or HttpRequestException)
            {
                if (++attempts >= settings.MaxNoProgressRetries)
                    throw new IOException($"The snapshot could not be reached across {attempts} attempts.", SensitiveLogMasking.Enabled ? null : e);

                if (_logger.IsWarn)
                    _logger.Warn($"Snapshot probe failed. Retrying in {retryDelay.TotalSeconds}s. Error: {(SensitiveLogMasking.Enabled ? e.GetType().Name : e.Message)}");
                await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                retryDelay = retryDelay * 2 > settings.MaxRetryDelay ? settings.MaxRetryDelay : retryDelay * 2;
            }
        }
    }

    private void EnsureIntegrityDetectable(SnapshotRemoteInfo remoteInfo)
    {
        if (config.Checksum is not null)
            return;

        if (remoteInfo.Length is null)
            throw new InvalidOperationException(
                "The server does not report the snapshot size and Snapshot.Checksum is not set, so a truncated download could not be detected. Set Snapshot.Checksum or disable Snapshot.Streaming.");

        if (remoteInfo.ETag is null || remoteInfo.ETag.IsWeak)
            throw new InvalidOperationException(
                "The server does not provide a strong ETag and Snapshot.Checksum is not set, so a snapshot replaced mid-download by one of the same size could not be detected. Set Snapshot.Checksum or disable Snapshot.Streaming.");
    }

    private static void EnsureStreamableArchive(string fileName)
    {
        string extension = Path.GetExtension(fileName).ToLowerInvariant();
        if (!SnapshotArchiveFormat.IsStreamable(extension))
            throw new NotSupportedException(
                $"Snapshot streaming supports only tar-based archives (.tar, .tar.zst, .tar.gz), but Snapshot.SnapshotFileName is '{fileName}'. Set Snapshot.SnapshotFileName to match the archive or disable Snapshot.Streaming.");
    }

    private void DeleteStaleArchive()
    {
        string archivePath = Path.Combine(config.SnapshotDirectory, config.SnapshotFileName);
        if (!SnapshotDownloader.FileExists(archivePath))
            return;

        if (_logger.IsWarn)
            _logger.Warn($"Deleting snapshot file {archivePath:hide}; the streaming download does not use it.");
        SnapshotDownloader.DeleteFile(archivePath);
    }

    private void LogMode(SnapshotRemoteInfo remoteInfo)
    {
        if (!remoteInfo.SupportsRanges)
        {
            if (_logger.IsWarn)
                _logger.Warn("Snapshot server does not support range requests. Streaming with a single connection; every resumed connection re-reads the file from the beginning.");
        }
        else if (_logger.IsInfo)
        {
            _logger.Info($"Streaming snapshot from {SensitiveLogMasking.SafeUrl(url)} with {settings.Connections} connections.");
        }
    }

    private void CheckDiskSpace(long? snapshotLength)
    {
        if (snapshotLength is null)
        {
            if (_logger.IsWarn)
                _logger.Warn("Snapshot size is unknown. Skipping the disk space check.");
            return;
        }

        SnapshotDiskSpace.Check(drives, SnapshotDiskSpace.GetRequiredSpaceForExtraction(snapshotLength.Value), "extract");
    }
}
