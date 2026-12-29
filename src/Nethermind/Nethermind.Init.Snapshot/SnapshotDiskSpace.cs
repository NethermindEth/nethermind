// SPDX-FileCopyrightText: 2026 Demerzel Solutions Limited
// SPDX-License-Identifier: LGPL-3.0-only

using System.IO.Abstractions;

namespace Nethermind.Init.Snapshot;

internal static class SnapshotDiskSpace
{
    private const double ExtractionSpaceMultiplier = 1.5;

    public static long GetRequiredSpaceForDownload(long totalSize, long existingSize) =>
        totalSize - existingSize + GetRequiredSpaceForExtraction(totalSize);

    public static long GetRequiredSpaceForExtraction(long snapshotSize) =>
        (long)(snapshotSize * ExtractionSpaceMultiplier);

    public static void CheckDownload(IDriveInfo[] databaseDrives, IDriveInfo? archive, long totalSize, long existingSize)
    {
        // A mount that reports no size at all, as a FUSE file system without statfs does, says nothing about its free space.
        if (archive is null || archive.TotalSize == 0 || databaseDrives is [IDriveInfo database, ..] && ShareSpace(database, archive))
        {
            Check(databaseDrives, GetRequiredSpaceForDownload(totalSize, existingSize), "download and extract");
            return;
        }

        Check(archive, totalSize - existingSize, "download");
        Check(databaseDrives, GetRequiredSpaceForExtraction(totalSize), "extract");
    }

    private static bool ShareSpace(IDriveInfo database, IDriveInfo archive)
    {
        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(database.RootDirectory.FullName, archive.RootDirectory.FullName, comparison))
            return true;

        // A container's root and a volume can share space despite different mount points. Keep the combined
        // estimate if free space matches on either side of the archive reading, allowing for a concurrent write.
        long before = database.AvailableFreeSpace;
        long free = archive.AvailableFreeSpace;
        return before == free || database.AvailableFreeSpace == free;
    }

    public static void Check(IDriveInfo[] drives, long required, string operation)
    {
        // Only the database directory's drive, which GetDriveInfos lists first, must hold the whole snapshot.
        // A linked disk holds only part of the database; the free-space checks still monitor it.
        if (drives is [IDriveInfo drive, ..])
            Check(drive, required, operation);
    }

    private static void Check(IDriveInfo drive, long required, string operation)
    {
        if (drive.AvailableFreeSpace < required)
            throw new IOException(
                $"Insufficient disk space on '{drive.RootDirectory.FullName}' to {operation} the snapshot: " +
                $"need at least {required} bytes, {drive.AvailableFreeSpace} available. " +
                "Free up disk space, or set Snapshot.Enabled to false to start without restoring the snapshot.");
    }
}
