// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using Microsoft.Win32.SafeHandles;
using Nethermind.Core;
using Nethermind.Logging;

namespace Nethermind.Init.Snapshot;

/// <summary>
/// Downloads a snapshot file from a URL with resumable download support.
/// </summary>
internal sealed class SnapshotDownloader(ILogManager logManager) : IDisposable
{
    private const int BufferSize = 65536;
    private const int ResumeWarningDelaySeconds = 5;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StallTimeout = SnapshotHttpClient.DefaultStallTimeout;

    private readonly SnapshotHttpClient _client = new();
    private readonly ILogger _logger = logManager.GetClassLogger<SnapshotDownloader>();

    /// <summary>
    /// Downloads the snapshot to <paramref name="destinationPath"/>, resuming from the
    /// existing file size if a partial download is already present. When the server
    /// honors the Range header (HTTP 206) the remaining bytes are appended directly.
    /// When the server returns HTTP 200 with an existing partial file, the already
    /// downloaded prefix is consumed from the response stream and the rest is appended,
    /// avoiding a full re-download.
    /// </summary>
    public async Task DownloadAsync(string url, string destinationPath, CancellationToken cancellationToken)
    {
        long existingSize = GetFileSize(destinationPath);

        if (_logger.IsInfo)
            _logger.Info($"Downloading snapshot from {SensitiveLogMasking.SafeUrl(url)} to {Path.GetFullPath(destinationPath):hide}");

        if (existingSize > 0)
        {
            if (_logger.IsWarn)
                _logger.Warn("Snapshot file already exists. Resuming download. To interrupt press Ctrl^C");
            await Task.Delay(TimeSpan.FromSeconds(ResumeWarningDelaySeconds), cancellationToken).ConfigureAwait(false);
        }

        using HttpResponseMessage response = await _client.GetAsync(
            url, existingSize > 0 ? new RangeHeaderValue(existingSize, null) : null, ifRange: null, cancellationToken).ConfigureAwait(false);

        if (_logger.IsInfo)
            _logger.Info($"Server response: {response.StatusCode}, ETag: {response.Headers.ETag}, Last-Modified: {response.Content.Headers.LastModified}");

        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // A file longer than the snapshot gets a 416 too. Not every server names the size in it (Cloudflare does not).
            long? remoteSize = response.Content.Headers.ContentRange?.Length
                ?? (await _client.ProbeAsync(url, cancellationToken).ConfigureAwait(false)).Length;
            ThrowIfResized(GetFileSize(destinationPath), existingSize);
            // Not an IOException, which the caller retries: asking again gets the same answer.
            if (remoteSize != existingSize)
                throw new InvalidDataException(
                    $"The snapshot file has {existingSize} bytes, but the server reports {remoteSize?.ToString() ?? "no size"} for the snapshot, so the file is not taken for complete. Remove it, then restart to download it again.");

            if (_logger.IsInfo)
                _logger.Info("Snapshot file already fully downloaded (server returned 416).");
            return;
        }

        (FileMode fileMode, long bytesToSkip, long? totalSize) = ResolveCopyStrategy(response.StatusCode, existingSize, response.Content.Headers.ContentLength);

        if (bytesToSkip > 0 && _logger.IsWarn)
            _logger.Warn($"Server does not support range requests. Consuming {bytesToSkip} already-downloaded bytes to resume.");

        await using Stream contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream fileStream = new(destinationPath, fileMode, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        if (fileMode == FileMode.Append)
            ThrowIfResized(fileStream.Length, existingSize);

        ulong initialProgress = fileMode == FileMode.Append ? (ulong)existingSize : 0UL;
        using ProgressReporter progress = new("Snapshot download", logManager, (ulong)(totalSize ?? 0), ProgressInterval);
        progress.Logger.SetFormat(SnapshotProgress.FormatBytes("Snapshot download", totalSize));
        progress.Update(initialProgress);

        if (bytesToSkip > 0)
            await SnapshotHttpClient.SkipAsync(contentStream, bytesToSkip, StallTimeout, cancellationToken).ConfigureAwait(false);

        await CopyWithProgressAsync(contentStream, fileStream, progress, cancellationToken).ConfigureAwait(false);

        if (_logger.IsInfo)
            _logger.Info($"Snapshot downloaded to {destinationPath:hide}.");
    }

    public Task<SnapshotRemoteInfo> ProbeAsync(string url, CancellationToken cancellationToken) =>
        _client.ProbeAsync(url, cancellationToken);

    public void Dispose() => _client.Dispose();

    /// <summary>Gets the size of the file at <paramref name="path"/>, or 0 when there is none.</summary>
    /// <remarks>
    /// <see cref="FileInfo.Length"/> of a link is the length of the link itself, so the file behind a link is opened
    /// for its size. That finds the same file the download is written to, also where the link is relative to a
    /// directory that is reached through another link.
    /// </remarks>
    /// <exception cref="IOException">The file behind a link is locked by another process, or the link leads back to itself.</exception>
    /// <exception cref="UnauthorizedAccessException">The file behind a link cannot be read, or is a directory.</exception>
    internal static long GetFileSize(string path)
    {
        FileInfo file = new(path);
        if (file.LinkTarget is null)
            return file.Exists ? file.Length : 0;

        try
        {
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return RandomAccess.GetLength(handle);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            return 0;
        }
    }

    /// <summary>Removes the archive at <paramref name="path"/>.</summary>
    /// <remarks>
    /// A link is kept, as the place the operator chose for the archive, and the file behind it is emptied instead of
    /// deleted. Deleting it needs its path, which <see cref="FileSystemInfo.ResolveLinkTarget"/> gets wrong where the
    /// link is relative to a directory that is reached through another link, and that would delete another file.
    /// Opening the link finds the same file the download was written to. A file that cannot be emptied, such as a
    /// read-only one, is kept with a warning, as the callers are done with it and have nothing to retry.
    /// </remarks>
    internal static void DeleteFile(string path, ILogger logger)
    {
        if (new FileInfo(path).LinkTarget is null)
        {
            File.Delete(path);
            return;
        }

        try
        {
            // Not shared: an archive that another node is reading through a link of its own must stay whole.
            if (GetFileSize(path) > 0)
                File.OpenHandle(path, FileMode.Truncate, FileAccess.Write, FileShare.None).Dispose();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (logger.IsWarn)
                logger.Warn($"Could not empty the snapshot file behind the link {path:hide}, so it stays on disk and the next snapshot download finds it there. Remove the file or the link by hand. Error: {(SensitiveLogMasking.Enabled ? e.GetType().Name : e.Message)}");
        }
    }

    // The server was asked to continue a file of a certain size, and its answer fits no other. A node that reaches the
    // same archive through a link of its own empties it when it is done with it. The caller retries from the new size.
    private static void ThrowIfResized(long size, long resumedFrom)
    {
        if (size != resumedFrom)
            throw new IOException("The snapshot file changed while its download was being resumed.");
    }

    private static (FileMode fileMode, long bytesToSkip, long? totalSize) ResolveCopyStrategy(
        HttpStatusCode statusCode, long existingSize, long? contentLength) =>
        statusCode switch
        {
            // Server honored the Range request — append the remaining bytes.
            HttpStatusCode.PartialContent => (FileMode.Append, 0L, existingSize + contentLength),
            // Server returned the full file but a partial download exists — skip the
            // already-downloaded prefix in the stream and append the remainder.
            HttpStatusCode.OK when existingSize > 0 => (FileMode.Append, existingSize, contentLength),
            // Server returned the full file from scratch — create or overwrite.
            HttpStatusCode.OK => (FileMode.Create, 0L, contentLength),
            _ => throw new IOException($"Unexpected HTTP status: {statusCode}")
        };

    private static async Task CopyWithProgressAsync(
        Stream source, FileStream destination, ProgressReporter progress, CancellationToken cancellationToken)
    {
        using StallGuardedReader reader = new(StallTimeout, cancellationToken);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        ulong downloaded = progress.Logger.CurrentValue;
        int bytesRead;
        while ((bytesRead = await reader.ReadAsync(source, buffer.AsMemory(0, BufferSize)).ConfigureAwait(false)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
            downloaded += (ulong)bytesRead;
            progress.Update(downloaded);
        }

        ArrayPool<byte>.Shared.Return(buffer);
    }

}
