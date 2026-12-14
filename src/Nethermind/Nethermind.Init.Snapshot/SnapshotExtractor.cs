// SPDX-FileCopyrightText: 2023 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.Collections.ObjectModel;
using System.Formats.Tar;
using System.IO.Compression;
using Nethermind.Logging;
using ZstdSharp;

namespace Nethermind.Init.Snapshot;

/// <summary>
/// Extracts a snapshot archive (zip or tar-based) to a destination directory.
/// </summary>
internal sealed class SnapshotExtractor(ILogManager logManager)
{
    private readonly ILogger _logger = logManager.GetClassLogger<SnapshotExtractor>();

    /// <summary>
    /// Extracts <paramref name="archivePath"/> into <paramref name="destinationPath"/>.
    /// For tar-based archives, <paramref name="stripComponents"/> leading path components
    /// are stripped (equivalent to <c>tar --strip-components</c>).
    /// </summary>
    public Task ExtractAsync(string archivePath, string destinationPath, int stripComponents, CancellationToken cancellationToken) =>
        Task.Factory.StartNew(
            () => Extract(archivePath, destinationPath, stripComponents, cancellationToken),
            cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    public Task ExtractTarStreamAsync(Stream archiveStream, string destinationPath, string extension, int stripComponents, CancellationToken cancellationToken) =>
        Task.Factory.StartNew(() =>
        {
            if (_logger.IsInfo)
                _logger.Info($"Extracting streamed snapshot to {destinationPath:hide}. Do not interrupt!");

            Stream decompressedStream = OpenDecompressedStream(archiveStream, extension, leaveOpen: true);
            try
            {
                ExtractTarEntries(decompressedStream, destinationPath, stripComponents, cancellationToken);
            }
            finally
            {
                if (!ReferenceEquals(decompressedStream, archiveStream))
                    decompressedStream.Dispose();
            }

            EnsureNotEmpty(destinationPath);
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Extract(string archivePath, string destinationPath, int stripComponents, CancellationToken cancellationToken)
    {
        if (_logger.IsInfo)
            _logger.Info($"Extracting snapshot to {destinationPath:hide}. Do not interrupt!");

        string extension = Path.GetExtension(archivePath).ToLowerInvariant();
        string innerExtension = Path.GetExtension(Path.GetFileNameWithoutExtension(archivePath)).ToLowerInvariant();

        if (SnapshotArchiveFormat.IsZip(extension))
            ExtractZip(archivePath, destinationPath, cancellationToken);
        else if (SnapshotArchiveFormat.IsTarBased(extension, innerExtension))
            ExtractTar(archivePath, destinationPath, extension, stripComponents, cancellationToken);
        else
            throw new NotSupportedException($"Unsupported snapshot archive format: {(SensitiveLogMasking.Enabled ? "[redacted]" : archivePath)}");

        EnsureNotEmpty(destinationPath);
    }

    private static void EnsureNotEmpty(string destinationPath)
    {
        if (!SnapshotDatabase.Exists(destinationPath))
            throw new InvalidOperationException(
                $"The archive produced no files under '{destinationPath}'. Check Snapshot.StripComponents against the archive layout.");
    }

    private static void ExtractZip(string archivePath, string destinationPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        string destinationRoot = Path.GetFullPath(destinationPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        ReadOnlyCollection<ZipArchiveEntry> entries = archive.Entries;

        // Every entry is checked before the first one is extracted.
        string[] entryPaths = new string[entries.Count];
        for (int i = 0; i < entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ZipArchiveEntry entry = entries[i];
            string entryPath = Path.GetFullPath(Path.Combine(destinationRoot, SanitizeZipEntryName(entry.FullName)));
            // As the runtime does, an entry whose path ends with a separator is taken for a directory.
            bool isDirectory = Path.EndsInDirectorySeparator(entryPath);
            if (!entryPath.StartsWith(destinationRoot, StringComparison.Ordinal)
                || !IsInsideByOriginalName(destinationRoot, entry.FullName)
                || SnapshotDatabase.IsReservedDestination(destinationRoot, entryPath, isDirectory))
                throw new IOException($"Zip entry '{entry.FullName}' would extract outside the destination directory, into its lost+found or at the extraction marker.");
            // As the runtime does, a directory entry must not hold data: it is refused rather than extracted as a directory.
            if (isDirectory && entry.Length != 0)
                throw new IOException($"Zip entry '{entry.FullName}' is a directory entry that holds data.");
            entryPaths[i] = entryPath;
        }

        // Entry by entry, in archive order, creating parent directories and never overwriting a file; the directory entry
        // of lost+found is skipped.
        Directory.CreateDirectory(destinationPath);
        for (int i = 0; i < entries.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string entryPath = entryPaths[i];
            if (Path.EndsInDirectorySeparator(entryPath))
            {
                if (!SnapshotDatabase.IsRecoveryDirectory(destinationRoot, entryPath))
                    Directory.CreateDirectory(entryPath);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(entryPath)!);
                entries[i].ExtractToFile(entryPath, overwrite: false);
            }
        }
    }

    // On Windows the renaming below turns the colon of a drive-absolute name into an underscore, which makes it a
    // relative name inside the destination: ZipFile.ExtractToDirectory extracts such an entry there. This extraction
    // refuses an entry whose original name resolves outside the destination.
    private static bool IsInsideByOriginalName(string destinationRoot, string name) =>
        !OperatingSystem.IsWindows()
        || Path.GetFullPath(Path.Combine(destinationRoot, name.Replace('\0', '_'))).StartsWith(destinationRoot, StringComparison.Ordinal);

    // As the runtime names extracted entries: NUL becomes an underscore, and on Windows so do the control characters and
    // the characters a file name may not hold.
    private static string SanitizeZipEntryName(string name) =>
        !OperatingSystem.IsWindows()
            ? name.Replace('\0', '_')
            : string.Create(name.Length, name, static (span, source) =>
            {
                for (int i = 0; i < source.Length; i++)
                {
                    char c = source[i];
                    span[i] = c < 32 || c is '"' or '*' or ':' or '<' or '>' or '?' or '|' ? '_' : c;
                }
            });

    private static void ExtractTar(string archivePath, string destinationPath, string extension, int stripComponents, CancellationToken cancellationToken)
    {
        using FileStream fileStream = File.OpenRead(archivePath);
        using Stream decompressedStream = OpenDecompressedStream(fileStream, extension, leaveOpen: false);
        ExtractTarEntries(decompressedStream, destinationPath, stripComponents, cancellationToken);
    }

    private static void ExtractTarEntries(Stream decompressedStream, string destinationPath, int stripComponents, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationPath);

        using TarReader tarReader = new(decompressedStream, leaveOpen: true);

        // Entry paths are compared as full paths, so the root must be one too or a relative destination rejects every entry.
        string destinationRoot = Path.GetFullPath(destinationPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        TarEntry? entry;
        while ((entry = tarReader.GetNextEntry()) is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (entry.EntryType is TarEntryType.GlobalExtendedAttributes)
                continue;

            string? strippedPath = StripLeadingComponents(entry.Name, stripComponents);
            if (strippedPath is null)
                continue;

            string destinationEntryPath = Path.GetFullPath(Path.Combine(destinationRoot, strippedPath));

            if (!destinationEntryPath.StartsWith(destinationRoot, StringComparison.Ordinal))
                throw new IOException($"Tar entry '{entry.Name}' would extract outside the destination directory.");

            if (SnapshotDatabase.IsReservedDestination(destinationRoot, destinationEntryPath, entry.EntryType is TarEntryType.Directory))
                throw new IOException($"Tar entry '{entry.Name}' would extract into lost+found, which stays the filesystem's, or at the extraction marker.");

            if (entry.EntryType is TarEntryType.Directory)
            {
                if (!SnapshotDatabase.IsRecoveryDirectory(destinationRoot, destinationEntryPath))
                    Directory.CreateDirectory(destinationEntryPath);
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                entry.ExtractToFile(destinationEntryPath, overwrite: true);
            else
                throw new IOException($"Tar entry '{entry.Name}' has unsupported type {entry.EntryType}.");
        }
    }

    private static Stream OpenDecompressedStream(Stream archiveStream, string extension, bool leaveOpen) =>
        extension switch
        {
            ".zst" or ".zstd" => new DecompressionStream(archiveStream, leaveOpen: leaveOpen),
            ".gz" => new GZipStream(archiveStream, CompressionMode.Decompress, leaveOpen),
            // .bz2 and .xz are matched by IsTarArchive but have no decompression support in .NET BCL.
            ".bz2" or ".xz" => throw new NotSupportedException($"Tar compression format '{extension}' is not supported. Use .gz or .zst instead."),
            _ => archiveStream
        };

    /// <summary>
    /// Strips <paramref name="count"/> leading path components from <paramref name="entryName"/>.
    /// Returns <c>null</c> if the entry should be skipped (not enough components).
    /// </summary>
    private static string? StripLeadingComponents(string entryName, int count)
    {
        ReadOnlySpan<char> remaining = entryName.AsSpan().TrimStart('/');

        for (int i = 0; i < count; i++)
        {
            int slash = remaining.IndexOf('/');
            if (slash < 0)
                return null;

            remaining = remaining[(slash + 1)..];
        }

        return remaining.IsEmpty ? null : remaining.ToString();
    }
}
